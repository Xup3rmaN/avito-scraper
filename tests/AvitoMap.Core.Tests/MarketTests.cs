using AvitoMap.Core.Analysis;
using AvitoMap.Core.Model;
using AvitoMap.Core.Search;
using AvitoMap.Core.Storage;

namespace AvitoMap.Core.Tests;

public sealed class MarketTests : IDisposable
{
    private const long Day = 86_400_000;
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"avitomap-market-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _path, _path + "-wal", _path + "-shm" }) if (File.Exists(f)) File.Delete(f);
    }

    private MapRow Row(long id, long price, string seller = "", int? reviews = null, bool company = false,
        bool promoted = false, long? ts = null, long? firstSeen = null) =>
        new(new Ad(id, $"ad {id}", $"u{id}", price, ts ?? _now - id * 60_000, SellerName: seller,
                SellerReviews: reviews, IsCompany: company, Promoted: promoted),
            CreatedBy: ts ?? _now - id * 60_000, CreatedEst: ts ?? _now - id * 60_000, Bumps: 0,
            FirstSeen: firstSeen ?? _now - 3 * Day, Rejected: null, Prices: []);

    [Fact]
    public void Price_position_counts_cheaper_and_dearer()
    {
        var market = Enumerable.Range(1, 11).Select(i => Row(i, i * 1000)).ToList();
        var report = MarketReport.Build(market[2], market, "x", new Dictionary<long, long>(), false, _now);
        Assert.Equal(0.8, report.Percentile!.Value, 3);   // дешевле 8 из 10 остальных
        Assert.Null(report.Axes.Single(a => a.Label == "Актуальный спрос").Score);
    }

    [Fact]
    public void Shop_dominated_market_scores_low_on_sharing_and_rivals()
    {
        var market = Enumerable.Range(1, 20).Select(i => Row(i, 1000, "Магазин", reviews: 2000, company: true)).ToList();
        var report = MarketReport.Build(market[0], market, "x", new Dictionary<long, long>(), false, _now);
        Assert.Equal(0, report.Axes.Single(a => a.Label == "Спрос поделён").Score);
        Assert.Equal(0, report.Axes.Single(a => a.Label == "Мелкий конкурент").Score);
        Assert.Equal(0, report.Axes.Single(a => a.Label == "Новичок пробивается").Score);
        Assert.Equal(1.0, report.Top3Share);
    }

    [Fact]
    public void Private_market_is_open()
    {
        var market = Enumerable.Range(1, 20).Select(i => Row(i, 1000, $"p{i}", reviews: 1)).ToList();
        var report = MarketReport.Build(market[0], market, "x", new Dictionary<long, long>(), false, _now);
        Assert.Equal(1, report.Axes.Single(a => a.Label == "Новичок пробивается").Score);
        Assert.Equal(1, report.Axes.Single(a => a.Label == "Мелкий конкурент").Score);
        Assert.Equal(20, report.SellerCount);
    }

    [Fact]
    public void Demand_comes_from_gone_ads()
    {
        var market = Enumerable.Range(1, 20).Select(i => Row(i, 1000, $"p{i}")).ToList();
        var gone = Enumerable.Range(1, 4).ToDictionary(i => (long)i, _ => _now - Day);
        var report = MarketReport.Build(market[10], market, "x", gone, true, _now);
        Assert.Equal(0.5, report.Axes.Single(a => a.Label == "Актуальный спрос").Score!.Value, 3);  // 4 из 20 = 20% → 0,5
        Assert.Equal(4, report.Flow.Sum(d => d.Gone));
        Assert.NotNull(report.Overall);
    }

    [Fact]
    public void Gone_ad_is_one_a_deeper_scan_should_have_met()
    {
        var store = new AvitoStore(_path);
        var sid = store.UpsertSearch(new SearchSpec { Name = "s", Query = "q" });
        store.SaveAds([new Ad(1, "a", "u1", 100, _now - 2 * Day), new Ad(2, "b", "u2", 100, _now - 5 * Day)]);
        store.RecordHits(sid, new Dictionary<long, string?> { [1] = null, [2] = null });

        // Проход позже последней встречи, долистал на 3 дня назад: первое он
        // должен был встретить — оно ушло; второе глубже — о нём молчим.
        var scan = store.StartScan(sid);
        store.FinishScan(scan, 0, 0, null, oldestTs: _now - 3 * Day);

        var gone = store.GoneAds(sid);
        Assert.Contains(1L, gone.Keys);
        Assert.DoesNotContain(2L, gone.Keys);
        Assert.Equal(1, store.DepthScans(sid));
    }
}
