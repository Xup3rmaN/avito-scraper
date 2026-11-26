using System.Net;
using AvitoMap.Core.Model;
using AvitoMap.Core.Search;

namespace AvitoMap.Core.Sources.Avito;

public sealed class AvitoBlockedException(string message) : Exception(message);

public sealed record ClientOptions
{
    /// <summary>Пауза между запросами, секунды: случайная в этих пределах. Меньше ~5 — и приходит 439.</summary>
    public double DelayMin { get; init; } = 6;

    public double DelayMax { get; init; } = 12;

    public string Proxy { get; init; } = "";

    /// <summary>Ссылка мобильного прокси «сменить IP», дёргается при блокировке.</summary>
    public string ProxyChangeUrl { get; init; } = "";
}

/// <summary>Ход сбора — для строки состояния и растущего облака точек.</summary>
/// <param name="Accepted">Новых подошедших — тех, что считаются в потолок.</param>
/// <param name="OldestTs">Докуда в прошлое дошёл сбор.</param>
public sealed record ScanProgress(int Page, int Seen, int Accepted, long? OldestTs, IReadOnlyList<Ad> PageAds);

/// <summary>Почему сбор остановился — человеку это надо знать, а не гадать.</summary>
public enum StopReason
{
    /// <summary>Набран потолок «сколько искать».</summary>
    Cap,
    /// <summary>Дошли до начала периода.</summary>
    Period,
    /// <summary>Пошли объявления, виденные прошлым проходом.</summary>
    Seen,
    /// <summary>Выдача кончилась.</summary>
    End,
    /// <summary>Авито не отдаёт дальше сотой страницы.</summary>
    PageLimit,
    /// <summary>Несколько страниц подряд почти без нового — дальше копии и повторы.</summary>
    Exhausted,
}

/// <summary>
/// Повтор запроса: что ответил Авито и сколько ждать. Без этого сбор во время
/// повторов просто молчал минутами, и казалось, что он завис.
/// </summary>
/// <param name="Status">Код ответа; 0 — сеть не ответила вовсе (обрыв, смена VPN).</param>
public sealed record RetryInfo(int Attempt, int Attempts, int Status, TimeSpan Wait);

public sealed record SearchOutcome(IReadOnlyList<Ad> Ads, StopReason Stop, long? OldestTs, int Pages, int Accepted);

