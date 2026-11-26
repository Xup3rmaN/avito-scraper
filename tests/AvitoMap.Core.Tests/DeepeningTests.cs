using System.Net;
using System.Text.Json;
using AvitoMap.Core.Monitoring;
using AvitoMap.Core.Search;
using AvitoMap.Core.Sources.Avito;
using AvitoMap.Core.Storage;

namespace AvitoMap.Core.Tests;

/// <summary>
/// «Поставил 12 дней, а собралось за 12 часов»: потолок, покрытие периода и
/// то, что повторный проход уходит глубже, а не набирает те же страницы.
/// </summary>
public sealed class DeepeningTests : IDisposable
{
    private const long Hour = 3_600_000;
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"avitomap-deep-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _path, _path + "-wal", _path + "-shm" }) if (File.Exists(f)) File.Delete(f);
    }

    /// <summary>Выдача, где страница N — 50 объявлений возрастом около N часов.</summary>
    private (int Status, string Body) Feed(string url, int lastPage = 30)
    {
        var p = url.Contains("p=") ? int.Parse(url.Split("p=")[1].Split('&')[0]) : 1;
        var items = Enumerable.Range(0, 50).Select(i => new
        {
            id = 1_000_000 - p * 100 - i,
            title = $"ad {p}-{i}",
            sortTimeStamp = _now - p * Hour - i * 1000,
            priceDetailed = new { value = 1000 },
            urlPath = $"/x/{p}-{i}",
        });
        var json = JsonSerializer.Serialize(new
        {
            loaderData = new { data = new { catalog = new { items, pager = new { next = p < lastPage ? "/next" : null } } } },
        });
        return (200, $"<script type=\"mime/invalid\" data-mfe-state=\"true\">{WebUtility.HtmlEncode(json)}</script>");
    }

    [Fact]
    public async Task Known_ads_do_not_eat_the_cap()
    {
        var calls = 0;
        using var client = new AvitoClient(new ClientOptions());
        client.Transport = (url, _) => { calls++; return Task.FromResult(Feed(url)); };

        var known = Enumerable.Range(0, 100).Select(i => (long)(1_000_000 - (i < 50 ? 100 : 200) - i % 50)).ToHashSet();
        var outcome = await client.SearchAsync(new SearchSpec { Query = "x", MaxItems = 50 }, null, _ => true, null, default, known);

        Assert.Equal(3, calls);
        Assert.Equal(StopReason.Cap, outcome.Stop);
        Assert.Equal(50, outcome.Accepted);
    }

    [Fact]
    public async Task Period_wins_over_the_cap_and_is_reported()
    {
        using var client = new AvitoClient(new ClientOptions());
        client.Transport = (url, _) => Task.FromResult(Feed(url));
        var outcome = await client.SearchAsync(new SearchSpec { Query = "x", MaxItems = 5000, PeriodFromHours = 3.5 }, null, _ => true, null, default);
        Assert.Equal(StopReason.Period, outcome.Stop);
        Assert.Equal(4, outcome.Pages);
    }

    [Fact]
    public async Task End_of_feed_is_reported()
    {
        using var client = new AvitoClient(new ClientOptions());
        client.Transport = (url, _) => Task.FromResult(Feed(url, lastPage: 2));
        var outcome = await client.SearchAsync(new SearchSpec { Query = "x", MaxItems = 5000 }, null, _ => true, null, default);
        Assert.Equal(StopReason.End, outcome.Stop);
    }

    [Fact]
    public async Task Second_scan_goes_deeper_until_the_period_is_covered()
    {
        var store = new AvitoStore(_path);
        using var client = new AvitoClient(new ClientOptions());
        var pages = new List<int>();
        client.Transport = (url, _) =>
        {
            pages.Add(url.Contains("p=") ? int.Parse(url.Split("p=")[1].Split('&')[0]) : 1);
            return Task.FromResult(Feed(url));
        };
        var scanner = new Scanner(store, client, () => new Telegram(new HttpClient(), "", ""));
        var spec = new SearchSpec { Name = "s", Query = "x", MaxItems = 50, PeriodFromHours = 2.5 };
        var id = store.UpsertSearch(spec);

        var first = await scanner.ScanAsync(id, spec, null, default);
        Assert.Equal(StopReason.Cap, first.Stop);
        Assert.False(first.Covered);
        Assert.Equal([1], pages);

        pages.Clear();
        var second = await scanner.ScanAsync(id, spec, null, default);
        Assert.Equal([1, 2], pages);
        Assert.False(second.Covered);

        pages.Clear();
        var third = await scanner.ScanAsync(id, spec, null, default);
        Assert.Equal(StopReason.Period, third.Stop);
        Assert.True(third.Covered);

        // Период покрыт — дальше проходы только добирают новое.
        pages.Clear();
        var fourth = await scanner.ScanAsync(id, spec, null, default);
        Assert.Equal(StopReason.Seen, fourth.Stop);
        Assert.Equal([1], pages);
    }
}

