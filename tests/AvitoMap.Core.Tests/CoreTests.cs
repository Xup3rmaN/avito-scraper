using AvitoMap.Core.Ai;
using AvitoMap.Core.Analysis;
using AvitoMap.Core.Model;
using AvitoMap.Core.Monitoring;
using AvitoMap.Core.Search;
using AvitoMap.Core.Sources.Avito;
using AvitoMap.Core.Storage;

namespace AvitoMap.Core.Tests;

public sealed class ParserTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", name));

    [Fact]
    public void Parses_catalog_items()
    {
        var page = AvitoParser.Parse(Fixture("catalog.html"));
        Assert.Equal([1000000001, 1000000002, 1000000003], page.Ads.Select(a => a.Id));
        Assert.Equal(2557, page.Total);
        Assert.Equal("https://www.avito.ru/moskva/x?p=2", page.NextUrl);

        var first = page.Ads[0];
        Assert.Equal(16350, first.Price);
        Assert.Equal(1791583374000, first.SortTs);
        Assert.Equal("https://www.avito.ru/moskva/telefony/demo_1000000001", first.Url);
        Assert.Equal("Удовлетворительное", first.Condition);
        Assert.Contains("Авито Гарантия", first.BadgeList);
        Assert.StartsWith("https://", first.Image);

        var company = page.Ads[1];
        Assert.True(company.IsCompany);
        Assert.True(company.Promoted);
        Assert.Equal("Продавец 2", company.SellerName);
        Assert.Equal(4.9, company.SellerRating);
        Assert.Equal(2517, company.SellerReviews);
        Assert.StartsWith("Шоссе Энтузиастов", company.Metro);
    }

    [Fact]
    public void Redirect_is_reported_not_followed()
    {
        var page = AvitoParser.Parse(Fixture("redirect.html"));
        Assert.Empty(page.Ads);
        Assert.Equal("https://www.avito.ru/moskva/telefony/iphone_13?context=abc&s=104", page.Redirect);
    }

    [Fact]
    public void Firewall_page_is_detected()
    {
        Assert.True(AvitoParser.LooksBlocked("<div class='firewall-title'>Доступ ограничен: проблема с IP</div>"));
        Assert.False(AvitoParser.LooksBlocked(Fixture("catalog.html")));
    }

    [Fact]
    public void Garbage_gives_empty_page() => Assert.Empty(AvitoParser.Parse("<html>nothing</html>").Ads);
}

public sealed class UrlTests
{
    [Fact]
    public void Keywords_sort_by_date_and_carry_price()
    {
        var url = AvitoClient.BuildUrl(new SearchSpec { Query = "iphone 13", Region = "moskva", MinPrice = 100, MaxPrice = 900 });
        Assert.StartsWith("https://www.avito.ru/moskva?", url);
        Assert.Contains("q=iphone+13", url);
        Assert.Contains("s=104", url);
        Assert.Contains("pmin=100", url);
        Assert.Contains("pmax=900", url);
    }

    [Fact]
    public void Users_own_link_keeps_its_sort()
    {
        var url = AvitoClient.BuildUrl(new SearchSpec { Url = "https://www.avito.ru/moskva/velosipedy?q=stels&s=1" });
        Assert.Contains("s=1", url);
        Assert.DoesNotContain("s=104", url);
    }

    [Fact]
    public void Page_number_replaces_previous()
    {
        var url = AvitoClient.Merge(AvitoClient.Merge("https://www.avito.ru/a?q=1", [("p", "2")]), [("p", "3")]);
        Assert.Equal("https://www.avito.ru/a?q=1&p=3", url);
    }
}

public sealed class RulesTests
{
    private static Ad MakeAd(long id = 1, string title = "iPhone 13, 128 ГБ", long? price = 20000, long ts = 1_000_000,
        string description = "", bool company = false, bool promoted = false, string seller = "") =>
        new(id, title, $"https://www.avito.ru/x_{id}", price, ts, Description: description, IsCompany: company,
            Promoted: promoted, SellerName: seller);

    [Fact]
    public void Include_matches_word_forms_but_not_longer_numbers()
    {
        var spec = new SearchSpec { Include = ["айфон 13"] };
        Assert.Null(Rules.RejectReason(spec, MakeAd(title: "Продам айфона 13 128"), 0));
        Assert.NotNull(Rules.RejectReason(spec, MakeAd(title: "Айфон 130"), 0));
    }

