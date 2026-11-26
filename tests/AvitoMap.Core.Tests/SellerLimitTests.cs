using System.Net;
using System.Text.Json;
using AvitoMap.Core.Model;
using AvitoMap.Core.Monitoring;
using AvitoMap.Core.Search;
using AvitoMap.Core.Sources.Avito;
using AvitoMap.Core.Storage;

namespace AvitoMap.Core.Tests;

public sealed class SellerLimitTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"avitomap-limit-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _path, _path + "-wal", _path + "-shm" }) if (File.Exists(f)) File.Delete(f);
    }

    private static Ad Shop(long id, string link = "/brands/shop") => new(id, "x", $"u{id}", 100, 1_000_000 - id, SellerLink: link);

    [Fact]
    public void Keeps_the_first_n_of_a_seller_and_remembers_them()
    {
        var limit = new SellerLimit(2);
        Assert.True(limit.Admit(Shop(1)));
        Assert.True(limit.Admit(Shop(2)));
        Assert.False(limit.Admit(Shop(3)));
        Assert.True(limit.Admit(Shop(1)));                 // однажды принятое — принято
        Assert.True(limit.Admit(Shop(4, "/brands/other")));
    }

    [Fact]
    public void Nameless_private_sellers_are_never_grouped()
    {
        var limit = new SellerLimit(1);
        Assert.True(limit.Admit(new Ad(1, "x", "u", 1, 1)));
        Assert.True(limit.Admit(new Ad(2, "x", "u", 1, 1)));
    }

    [Fact]
    public void Zero_means_no_limit_and_survives_json()
    {
        var spec = SearchSpec.FromJson(new SearchSpec { Name = "s", MaxPerSeller = 0 }.ToJson());
        Assert.Equal(0, spec.MaxPerSeller);
        Assert.Equal(5, SearchSpec.FromJson("""{"name":"old"}""").MaxPerSeller);
        Assert.True(new SellerLimit(0).Admit(Shop(1)));
    }

    [Fact]
    public async Task Shop_copies_do_not_eat_the_cap()
    {
        var store = new AvitoStore(_path);
        using var client = new AvitoClient(new ClientOptions());
        var calls = 0;
        client.Transport = (url, _) =>
        {
            calls++;
            var p = url.Contains("p=") ? int.Parse(url.Split("p=")[1].Split('&')[0]) : 1;
            // Каждая страница: 45 объявлений одного магазина и 5 разных частников.
            var items = Enumerable.Range(0, 50).Select(i => new
            {
                id = 1_000_000 - p * 100 - i, title = "x", sortTimeStamp = 2_000_000_000_000L - p * 100 - i,
                priceDetailed = new { value = 100 }, urlPath = $"/x/{p}-{i}",
                iva = new
                {
                    UserInfoStep = new[]
                    {
                        new { componentData = new { component = "seller-info" },
                              payload = new { profile = new { title = i < 45 ? "Магазин" : $"частник {p}-{i}", link = i < 45 ? "/brands/shop" : $"/brands/p{p}{i}" } } },
                    },
                },
            });
            var json = JsonSerializer.Serialize(new { loaderData = new { data = new { catalog = new { items, pager = new { next = "/n" } } } } });
            return Task.FromResult((200, $"<script type=\"mime/invalid\" data-mfe-state=\"true\">{WebUtility.HtmlEncode(json)}</script>"));
        };
        var scanner = new Scanner(store, client, () => new Telegram(new HttpClient(), "", ""));
        var spec = new SearchSpec { Name = "s", Query = "x", MaxItems = 20, MaxPerSeller = 5, SkipRepeats = false };
        var id = store.UpsertSearch(spec);

        var result = await scanner.ScanAsync(id, spec, null, default);

        // Магазин даёт 5, частники по 5 на страницу: 20 подошедших — на третьей.
        Assert.Equal(3, calls);
        Assert.Equal(20, result.Accepted);
        var verdicts = store.Verdicts(id);
        Assert.Equal(5, store.AdsForSearch(id).Count(a => a.SellerName == "Магазин" && verdicts[a.Id] is null));
        Assert.Contains(verdicts.Values, v => v == "сверх 5 объявлений продавца");
    }

    [Fact]
    public void Refilter_keeps_the_top_of_the_feed()
    {
        var store = new AvitoStore(_path);
        var id = store.UpsertSearch(new SearchSpec { Name = "s", Query = "q", MaxPerSeller = 0 });
        store.SaveAds([.. Enumerable.Range(1, 8).Select(i => Shop(i))]);
        store.RecordHits(id, Enumerable.Range(1, 8).ToDictionary(i => (long)i, _ => (string?)null));

        var scanner = new Scanner(store, new AvitoClient(new ClientOptions()), () => new Telegram(new HttpClient(), "", ""));
        scanner.Refilter(id, new SearchSpec { Name = "s", Query = "q", MaxPerSeller = 3, SkipRepeats = false });

        var kept = store.Verdicts(id).Where(v => v.Value is null).Select(v => v.Key).Order();
        Assert.Equal([1L, 2L, 3L], kept);     // у них самое новое время — верх выдачи
        Assert.Equal([1L, 2L, 3L], store.Pending(id).Select(a => a.Id).Order());  // ждали уведомления и до этого
    }
}

