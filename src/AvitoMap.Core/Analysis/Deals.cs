using AvitoMap.Core.Model;
using AvitoMap.Core.Search;

namespace AvitoMap.Core.Analysis;

/// <summary>
/// Сделки на рынке — по отзывам.
///
/// Отзыв на Авито оставляют только после сделки, поэтому отзывы — самый
/// прямой счётчик продаж, какой можно получить снаружи. Два источника:
/// <list type="bullet">
/// <item><b>Прибавка отзывов</b> у продавцов рынка между проходами сбора —
/// бесплатно, без лишних запросов, но не говорит, что именно продано.</item>
/// <item><b>Отзывы со страниц продавцов</b> — дата, оценка и что купили. По
/// ним видно, какие товары ниши покупают, как часто и чем недовольны.</item>
/// </list>
/// </summary>
public sealed class Deals
{
    public sealed record Day(DateTime Date, int Growth, int Reviewed);

    public sealed record Quote(long Date, int Score, string Item, string Text);

    public const int Days = 30;

    public required IReadOnlyList<Day> Daily { get; init; }

    /// <summary>Есть ли у продавцов рынка хотя бы два замера числа отзывов.</summary>
    public bool KnowsGrowth { get; init; }

    public int Profiles { get; init; }

    public int AllReviews { get; init; }

    /// <summary>Отзывы по товарам этой ниши — по совпадению названия с рынком или запросом.</summary>
    public int NicheReviews { get; init; }

    public required IReadOnlyList<(string Item, int Count)> TopItems { get; init; }

    /// <summary>Сколько оценок 1…5 в нише; индекс — оценка минус один.</summary>
    public required int[] Scores { get; init; }

    /// <summary>Свежие недовольные отзывы ниши — «что не заходит».</summary>
    public required IReadOnlyList<Quote> Complaints { get; init; }

    /// <summary>Отзывы на товары ниши — для разбора нейросетью.</summary>
    public required IReadOnlyList<SellerReview> Niche { get; init; }

    /// <summary>Все отзывы продавцов рынка — запасной материал, если нишевых мало.</summary>
    public required IReadOnlyList<SellerReview> All { get; init; }

    /// <summary>Сделок в месяц у типичного продавца с профилем — по отзывам в нише.</summary>
    public double? PerSellerMonth { get; init; }

    public bool Any => KnowsGrowth || Profiles > 0;

    /// <summary>
    /// Относится ли купленное к нише. Отзыв называет объявление, по которому
    /// прошла сделка; у магазина электроники это может быть и наушники при
    /// поиске айфонов. Своё — если название совпадает с объявлением рынка или
    /// содержит большую часть слов запроса.
    /// </summary>
    public static bool InNiche(string item, IReadOnlySet<string> marketTitles, IReadOnlyList<string> queryWords)
    {
        if (item.Length == 0) return false;
        if (marketTitles.Contains(Repeats.Title(item))) return true;
        if (queryWords.Count == 0) return false;
        var words = Rules.Words(item);
        var matched = queryWords.Count(q => Rules.Has(words, q));
        return matched >= Math.Ceiling(queryWords.Count * 0.6);
    }

    public static Deals Build(IReadOnlyList<MapRow> market, string query,
        IReadOnlyDictionary<string, List<(long At, int Reviews)>> stats,
        IReadOnlyDictionary<string, SellerProfile> profiles, long nowMs)
    {
        var keys = market.Select(r => SellerLimit.Key(r.Ad)).OfType<string>().ToHashSet();
        var titles = market.Select(r => Repeats.Title(r.Ad.Title)).ToHashSet();
        var words = Rules.Words(query).Where(w => w.Length >= 3 || w.All(char.IsDigit)).ToList();
        var today = DateTimeOffset.FromUnixTimeMilliseconds(nowMs).ToLocalTime().Date;
        DateTime DayOf(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().Date;

        // Прибавка отзывов — на день, когда её заметили.
        var growth = new Dictionary<DateTime, int>();
        var knowsGrowth = false;
        foreach (var key in keys)
        {
            if (!stats.TryGetValue(key, out var points) || points.Count < 2) continue;
            knowsGrowth = true;
            for (var i = 1; i < points.Count; i++)
                if (points[i].Reviews > points[i - 1].Reviews)
                    growth[DayOf(points[i].At)] = growth.GetValueOrDefault(DayOf(points[i].At)) + points[i].Reviews - points[i - 1].Reviews;
        }

        var mine = profiles.Where(p => keys.Contains(p.Key)).ToList();
        var all = mine.SelectMany(p => p.Value.Reviews).ToList();
        var niche = all.Where(r => InNiche(r.Item, titles, words)).ToList();

        var reviewed = niche.GroupBy(r => DayOf(r.Date)).ToDictionary(g => g.Key, g => g.Count());
        var daily = Enumerable.Range(0, Days).Select(d => today.AddDays(-(Days - 1 - d)))
            .Select(date => new Day(date, growth.GetValueOrDefault(date), reviewed.GetValueOrDefault(date)))
            .ToList();

        var scores = new int[5];
        foreach (var r in niche)
            if (r.Score is >= 1 and <= 5) scores[r.Score.Value - 1]++;

        // Сделок в месяц на продавца: отзывы ниши за его видимое окно. Окно —
        // от самого старого из прочитанных отзывов до сегодня, но не меньше
        // недели: десять отзывов за два дня — это не триста в месяц.
        var perSeller = new List<double>();
        foreach (var (_, profile) in mine)
        {
            var his = profile.Reviews.Where(r => InNiche(r.Item, titles, words)).ToList();
            if (profile.Reviews.Count == 0) continue;
            var oldest = profile.Reviews.Min(r => r.Date);
            var days = Math.Max(7, (nowMs - oldest) / 86_400_000.0);
            perSeller.Add(his.Count / days * 30);
        }

        return new Deals
        {
            Daily = daily,
            Niche = niche,
            All = all,
            KnowsGrowth = knowsGrowth,
            Profiles = mine.Count,
            AllReviews = all.Count,
            NicheReviews = niche.Count,
            TopItems = niche.GroupBy(r => Repeats.Title(r.Item))
                .Select(g => (Item: g.First().Item, Count: g.Count()))
                .OrderByDescending(x => x.Count).Take(8).ToList(),
            Scores = scores,
            Complaints = niche.Where(r => r.Score is <= 3 && r.Text.Length > 0)
                .OrderByDescending(r => r.Date).Take(4)
                .Select(r => new Quote(r.Date, r.Score!.Value, r.Item, r.Text)).ToList(),
            PerSellerMonth = perSeller.Count >= 3 ? Stat.Median(perSeller) : null,
        };
    }
}
