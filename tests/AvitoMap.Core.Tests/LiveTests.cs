using AvitoMap.Core.Search;
using AvitoMap.Core.Sources.Avito;

namespace AvitoMap.Core.Tests;

/// <summary>
/// Живой Авито. Запускается только по просьбе — <c>AVITOMAP_LIVE=1</c>: в
/// обычном прогоне тесты не должны зависеть от сети и не должны тратить
/// терпение файрвола.
/// </summary>
public sealed class LiveTests
{
    [Fact]
    public async Task Collects_a_real_search()
    {
        if (Environment.GetEnvironmentVariable("AVITOMAP_LIVE") != "1") return;

        using var client = new AvitoClient(new ClientOptions { DelayMin = 5, DelayMax = 8 });
        var pages = 0;
        var ads = (await client.SearchAsync(
            new SearchSpec { Query = "велосипед stels", Region = "moskva", MaxItems = 60, MaxPrice = 30000 },
            null, _ => true, p => pages = p.Page, CancellationToken.None)).Ads;

        Assert.True(ads.Count >= 50, $"собрано {ads.Count}");
        Assert.Equal(2, pages);
        Assert.All(ads, a => Assert.True(a.Price is null or <= 30000));
    }
}