/// <summary>
/// Запросы к Авито.
///
/// Что выяснилось на живом сайте и на чём построен клиент:
/// <list type="bullet">
/// <item>HttpClient из .NET проходит файрвол при паузах в несколько секунд —
/// в отличие от Chrome-отпечатка curl_cffi, который получал 429 сразу.</item>
/// <item>После десятка быстрых запросов приходит 439. Блок висит на куках
/// сессии: новая сессия с другим заголовком браузера снова получает 200.
/// Поэтому на блок клиент отвечает сменой сессии, а не простым ожиданием.</item>
/// <item>Не снялось и так — значит, забанен IP: помогает пауза или смена IP
/// у мобильного прокси.</item>
/// </list>
/// </summary>
public sealed class AvitoClient : IDisposable
{
    private static readonly string[] Agents =
    [
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:133.0) Gecko/20100101 Firefox/133.0",
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 14_5) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Safari/605.1.15",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0",
    ];

    private const string SortByDate = "104";

    private readonly ClientOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Random _random = new();
    private HttpClient? _http;
    private int _agent;
    private DateTime _lastRequest = DateTime.MinValue;

    public AvitoClient(ClientOptions options) => _options = options;

    /// <summary>Для тестов: подменить сеть.</summary>
    internal Func<string, CancellationToken, Task<(int Status, string Body)>>? Transport { get; set; }

    /// <summary>
    /// Качать страницы настоящим браузером, а не запросами из кода.
    ///
    /// На выдаче, как и на страницах объявлений, запрос из кода получает 439
    /// заметно чаще: файрвол Авито смотрит, как клиент устроен, и проверяет
    /// скриптом, браузер ли перед ним. Невидимый Edge эту проверку проходит
    /// сам и держит свои куки. Паузы между запросами остаются те же — это
    /// вежливость, а не обход.
    /// </summary>
    public Func<string, CancellationToken, Task<(int Status, string Body)>>? Browser { get; set; }

    /// <summary>
    /// Сбросить куки браузера — новая сессия. Смена сессии снимала 439 сразу,
    /// пока выдачу качал HttpClient; браузер же держал свои куки, и повтор
    /// стучался с той же меченой сессией, пока блок не остынет сам.
    /// </summary>
    public Func<Task>? ResetBrowser { get; set; }

    private HttpClient Session()
    {
        if (_http is not null) return _http;

        var handler = new SocketsHttpHandler
        {
            CookieContainer = new CookieContainer(),
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
        };
        if (!string.IsNullOrWhiteSpace(_options.Proxy))
            handler.Proxy = new WebProxy(_options.Proxy);

        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", Agents[_agent % Agents.Length]);
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "ru-RU,ru;q=0.9,en;q=0.5");
        return _http = http;
    }

    private void Rotate()
    {
        _agent++;
        _http?.Dispose();
        _http = null;
    }

    private async Task ChangeIpAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.ProxyChangeUrl)) return;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            await http.GetAsync(_options.ProxyChangeUrl, ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Смена IP не должна ронять сбор.
        }
    }

    private async Task PaceAsync(CancellationToken ct)
    {
        var pause = _options.DelayMin + _random.NextDouble() * Math.Max(0, _options.DelayMax - _options.DelayMin);
        var wait = _lastRequest + TimeSpan.FromSeconds(pause) - DateTime.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
    }

    /// <param name="attempt">
    /// Повторы чередуют браузер и запрос из кода: у них разные сессии и
    /// разный отпечаток, и блок одного часто не касается другого.
    /// </param>
    private async Task<(int Status, string Body)> GetAsync(string url, CancellationToken ct, int attempt = 0)
    {
        if (Transport is not null) return await Transport(url, ct).ConfigureAwait(false);
        if (Browser is not null && attempt % 2 == 0)
        {
            if (attempt > 0 && ResetBrowser is not null) await ResetBrowser().ConfigureAwait(false);
            // -1 — браузера нет (не встал движок WebView2): тогда по-старому.
            var page = await Browser(url, ct).ConfigureAwait(false);
            if (page.Status != -1) return page;
        }
        using var response = await Session().GetAsync(url, ct).ConfigureAwait(false);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    /// <summary>Сообщает о каждом повторе — для строки состояния.</summary>
    public Action<RetryInfo>? OnRetry { get; set; }

    /// <summary>
    /// Пауза перед повтором, по номеру попытки. Короткая: блок по куки снимается
    /// сменой сессии сразу, а бан по IP пятиминутным ожиданием не лечится —
    /// после четвёртой попытки сбор честно останавливается, а не ждёт полчаса.
    /// </summary>
    private static TimeSpan Backoff(int attempt) => attempt switch
    {
        0 => TimeSpan.Zero,
        1 => TimeSpan.FromSeconds(5),
        2 => TimeSpan.FromSeconds(30),
        _ => TimeSpan.FromSeconds(60),
    };

    public async Task<string> FetchAsync(string url, CancellationToken ct, int attempts = 4)
    {
        // Сбор по расписанию и кнопка «собрать сейчас» ходят из разных мест;
        // запросы должны идти строго по очереди, иначе паузы теряют смысл.
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                if (Transport is null) await PaceAsync(ct).ConfigureAwait(false);

                (int Status, string Body) answer;
                try
                {
                    answer = await GetAsync(url, ct, attempt).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    _lastRequest = DateTime.UtcNow;
                    Rotate();
                    if (attempt < attempts - 1)
                    {
                        var wait = TimeSpan.FromSeconds(5 * (attempt + 1));
                        OnRetry?.Invoke(new RetryInfo(attempt + 2, attempts, 0, wait));
                        await Task.Delay(wait, ct).ConfigureAwait(false);
                    }
                    continue;
                }
                _lastRequest = DateTime.UtcNow;

                if (answer.Status == 200 && !AvitoParser.LooksBlocked(answer.Body)) return answer.Body;

                Rotate();
                if (attempt >= attempts - 1) break;

                // Первая смена сессии почти всегда помогает сразу. Дальше это
                // бан по IP, и стучаться каждые несколько секунд — верный
                // способ его продлить.
                var pause = Backoff(attempt + 1);
                OnRetry?.Invoke(new RetryInfo(attempt + 2, attempts, answer.Status, pause));
                if (attempt >= 1 && Transport is null) await ChangeIpAsync(ct).ConfigureAwait(false);
                if (Transport is null && pause > TimeSpan.Zero) await Task.Delay(pause, ct).ConfigureAwait(false);
            }
            throw new AvitoBlockedException("Авито не пускает — подождите или включите прокси");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Страница выдачи и адрес, на котором она в итоге нашлась.</summary>
    public async Task<(AvitoPage Page, string Url)> FetchPageAsync(string url, CancellationToken ct)
    {
        for (var hop = 0; hop < 3; hop++)
        {
            var page = AvitoParser.Parse(await FetchAsync(url, ct).ConfigureAwait(false));
            if (page.Redirect is null) return (page, url);
            url = page.Redirect;
        }
        return (AvitoPage.Empty, url);
    }

    /// <summary>
    /// Объявления поиска, от новых к старым.
    ///
    /// Листание останавливается по первому из условий: страница целиком старше
    /// периода; набрано <see cref="SearchSpec.MaxItems"/> новых подошедших;
    /// страница целиком старше <paramref name="sinceTs"/> — самого нового,
    /// виденного прошлым проходом.
    ///
    /// В потолок идут только объявления, которых нет в <paramref name="known"/>.
    /// Иначе повторный сбор упирался бы в потолок на тех же первых страницах и
    /// никогда не уходил глубже: поставили «за 12 дней», первый проход набрал
    /// 300 за 17 часов — и второй набирал бы те же 300. Теперь уже собранные
    /// страницы пролистываются бесплатно, и каждый проход уходит дальше.
    /// </summary>
    public async Task<SearchOutcome> SearchAsync(
        SearchSpec spec,
        long? sinceTs,
        Func<Ad, bool> accepts,
        Action<ScanProgress>? progress,
        CancellationToken ct,
        IReadOnlySet<long>? known = null)
    {
        var url = BuildUrl(spec);
        var found = new Dictionary<long, Ad>();
        var accepted = 0;
        long? oldestTs = null;
        var stop = StopReason.PageLimit;
        var pagesForCap = (int)Math.Ceiling(spec.MaxItems / 50.0) * 3 + (known?.Count ?? 0) / 50;
        var maxPages = Math.Clamp(pagesForCap, 1, MaxPages);
        var number = 0;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Страницы подряд, давшие не больше одного нового подходящего. На
        // рынке услуг, где два десятка продавцов размножили объявления по
        // городам, лимит и отсев повторов оставляют десятки предложений, и
        // потолок в 250 недостижим: без этой остановки сбор листал бы, пока
        // Авито его не заблокирует.
        const int BarrenPages = 3;
        var barren = 0;

        for (number = 1; number <= maxPages; number++)
        {
            AvitoPage page;
            if (number == 1)
            {
                (page, var final) = await FetchPageAsync(url, ct).ConfigureAwait(false);
                // Редирект мог потерять цену и сортировку — вернуть их.
                if (final != url) url = Merge(final, PriceParams(spec).Append(("s", SortByDate)), keepExisting: true);
            }
            else
            {
                (page, _) = await FetchPageAsync(Merge(url, [("p", number.ToString())]), ct).ConfigureAwait(false);
            }

            var acceptedBefore = accepted;
            foreach (var ad in page.Ads)
                if (found.TryAdd(ad.Id, ad) && known?.Contains(ad.Id) != true && accepts(ad)) accepted++;
            // Пустой считается страница, где в основном новые для нас объявления,
            // а подходящих среди них почти нет. Уже собранные страницы при
            // повторном сборе пролистываются впустую законно — их не считаем.
            var unknown = page.Ads.Count(a => known?.Contains(a.Id) != true);

            // Флуд — не конец рынка. Продавец, поднимающий копии по всем
            // городам разом, забивает верх выдачи «сначала новые» целиком: на
            // живой выдаче «установка программ» один «Games VR» занял 152
            // объявления из 200 на первых четырёх страницах. Новых там нет не
            // потому, что рынок кончился, а потому, что его заслонили, — глубже
            // идут другие продавцы. Страница, которую больше чем наполовину
            // занял один продавец, в счёт пустых не идёт.
            var flood = page.Ads.Count > 0
                        && page.Ads.GroupBy(a => SellerLimit.Key(a) ?? "ad:" + a.Id).Max(g => g.Count()) * 2 > page.Ads.Count;
            if (unknown >= page.Ads.Count / 2 && !flood) barren = accepted - acceptedBefore <= 1 ? barren + 1 : 0;

            if (page.Ads.Count > 0)
            {
                var pageOldest = page.Ads.Min(a => a.SortTs);
                oldestTs = oldestTs is { } o ? Math.Min(o, pageOldest) : pageOldest;
            }
            progress?.Invoke(new ScanProgress(number, found.Count, accepted, oldestTs, page.Ads));

            if (page.Ads.Count == 0 || page.NextUrl is null) { stop = StopReason.End; break; }
            if (spec.OldestHours is { } hours && nowMs - page.Ads.Min(a => a.SortTs) > hours * 3_600_000) { stop = StopReason.Period; break; }
            if (accepted >= spec.MaxItems) { stop = StopReason.Cap; break; }
            if (sinceTs is { } since && page.Ads.Min(a => a.SortTs) < since) { stop = StopReason.Seen; break; }
            if (barren >= BarrenPages) { stop = StopReason.Exhausted; break; }
        }

        if (stop == StopReason.PageLimit && maxPages < MaxPages) stop = StopReason.Cap;
        return new SearchOutcome([.. found.Values.OrderByDescending(a => a.SortTs)], stop, oldestTs, Math.Min(number, maxPages), accepted);
    }

    /// <summary>Дальше сотой страницы Авито выдачу не отдаёт.</summary>
    public const int MaxPages = 100;

    public static string BuildUrl(SearchSpec spec)
    {
        var url = !string.IsNullOrWhiteSpace(spec.Url)
            ? spec.Url
            : $"{AvitoParser.Base}/{(string.IsNullOrWhiteSpace(spec.Region) ? "rossiya" : spec.Region)}?q={Uri.EscapeDataString(spec.Query).Replace("%20", "+")}";
        return Merge(url, PriceParams(spec).Prepend(("s", SortByDate)), keepExisting: !string.IsNullOrWhiteSpace(spec.Url));
    }

    private static IEnumerable<(string, string)> PriceParams(SearchSpec spec)
    {
        if (spec.MinPrice is { } min) yield return ("pmin", min.ToString());
        if (spec.MaxPrice is { } max) yield return ("pmax", max.ToString());
    }

    public static string Merge(string url, IEnumerable<(string Key, string Value)> values, bool keepExisting = false)
    {
        var question = url.IndexOf('?');
        var path = question < 0 ? url : url[..question];
        var query = new List<(string Key, string Value)>();
        if (question >= 0)
        {
            foreach (var part in url[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                query.Add(eq < 0 ? (part, "") : (part[..eq], part[(eq + 1)..]));
            }
        }

        foreach (var (key, value) in values)
        {
            var at = query.FindIndex(q => q.Key == key);
            if (at >= 0)
            {
                if (!keepExisting) query[at] = (key, value);
            }
            else
            {
                query.Add((key, value));
            }
        }

        return query.Count == 0 ? path : path + "?" + string.Join("&", query.Select(q => $"{q.Key}={q.Value}"));
    }

    public void Dispose() => _http?.Dispose();
}