    [Fact]
    public void Exclude_checks_title_only()
    {
        var spec = new SearchSpec { Exclude = ["чехол"] };
        Assert.Equal("в заголовке «чехол»", Rules.RejectReason(spec, MakeAd(title: "Чехол для iPhone 13"), 0));
        Assert.Null(Rules.RejectReason(spec, MakeAd(description: "чехол в подарок"), 0));
    }

    [Fact]
    public void Exclude_description_handles_yo()
    {
        var spec = new SearchSpec { ExcludeDescription = ["плёнка"] };
        Assert.Equal("в описании «плёнка»", Rules.RejectReason(spec, MakeAd(description: "пленка поклеена"), 0));
    }

    [Fact]
    public void Simple_rules()
    {
        Assert.Equal("цена выше максимума", Rules.RejectReason(new SearchSpec { MaxPrice = 10000 }, MakeAd(), 0));
        Assert.Equal("цена ниже минимума", Rules.RejectReason(new SearchSpec { MinPrice = 30000 }, MakeAd(), 0));
        Assert.Equal("компания", Rules.RejectReason(new SearchSpec { PrivateOnly = true }, MakeAd(company: true), 0));
        Assert.Equal("продвинуто", Rules.RejectReason(new SearchSpec { SkipPromoted = true }, MakeAd(promoted: true), 0));
        Assert.Equal("продавец в чёрном списке",
            Rules.RejectReason(new SearchSpec { SellerBlacklist = ["Apple Sfera"] }, MakeAd(seller: "apple sfera"), 0));
    }

    [Fact]
    public void Period_from_and_to()
    {
        const long hour = 3_600_000;
        var spec = new SearchSpec { PeriodFromHours = 24, PeriodToHours = 1 };
        Assert.Equal("старше периода", Rules.RejectReason(spec, MakeAd(ts: 0), 30 * hour));
        Assert.Equal("новее периода", Rules.RejectReason(spec, MakeAd(ts: 0), hour / 2));
        Assert.Null(Rules.RejectReason(spec, MakeAd(ts: 0), 5 * hour));
    }

    [Fact]
    public void Spec_reads_python_json()
    {
        var spec = SearchSpec.FromJson("""{"name": "x", "query": "iphone", "min_price": 15000, "exclude_description": ["icloud"], "pages": 2, "max_age_hours": 48}""");
        Assert.Equal(15000, spec.MinPrice);
        Assert.Equal(["icloud"], spec.ExcludeDescription);
        Assert.Equal(48, spec.OldestHours);
        Assert.Contains("\"min_price\":15000", spec.ToJson());
    }
}

public sealed class ClientTests
{
    private static string Page(params (long Id, long Ts, long Price)[] items)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            loaderData = new
            {
                data = new
                {
                    count = 1000,
                    catalog = new
                    {
                        items = items.Select(i => new { id = i.Id, title = $"ad {i.Id}", sortTimeStamp = i.Ts, priceDetailed = new { value = i.Price }, urlPath = $"/x/{i.Id}" }),
                        pager = new { next = "/next" },
                    },
                },
            },
        });
        return $"<script type=\"mime/invalid\" data-mfe-state=\"true\">{System.Net.WebUtility.HtmlEncode(json)}</script>";
    }

    [Fact]
    public async Task Stops_when_enough_accepted_ads_are_collected()
    {
        var calls = 0;
        using var client = new AvitoClient(new ClientOptions());
        client.Transport = (url, _) =>
        {
            calls++;
            var start = calls * 100;
            return Task.FromResult((200, Page([.. Enumerable.Range(0, 50).Select(i => ((long)(start + i), 2_000_000_000_000L - start - i, 10L))])));
        };

        var ads = (await client.SearchAsync(new SearchSpec { Query = "x", MaxItems = 60 }, null, _ => true, null, default)).Ads;
        Assert.Equal(2, calls);
        Assert.Equal(100, ads.Count);
    }

    [Fact]
    public async Task Rejected_ads_do_not_eat_the_cap()
    {
        var calls = 0;
        using var client = new AvitoClient(new ClientOptions());
        client.Transport = (_, _) =>
        {
            calls++;
            return Task.FromResult((200, Page([.. Enumerable.Range(0, 50).Select(i => ((long)(calls * 100 + i), 2_000_000_000_000L - calls * 100 - i, 10L))])));
        };

        await client.SearchAsync(new SearchSpec { Query = "x", MaxItems = 50 }, null, a => a.Id % 2 == 0, null, default);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Stops_past_the_period()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var calls = 0;
        using var client = new AvitoClient(new ClientOptions());
        client.Transport = (_, _) =>
        {
            calls++;
            // Каждая страница — на 10 часов старше предыдущей.
            var ts = now - calls * 10 * 3_600_000L;
            return Task.FromResult((200, Page([.. Enumerable.Range(0, 50).Select(i => ((long)(calls * 100 + i), ts - i, 10L))])));
        };

        await client.SearchAsync(new SearchSpec { Query = "x", MaxItems = 1000, PeriodFromHours = 25 }, null, _ => true, null, default);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Rotates_session_on_block_and_recovers()
    {
        var calls = 0;
        using var client = new AvitoClient(new ClientOptions());
        client.Transport = (_, _) => Task.FromResult(++calls == 1 ? (439, "firewall") : (200, Page((1, 5, 10))));
        var html = await client.FetchAsync("https://www.avito.ru/x", default);
        Assert.Contains("data-mfe-state", html);
        Assert.Equal(2, calls);
    }
}