public sealed class ScheduledScanTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"avitomap-sched-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _path, _path + "-wal", _path + "-shm" }) if (File.Exists(f)) File.Delete(f);
    }

    [Fact]
    public async Task Scheduled_scan_takes_only_new_and_does_not_dig()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var store = new AvitoStore(_path);
        using var client = new AvitoClient(new ClientOptions());
        var pages = new List<int>();
        client.Transport = (url, _) =>
        {
            var p = url.Contains("p=") ? int.Parse(url.Split("p=")[1].Split('&')[0]) : 1;
            pages.Add(p);
            var items = Enumerable.Range(0, 50).Select(i => new
            {
                id = 1_000_000 - p * 100 - i, title = "x", sortTimeStamp = now - p * 3_600_000L - i * 1000,
                priceDetailed = new { value = 1000 }, urlPath = $"/x/{p}-{i}",
            });
            var json = JsonSerializer.Serialize(new { loaderData = new { data = new { catalog = new { items, pager = new { next = "/n" } } } } });
            return Task.FromResult((200, $"<script type=\"mime/invalid\" data-mfe-state=\"true\">{WebUtility.HtmlEncode(json)}</script>"));
        };
        var scanner = new Scanner(store, client, () => new Telegram(new HttpClient(), "", ""));
        var spec = new SearchSpec { Name = "s", Query = "x", MaxItems = 50, PeriodFromHours = 10 };
        var id = store.UpsertSearch(spec);

        await scanner.ScanAsync(id, spec, null, default);
        pages.Clear();
        var scheduled = await scanner.ScanAsync(id, spec, null, default, deepen: false);

        Assert.Equal([1], pages);
        Assert.Equal(StopReason.Seen, scheduled.Stop);
        Assert.False(scheduled.Covered);
    }
}

public sealed class RetryTests
{
    [Fact]
    public async Task Retries_are_reported_and_give_up_after_four()
    {
        using var client = new AvitoClient(new ClientOptions());
        var calls = 0;
        client.Transport = (_, _) => { calls++; return Task.FromResult((439, "firewall")); };
        var told = new List<RetryInfo>();
        client.OnRetry = told.Add;

        await Assert.ThrowsAsync<AvitoBlockedException>(() => client.FetchAsync("https://www.avito.ru/x", default));
        Assert.Equal(4, calls);
        Assert.Equal([2, 3, 4], told.Select(t => t.Attempt));
        Assert.All(told, t => Assert.Equal(439, t.Status));
        Assert.Equal(TimeSpan.FromSeconds(60), told[^1].Wait);
    }
}

public sealed class ExhaustedTests
{
    [Fact]
    public async Task Stops_when_pages_bring_nothing_new()
    {
        var calls = 0;
        using var client = new AvitoClient(new ClientOptions());
        client.Transport = (_, _) =>
        {
            calls++;
            var items = Enumerable.Range(0, 50).Select(i => new
            {
                id = 1_000_000 - calls * 100 - i, title = "x", sortTimeStamp = 2_000_000_000_000L - calls * 100 - i,
                priceDetailed = new { value = 100 }, urlPath = $"/x/{calls}-{i}",
            });
            var json = System.Text.Json.JsonSerializer.Serialize(new { loaderData = new { data = new { catalog = new { items, pager = new { next = "/n" } } } } });
            return Task.FromResult((200, $"<script type=\"mime/invalid\" data-mfe-state=\"true\">{System.Net.WebUtility.HtmlEncode(json)}</script>"));
        };

        // Подходит только первая страница — дальше одни копии.
        var outcome = await client.SearchAsync(new SearchSpec { Query = "x", MaxItems = 250 }, null, a => a.Id > 1_000_000 - 200, null, default);
        Assert.Equal(StopReason.Exhausted, outcome.Stop);
        Assert.Equal(4, calls);
    }
}

public sealed class BrowserSourceTests
{
    [Fact]
    public async Task Pages_come_from_the_browser_when_it_is_on()
    {
        var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "catalog.html"));
        var asked = new List<string>();
        using var client = new AvitoClient(new ClientOptions { DelayMin = 0, DelayMax = 0 })
        {
            Browser = (url, _) => { asked.Add(url); return Task.FromResult((200, html)); },
        };
        var body = await client.FetchAsync("https://www.avito.ru/moskva?q=iphone", default);
        Assert.Single(asked);
        Assert.Equal(3, AvitoParser.Parse(body).Ads.Count);
    }
}

public sealed class FloodTests
{
    [Fact]
    public async Task One_sellers_flood_is_not_the_end_of_the_market()
    {
        var calls = 0;
        using var client = new AvitoClient(new ClientOptions());
        client.Transport = (_, _) =>
        {
            calls++;
            // Страницы 2–5 — флуд одного продавца, дальше снова разные.
            var flood = calls is >= 2 and <= 5;
            var items = Enumerable.Range(0, 50).Select(i => new
            {
                id = 1_000_000 - calls * 100 - i, title = "x", sortTimeStamp = 2_000_000_000_000L - calls * 100 - i,
                priceDetailed = new { value = 100 }, urlPath = $"/x/{calls}-{i}",
                iva = new
                {
                    UserInfoStep = new[]
                    {
                        new { componentData = new { component = "seller-info" },
                              payload = new { profile = new { title = flood && i < 49 ? "Games VR" : $"p{calls}-{i}", link = flood && i < 49 ? "/brands/gvr" : $"/brands/p{calls}{i}" } } },
                    },
                },
            });
            var json = System.Text.Json.JsonSerializer.Serialize(new { loaderData = new { data = new { catalog = new { items, pager = new { next = "/n" } } } } });
            return Task.FromResult((200, $"<script type=\"mime/invalid\" data-mfe-state=\"true\">{System.Net.WebUtility.HtmlEncode(json)}</script>"));
        };

        // Флуд не подходит (его срезал бы лимит), остальные — подходят.
        var outcome = await client.SearchAsync(new SearchSpec { Query = "x", MaxItems = 80 }, null, a => a.SellerName != "Games VR", null, default);
        Assert.NotEqual(StopReason.Exhausted, outcome.Stop);
        Assert.Equal(StopReason.Cap, outcome.Stop);
        Assert.True(calls >= 6);
    }
}
