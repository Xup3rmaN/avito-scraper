using AvitoMap.Core.Model;
using AvitoMap.Core.Search;
using AvitoMap.Core.Sources.Avito;
using AvitoMap.Core.Storage;

namespace AvitoMap.Core.Monitoring;

/// <param name="Covered">Покрыт ли весь период — до его начала или до конца выдачи.</param>
public sealed record ScanResult(int Found, int Fresh, int PriceDrops, int Bumped, StopReason Stop, long? OldestTs, bool Covered, int Accepted);

/// <summary>Проходы по поискам и уведомления.</summary>
public sealed class Scanner(AvitoStore store, AvitoClient client, Func<Telegram> telegram)
{
    /// <summary>
    /// На первом проходе нового поиска всё найденное — это не «новые
    /// объявления», а архив. Без этого первый запуск шлёт сотню сообщений.
    /// </summary>
    public bool NotifyFirstScan { get; set; }

    /// <summary>Один проход поиска.</summary>
    /// <param name="deepen">Идти вглубь, пока период не собран; иначе — только новое с прошлого раза.</param>
    public async Task<ScanResult> ScanAsync(long searchId, SearchSpec spec, Action<ScanProgress>? progress, CancellationToken ct, bool deepen = true)
    {
        var first = !store.ScannedBefore(searchId);
        var now0 = AvitoStore.NowMs();
        var known = store.AdsForSearch(searchId).Select(a => a.Id).ToHashSet();

        // Пока период не покрыт, на «уже виденном» не останавливаться: иначе
        // поиск, однажды упёршийся в потолок, так и не дойдёт до начала периода.
        var periodStart = spec.OldestHours is { } h ? now0 - (long)(h * 3_600_000) : (long?)null;
        var covered = store.Covered(searchId, periodStart);
        var since = covered || !deepen ? store.LastNewestTs(searchId) : null;
        var scanId = store.StartScan(searchId);
        var now = AvitoStore.NowMs();

        var priceChanged = 0;
        var bumped = 0;
        var fresh = new HashSet<long>();
        var verdicts = new Dictionary<long, string?>();

        // Лимит на продавца помнит уже принятое этим поиском: пять объявлений
        // магазина, собранные вчера, — это его пять и сегодня.
        var limit = new SellerLimit(spec.MaxPerSeller);
        var repeats = new Repeats(spec.SkipRepeats);
        var before = store.Verdicts(searchId);
        foreach (var ad in store.AdsForSearch(searchId).OrderByDescending(a => a.SortTs))
            if (before.GetValueOrDefault(ad.Id) is null)
            {
                limit.Seed(ad);
                repeats.Seed(ad);
            }

        // Одно решение на объявление, и его же видят и потолок сбора, и запись
        // в базу: иначе потолок посчитал бы принятым то, что база отсеяла.
        string? Verdict(Ad ad)
        {
            if (verdicts.TryGetValue(ad.Id, out var known)) return known;
            var reason = Rules.RejectReason(spec, ad, now);
            if (reason is null && repeats.IsRepeat(ad)) reason = Repeats.Reason;
            if (reason is null && !limit.Admit(ad)) reason = limit.Reason;
            return verdicts[ad.Id] = reason;
        }

        // Каждую страницу — сразу в базу: карта во время сбора растёт
        // пачками, а не появляется целиком в конце.
        void OnPage(ScanProgress p)
        {
            var changes = store.SaveAds(p.PageAds);
            priceChanged += changes.PriceChanged.Count;
            bumped += changes.Bumped.Count;
            var pageVerdicts = p.PageAds.ToDictionary(a => a.Id, Verdict);
            fresh.UnionWith(store.RecordHits(searchId, pageVerdicts));
            progress?.Invoke(p);
        }

        SearchOutcome outcome;
        try
        {
            outcome = await client.SearchAsync(spec, since, a => Verdict(a) is null, OnPage, ct, known).ConfigureAwait(false);
        }
        catch (AvitoBlockedException ex)
        {
            store.FinishScan(scanId, verdicts.Count, 0, null, ex.Message);
            throw;
        }
        catch (OperationCanceledException)
        {
            store.FinishScan(scanId, verdicts.Count, 0, null, "остановлено");
            throw;
        }

        var ads = outcome.Ads;
        var freshOk = fresh.Where(id => verdicts.GetValueOrDefault(id) is null).ToList();
        store.FinishScan(scanId, ads.Count, freshOk.Count, ads.Count > 0 ? ads.Max(a => a.SortTs) : null, oldestTs: outcome.OldestTs);
        store.UpdateCoverage(searchId, outcome.Stop, outcome.OldestTs);

        if (first && !NotifyFirstScan)
            store.MarkNotified(searchId, freshOk);
        else
            await NotifyAsync(searchId, spec, ct).ConfigureAwait(false);

        return new ScanResult(ads.Count, freshOk.Count, priceChanged, bumped, outcome.Stop, outcome.OldestTs,
            outcome.Stop is StopReason.Period or StopReason.End or StopReason.Exhausted || store.Covered(searchId, periodStart), outcome.Accepted);
    }

    /// <summary>
    /// Применить изменившиеся правила к уже собранному — без запросов к Авито.
    /// Объявления, которые новое правило впервые пропустило, не новость: они не
    /// появились, просто правило стало мягче.
    /// </summary>
    public void Refilter(long searchId, SearchSpec spec)
    {
        var now = AvitoStore.NowMs();
        var limit = new SellerLimit(spec.MaxPerSeller);
        var repeats = new Repeats(spec.SkipRepeats);

        // Сверху вниз по выдаче: и повторы, и лимит оставляют то, что
        // покупатель видит первым.
        var verdicts = new Dictionary<long, string?>();
        foreach (var ad in store.AdsForSearch(searchId).OrderByDescending(a => a.SortTs))
        {
            var reason = Rules.RejectReason(spec, ad, now);
            if (reason is null && repeats.IsRepeat(ad)) reason = Repeats.Reason;
            if (reason is null && !limit.Admit(ad)) reason = limit.Reason;
            verdicts[ad.Id] = reason;
        }
        var before = store.Pending(searchId).Select(a => a.Id).ToHashSet();
        store.RecordHits(searchId, verdicts);
        store.MarkNotified(searchId, store.Pending(searchId).Select(a => a.Id).Where(id => !before.Contains(id)));
    }

    private async Task NotifyAsync(long searchId, SearchSpec spec, CancellationToken ct)
    {
        var bot = telegram();
        if (!spec.Notify || !bot.Enabled) return;
        var median = store.MedianPrice(searchId);
        var now = AvitoStore.NowMs();

        var sent = new List<long>();
        foreach (var ad in store.Pending(searchId))
        {
            if (await bot.SendAdAsync(Telegram.Format(ad, spec.Name, median, null, now), ad.Image, ct).ConfigureAwait(false))
                sent.Add(ad.Id);
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        store.MarkNotified(searchId, sent);

        var drops = new List<long>();
        foreach (var (ad, was) in store.PriceDrops(searchId, spec.PriceDropPercent))
        {
            if (await bot.SendAdAsync(Telegram.Format(ad, spec.Name, median, was, now), ad.Image, ct).ConfigureAwait(false))
                drops.Add(ad.Id);
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        store.MarkNotified(searchId, drops);
    }
}