public sealed class StoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"avitomap-test-{Guid.NewGuid():N}.db");
    private readonly AvitoStore _store;

    public StoreTests() => _store = new AvitoStore(_path);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _path, _path + "-wal", _path + "-shm" }) if (File.Exists(f)) File.Delete(f);
    }

    private static Ad MakeAd(long id, long? price = 20000, long ts = 1000, string title = "iPhone 13") =>
        new(id, title, $"https://www.avito.ru/x_{id}", price, ts);

    [Fact]
    public void Price_change_and_bump_are_tracked()
    {
        Assert.Equal([1], _store.SaveAds([MakeAd(1, 20000, 1000)]).NewAds);
        var second = _store.SaveAds([MakeAd(1, 18000, 5000)]);
        Assert.Equal((20000L, 18000L), (second.PriceChanged[1].Was, second.PriceChanged[1].Now));
        Assert.Contains(1L, second.Bumped);
    }

    [Fact]
    public void Hits_report_only_first_sighting()
    {
        var sid = _store.UpsertSearch(new SearchSpec { Name = "s", Query = "q" });
        _store.SaveAds([MakeAd(1), MakeAd(2)]);
        Assert.Equal(2, _store.RecordHits(sid, new Dictionary<long, string?> { [1] = null, [2] = "компания" }).Count);
        Assert.Empty(_store.RecordHits(sid, new Dictionary<long, string?> { [1] = null, [2] = null }));
    }

    [Fact]
    public void Notified_only_after_marking_and_price_drop_noticed()
    {
        var sid = _store.UpsertSearch(new SearchSpec { Name = "s", Query = "q" });
        _store.SaveAds([MakeAd(1, 20000)]);
        _store.RecordHits(sid, new Dictionary<long, string?> { [1] = null });
        Assert.Single(_store.Pending(sid));
        _store.MarkNotified(sid, [1]);
        Assert.Empty(_store.Pending(sid));
        _store.SaveAds([MakeAd(1, 18000)]);
        var drop = Assert.Single(_store.PriceDrops(sid, 5));
        Assert.Equal(20000, drop.Was);
    }

    [Fact]
    public void Creation_bound_comes_from_newer_ids()
    {
        _store.SaveAds([MakeAd(100, ts: 90_000_000), MakeAd(200, ts: 5000), MakeAd(300, ts: 80_000_000)]);
        var dates = _store.CreationDates();
        Assert.Equal(5000, dates.Bound(100));
        Assert.Equal(5000, dates.Bound(200));

        var sid = _store.UpsertSearch(new SearchSpec { Name = "s", Query = "q" });
        _store.RecordHits(sid, new Dictionary<long, string?> { [100] = null, [200] = null, [300] = null });
        var rows = _store.MapRows(sid).ToDictionary(r => r.Id);
        Assert.True(rows[100].Bumped);
        Assert.False(rows[200].Bumped);
    }

    [Fact]
    public void Refilter_applies_new_rules_without_announcing()
    {
        var sid = _store.UpsertSearch(new SearchSpec { Name = "s", Query = "q", Exclude = ["чехол"] });
        _store.SaveAds([MakeAd(1, title: "Чехол iPhone 13")]);
        _store.RecordHits(sid, new Dictionary<long, string?> { [1] = "в заголовке «чехол»" });

        var telegram = new Telegram(new HttpClient(), "", "");
        new Scanner(_store, new AvitoClient(new ClientOptions()), () => telegram).Refilter(sid, new SearchSpec { Name = "s", Query = "q" });
        Assert.Null(_store.MapRows(sid)[0].Rejected);
        Assert.Empty(_store.Pending(sid));
    }

    [Fact]
    public void Breakdown_round_trips()
    {
        var sid = _store.UpsertSearch(new SearchSpec { Name = "s", Query = "q" });
        _store.SaveBreakdown(sid, "итог", "m", "{}", [("Пак А", "о чём", "вывод", [1, 2]), ("Пак Б", "", "", [3])]);
        var loaded = _store.LoadBreakdown(sid)!;
        Assert.Equal("итог", loaded.Summary);
        Assert.Equal(["Пак А", "Пак Б"], loaded.Packs.Select(p => p.Name));
        Assert.Equal([1L, 2L], loaded.Packs[0].AdIds.Order());

        _store.SaveBreakdown(sid, "второй", "m", "{}", [("Пак В", "", "", [4])]);
        Assert.Single(_store.LoadBreakdown(sid)!.Packs);
    }

    [Fact]
    public void Opens_the_python_database_schema()
    {
        // Вторая миграция поверх первой — и повторное открытие ничего не ломает.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _ = new AvitoStore(_path);
        _ = new AvitoStore(_path);
    }
}

