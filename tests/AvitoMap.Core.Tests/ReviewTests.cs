using AvitoMap.Core.Analysis;
using AvitoMap.Core.Model;
using AvitoMap.Core.Search;
using AvitoMap.Core.Storage;

namespace AvitoMap.Core.Tests;

public sealed class ReviewTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"avitomap-rev-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _path, _path + "-wal", _path + "-shm" }) if (File.Exists(f)) File.Delete(f);
    }

    private static long Local(int y, int m, int d) => new DateTimeOffset(new DateTime(y, m, d, 12, 0, 0, DateTimeKind.Local)).ToUnixTimeMilliseconds();

    [Fact]
    public void Russian_dates_land_on_the_right_day()
    {
        var now = Local(2026, 10, 21);
        Assert.Equal(Local(2026, 10, 20), SellerProfile.ParseDate("вчера", now));
        Assert.Equal(Local(2026, 10, 6), SellerProfile.ParseDate("6 октября", now));
        Assert.Equal(Local(2025, 12, 5), SellerProfile.ParseDate("5 декабря", now));      // будущего не бывает — прошлый год
        Assert.Equal(Local(2024, 3, 1), SellerProfile.ParseDate("1 марта 2024", now));
        Assert.Null(SellerProfile.ParseDate("давно", now));
    }

    [Fact]
    public void Reads_the_profile_script_result()
    {
        var raw = "\"{\\\"rating\\\":\\\"4,8\\\",\\\"summary\\\":\\\"261 отзыв\\\",\\\"active\\\":\\\"Активные 130\\\",\\\"completed\\\":\\\"Завершённые 122\\\",\\\"since\\\":\\\"На Авито с 2019\\\",\\\"reviews\\\":[{\\\"subtitle\\\":\\\"6 октября · Покупатель\\\",\\\"stage\\\":\\\"Сделка состоялась · Harman Kardon Go + Play 3\\\",\\\"item\\\":\\\"Harman Kardon Go + Play 3\\\",\\\"text\\\":\\\"Всё отлично\\\",\\\"score\\\":\\\"5\\\"}]}\"";
        var (profile, blocked) = SellerProfile.FromPage(raw, Local(2026, 10, 21));
        Assert.False(blocked);
        Assert.Equal(4.8, profile!.Rating);
        Assert.Equal(261, profile.ReviewCount);
        Assert.Equal(122, profile.Completed);
        var review = Assert.Single(profile.Reviews);
        Assert.True(review.Deal);
        Assert.Equal(5, review.Score);
        Assert.Equal("Покупатель", review.Role);
        Assert.Equal("Harman Kardon Go + Play 3", review.Item);
    }

    [Fact]
    public void Review_growth_is_stored_only_when_it_changes_and_becomes_deals()
    {
        var store = new AvitoStore(_path);
        Ad Shop(int reviews) => new(1, "iPhone 13", "u", 100, 1, SellerName: "Магазин", SellerLink: "/brands/m", SellerReviews: reviews, IsCompany: true);
        store.SaveAds([Shop(10)]);
        store.SaveAds([Shop(10)]);
        Thread.Sleep(5);
        store.SaveAds([Shop(13)]);

        var key = SellerLimit.Key(Shop(0))!;
        var stats = store.SellerStats([key]);
        Assert.Equal([10, 13], stats[key].Select(p => p.Reviews));

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var row = new MapRow(Shop(13), 1, 1, 0, 1, null, []);
        var deals = Deals.Build([row], "iphone 13", stats, new Dictionary<string, SellerProfile>(), now);
        Assert.True(deals.KnowsGrowth);
        Assert.Equal(3, deals.Daily.Sum(d => d.Growth));
    }

    [Fact]
    public void Niche_reviews_feed_demand_items_and_complaints()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        const long day = 86_400_000;
        var rows = Enumerable.Range(1, 3).Select(i => new MapRow(
            new Ad(i, "iPhone 13 128 ГБ", "u", 100, now, SellerName: $"Магазин {i}", SellerLink: $"/brands/{i}", IsCompany: true), now, now, 0, now, null, [])).ToList();
        var profiles = rows.ToDictionary(r => SellerLimit.Key(r.Ad)!, r => new SellerProfile(4.9, 50, 10, 40, "", now,
        [
            new SellerReview(now - day, 5, "Покупатель", true, "iPhone 13 128 ГБ", "отлично"),
            new SellerReview(now - 2 * day, 2, "Покупатель", true, "Apple iPhone 13, 256 ГБ", "царапины не показали"),
            new SellerReview(now - 3 * day, 5, "Покупатель", true, "Наушники AirPods", "ок"),
        ]));

        var deals = Deals.Build(rows, "iphone 13", new Dictionary<string, List<(long, int)>>(), profiles, now);
        Assert.Equal(9, deals.AllReviews);
        Assert.Equal(6, deals.NicheReviews);                    // наушники — не ниша
        Assert.Equal(3, deals.Scores[4]);
        Assert.Contains(deals.Complaints, q => q.Text.Contains("царапины"));
        Assert.NotNull(deals.PerSellerMonth);

        var report = MarketReport.Build(rows[0], rows, "x", new Dictionary<long, long>(), false, now, deals);
        Assert.Contains("сделок в месяц", report.Axes.Single(a => a.Label == "Актуальный спрос").Reading);
    }
}

public sealed class ReviewInsightTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"avitomap-ins-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _path, _path + "-wal", _path + "-shm" }) if (File.Exists(f)) File.Delete(f);
    }

    [Fact]
    public void Reads_a_fenced_answer_and_round_trips_through_the_store()
    {
        var answer = "Вот разбор:\n```json\n{\"summary\":\"Ценят честность\",\"praise\":[{\"point\":\"как в описании\",\"count\":\"7\",\"quotes\":[\"всё как в описании\"]}],"
                     + "\"complaints\":[{\"point\":\"скрытые дефекты\",\"count\":2,\"quotes\":[]}],\"sells\":[\"iPhone 13\"],\"advice\":\"Снимайте дефекты\"}\n```";
        var found = AvitoMap.Core.Ai.ReviewFinding.Read(answer);
        Assert.NotNull(found);
        Assert.Equal(7, found!.Praise[0].Count);
        Assert.Equal("скрытые дефекты", found.Complaints[0].Point);

        var store = new AvitoStore(_path);
        store.SaveInsight("1:*", "m", 40, found);
        var loaded = store.LoadInsight("1:*")!.Value;
        Assert.Equal("Ценят честность", loaded.Finding.Summary);
        Assert.Equal(40, loaded.Reviews);
        Assert.Null(store.LoadInsight("2:*"));
    }

    [Fact]
    public void Brief_has_no_author_names_and_caps_the_count()
    {
        var reviews = Enumerable.Range(0, 200).Select(i => new SellerReview(1_000_000_000_000 + i, 5, "Покупатель", true, "iPhone 13", $"отзыв {i}")).ToList();
        var text = AvitoMap.Core.Ai.ReviewBrief.Build("iPhone 13", reviews, nicheOnly: true);
        Assert.Equal(AvitoMap.Core.Ai.ReviewBrief.MaxReviews, text.Split('\n').Count(l => l.Contains("| iPhone 13 |")));
        Assert.DoesNotContain("Покупатель", text);
    }

    [Fact]
    public void Garbage_is_null() => Assert.Null(AvitoMap.Core.Ai.ReviewFinding.Read("не JSON"));
}