public sealed class SellerKeyTests
{
    [Fact]
    public void Company_network_is_one_seller_across_profiles_and_branches()
    {
        var a = new Ad(1, "x", "u", 1, 1, SellerName: "re:premium", SellerLink: "/brands/a", IsCompany: true);
        var b = new Ad(2, "x", "u", 1, 1, SellerName: "re:premium | Череповец", SellerLink: "/brands/b", IsCompany: true);
        Assert.Equal(SellerLimit.Key(a), SellerLimit.Key(b));

        // Пометки «Компания» нет, но имя — не личное: тот же продавец.
        var c = new Ad(3, "x", "u", 1, 1, SellerName: "re:premium", SellerLink: "/brands/c");
        Assert.Equal(SellerLimit.Key(a), SellerLimit.Key(c));
    }

    [Fact]
    public void Private_namesakes_stay_apart()
    {
        var a = new Ad(1, "x", "u", 1, 1, SellerName: "Александр", SellerLink: "/brands/a");
        var b = new Ad(2, "x", "u", 1, 1, SellerName: "Александр", SellerLink: "/brands/b");
        Assert.NotEqual(SellerLimit.Key(a), SellerLimit.Key(b));
    }
}

public sealed class RepeatsTests
{
    private const long Min = 60_000;

    private static Ad Offer(long id, string title, long price, long ts, string seller = "Games VR") =>
        new(id, title, $"u{id}", price, ts, SellerName: seller, SellerLink: $"/brands/{seller}");

    [Fact]
    public void Same_title_and_price_is_a_repeat_whenever_it_was_posted()
    {
        var r = new Repeats(true);
        Assert.False(r.IsRepeat(Offer(1, "Активация и настройка Quest 2/3", 450, 0)));
        Assert.True(r.IsRepeat(Offer(2, "активация и настройка quest 2/3!", 450, 5 * 86_400_000L)));
        Assert.False(r.IsRepeat(Offer(3, "Активация и настройка Quest 2/3", 450, 0, seller: "Другой")));
    }

    [Fact]
    public void A_batch_posted_together_is_one_offer()
    {
        var r = new Repeats(true);
        Assert.False(r.IsRepeat(Offer(1, "Установка игр на Quest", 450, 0)));
        Assert.True(r.IsRepeat(Offer(2, "Прошивка Quest", 450, 3 * Min)));       // та же цена, разом
        Assert.True(r.IsRepeat(Offer(3, "Установка игр на Quest", 600, 8 * Min)));  // тот же заголовок, разом
        Assert.False(r.IsRepeat(Offer(4, "Прошивка Quest", 600, 60 * Min)));      // другое и позже
    }

    [Fact]
    public void Off_means_nothing_is_a_repeat() =>
        Assert.False(new Repeats(false).IsRepeat(Offer(1, "x", 1, 0)) || new Repeats(false).IsRepeat(Offer(2, "x", 1, 0)));
}

public sealed class WatchTests
{
    [Fact]
    public void Watching_is_off_until_asked_and_survives_saving()
    {
        Assert.False(SearchSpec.FromJson("""{"name":"old"}""").Watch);
        Assert.True(SearchSpec.FromJson(new SearchSpec { Name = "s", Watch = true }.ToJson()).Watch);
    }
}