public sealed class CreationDateTests
{
    [Fact]
    public void Estimate_interpolates_and_extrapolates_by_id()
    {
        const long hour = 3_600_000;
        var points = new List<(long, long, long)>
        {
            (10_000, 10 * hour, 10 * hour + 60_000),
            (11_000, 11 * hour, 11 * hour + 60_000),
            (12_000, 12 * hour, 12 * hour + 60_000),
            (10_500, (long)(12.5 * hour), (long)(12.5 * hour)),
            (5_000, (long)(12.7 * hour), (long)(12.7 * hour)),
        };
        var dates = CreationDates.From(points);
        Assert.Equal((long)(10.5 * hour), dates.Estimate(10_500));
        Assert.Equal(5 * hour, dates.Estimate(5_000));
    }

    [Fact]
    public void No_estimate_from_mass_bump()
    {
        var dates = CreationDates.From([(100, 5000, 5001), (200, 5000, 5001), (300, 5000, 5001)]);
        Assert.Equal(dates.Bound(100), dates.Estimate(100));
    }
}

public sealed class PackTests
{
    private static MapRow Row(long id, long price, string title, bool rejected = false) =>
        new(new Ad(id, title, $"u{id}", price, 1_000_000), 1_000_000, 1_000_000, 0, 1_000_000, rejected ? "x" : null, []);

    [Fact]
    public void Brief_numbers_rows_by_price_and_skips_rejected()
    {
        var brief = PackBrief.Build("iphone", [Row(1, 300, "b"), Row(2, 100, "a"), Row(3, 50, "c", rejected: true)], 2_000_000);
        Assert.Equal([2L, 1L], brief.Numbered.Select(r => r.Id));
        Assert.Contains("#1 | a | 100", brief.Text);
        Assert.Equal(2L, brief.Row(1)!.Id);
        Assert.Null(brief.Row(9));
    }

    [Fact]
    public void Reads_fenced_answer()
    {
        var found = PackJson.Read("Вот:\n```json\n{\"summary\": \"s\", \"packs\": [{\"name\": \"A\", \"ads\": [1, \"2\"]}]}\n```");
        Assert.NotNull(found);
        Assert.Equal("A", found!.Packs[0].Name);
        Assert.Equal([1, 2], found.Packs[0].Ads);
    }

    [Fact]
    public void Garbage_answer_is_null() => Assert.Null(PackJson.Read("не JSON вовсе"));
}
