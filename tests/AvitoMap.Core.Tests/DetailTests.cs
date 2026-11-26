using AvitoMap.Core.Analysis;
using AvitoMap.Core.Model;

namespace AvitoMap.Core.Tests;

public sealed class DetailTests
{
    [Fact]
    public void Reads_double_encoded_script_result()
    {
        // Так WebView2 возвращает строку, которую вернул скрипт: JSON внутри JSON.
        var raw = "\"{\\\"blocked\\\":false,\\\"description\\\":\\\"Продам самокат\\\",\\\"views\\\":\\\"1 234 просмотра\\\",\\\"today\\\":\\\"(+12 сегодня)\\\",\\\"date\\\":\\\"· 12 октября в 01:16\\\",\\\"params\\\":\\\"Модель: S3\\\"}\"";
        var (detail, blocked) = AdDetail.FromPage(raw, 1000);
        Assert.False(blocked);
        Assert.Equal(1234, detail!.Views);
        Assert.Equal(12, detail.ViewsToday);
        Assert.Equal("12 октября в 01:16", detail.Date);
        Assert.Equal("Продам самокат", detail.Description);
    }

    [Fact]
    public void Closed_and_blocked_pages_are_told_apart()
    {
        Assert.True(AdDetail.FromPage("\"{\\\"blocked\\\":false,\\\"closed\\\":true,\\\"description\\\":\\\"\\\"}\"", 5).Detail!.Closed);
        Assert.True(AdDetail.FromPage("\"{\\\"blocked\\\":true,\\\"description\\\":\\\"\\\"}\"", 5).Blocked);
        Assert.Null(AdDetail.FromPage("\"{\\\"blocked\\\":false,\\\"description\\\":\\\"\\\",\\\"views\\\":\\\"\\\"}\"", 5).Detail);
    }

    [Fact]
    public void Demand_switches_to_views_once_enough_are_detailed()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        MapRow Row(long id, int? views) => new(new Ad(id, "x", "u", 1000, now - 86_400_000, SellerName: $"p{id}"),
            now - 10 * 86_400_000L, now - 10 * 86_400_000L, 0, now - 2 * 86_400_000L, null, [])
            { Detail = views is null ? null : new AdDetail("d", views, 0, "", "", now) };

        var market = Enumerable.Range(1, 10).Select(i => Row(i, i <= 6 ? 100 : null)).ToList();
        var report = MarketReport.Build(market[0], market, "x", new Dictionary<long, long>(), false, now);
        var demand = report.Axes.Single(a => a.Label == "Актуальный спрос");
        Assert.Equal(0.5, demand.Score!.Value, 2);          // 10 просмотров в день → log10(10)/2
        Assert.Contains("просмотров в день", demand.Reading);
        Assert.Equal(6, report.Views.Count);

        // Три объявления уточнение застало снятыми с публикации — они ушедшие.
        var closed = market.Select((r, i) => i < 3
            ? new MapRow(r.Ad, r.CreatedBy, r.CreatedEst, 0, r.FirstSeen, null, []) { Detail = new AdDetail("", null, null, "", "", now, Closed: true) }
            : r).ToList();
        var withClosed = MarketReport.Build(closed[5], closed, "x", new Dictionary<long, long>(), false, now);
        Assert.True(withClosed.KnowsGone);
        Assert.Equal(3, withClosed.Closed);
    }
}
