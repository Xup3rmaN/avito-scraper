namespace AvitoMap.Core.Analysis;

/// <summary>
/// Разбор рынка, на котором стоит объявление, — для того, кто думает здесь
/// продавать. То же, что лист ниши в NicheMap, только вместо роликов
/// объявления, вместо каналов продавцы, а вместо просмотров — уходимость.
///
/// Рынок — это пак объявления, если выдачу разложила нейросеть, иначе весь
/// поиск. Пак честнее: цены и продавцы внутри него про один и тот же товар.
///
/// Каждая спица — число, которое лист и так показывает картинкой, переведённое
/// в 0..1 по записанному рядом правилу. Все смотрят в одну сторону: больше —
/// лучше для того, кто приходит без отзывов и без бюджета на продвижение.
/// Это не прогноз и не совет: четыре вещи, которые можно измерить, каждая на
/// своей оси, потому что честного курса обмена между ними нет.
/// </summary>
public sealed class MarketReport
{
    public sealed record Axis(string Label, double? Score, string Reading, string Rule);

    public sealed record Seller(string Name, int Ads, bool Company, int? Reviews, bool IsThis);

    /// <summary>День потока: сколько вышло новых, сколько вернули наверх и сколько ушло.</summary>
    public sealed record Day(DateTime Date, int Fresh, int Raised, int Gone);

    /// <summary>Сколько продавцов в полосе отзывов, и стоит ли в ней продавец объявления.</summary>
    public sealed record Band(string Label, int Sellers, bool HasThis);

    /// <summary>
    /// Верх выдачи — то, что покупатель видит первым, — по тому, кто там стоит.
    ///
    /// Поднятость сюда не входит. Объявление на Авито живёт тридцать дней и
    /// продлевается, а продлённое возвращается наверх — так выглядит почти
    /// весь вторичный рынок: на живой выдаче Куго 304 из 310 объявлений были
    /// старыми, вернувшимися наверх. Частник, продливший объявление, —
    /// не платный подъём, и вычитать его из новичков значило бы всегда
    /// получать ноль. Платное отличает только «Продвинуто».
    /// </summary>
    public sealed record Top(int Newcomers, int Regulars, int Promoted, int Raised)
    {
        public int Total => Newcomers + Regulars + Promoted;
    }

    // Пороги — те же числа, что названы в правилах спиц.
    public const int SmallSeller = 10;
    public const int TopOfFeed = 50;
    public const int FlowDays = 14;
    private const int MinSample = 8;

    public required MapRow Ad { get; init; }
    public required IReadOnlyList<MapRow> Market { get; init; }
    public required string MarketName { get; init; }
    public required IReadOnlyList<Axis> Axes { get; init; }
    public double? Overall { get; init; }
    public double Trust { get; init; }
    public required IReadOnlyList<double> Prices { get; init; }
    public double? Percentile { get; init; }
    public required IReadOnlyList<Seller> Sellers { get; init; }
    public int SellerCount { get; init; }
    public double Top3Share { get; init; }
    public required IReadOnlyList<Day> Flow { get; init; }
    public bool KnowsGone { get; init; }
    public required IReadOnlyList<Band> Reviews { get; init; }
    public required Top Feed { get; init; }

    /// <summary>Просмотры в день у уточнённых объявлений рынка; IsThis — это объявление.</summary>
    public required IReadOnlyList<(long Id, double PerDay, bool IsThis)> Views { get; init; }

    /// <summary>Сколько объявлений рынка уточнено со страницы.</summary>
    public int Detailed { get; init; }

    /// <summary>Сколько из уточнённых оказались сняты с публикации — проданы или сняты.</summary>
    public int Closed { get; init; }

    /// <summary>По скольким уточнённым спрос считается по просмотрам, а не по уходимости.</summary>
    public const int MinViewed = 5;

    private static readonly Dictionary<string, double> Weights = new()
    {
        // Как в NicheMap: сначала — покупают ли вообще, потом — пустят ли.
        ["Актуальный спрос"] = 2.5,
        ["Новичок пробивается"] = 3,
        ["Спрос поделён"] = 1.5,
        ["Мелкий конкурент"] = 1.5,
    };

    /// <summary>Кто продавец — тем же правилом, что у лимита на продавца; без имени и ссылки — сам по себе.</summary>
    public static string SellerKey(MapRow r) => Search.SellerLimit.Key(r.Ad) ?? "ad:" + r.Id;

    /// <summary>Сделки по отзывам — если их собирали; см. <see cref="Analysis.Deals"/>.</summary>
    public Deals? Deals { get; init; }

    public static MarketReport Build(MapRow ad, IReadOnlyList<MapRow> market, string marketName,
        IReadOnlyDictionary<long, long> gone, bool knowsGone, long nowMs, Deals? deals = null)
    {
        var rows = market.Where(r => r.Rejected is null && r.Price > 0).ToList();
        if (rows.All(r => r.Id != ad.Id) && ad.Price > 0) rows.Add(ad);

        // Снятое с публикации, замеченное уточнением, — тоже ушедшее, и замечено
        // оно точнее, чем по глубине прохода: страница сказала это прямо.
        var closedSeen = rows.Where(r => r.Detail is { Closed: true }).ToList();
        if (closedSeen.Count > 0)
        {
            var merged = new Dictionary<long, long>(gone);
            foreach (var r in closedSeen) merged.TryAdd(r.Id, r.Detail!.FetchedAt);
            gone = merged;
            knowsGone = true;
        }

        // ---- цена ----------------------------------------------------------
        var prices = rows.Select(r => (double)r.Price!.Value).OrderBy(p => p).ToList();
        double? percentile = ad.Price is { } price && prices.Count > 1
            ? prices.Count(p => p > price) / (double)(prices.Count - 1)
            : null;

        // ---- продавцы ------------------------------------------------------
        var groups = rows.GroupBy(SellerKey).Select(g => new
        {
            Key = g.Key,
            Rows = g.ToList(),
            Reviews = g.Max(r => r.Ad.SellerReviews),
            Company = g.Any(r => r.Ad.IsCompany),
            Name = g.First().Ad.SellerName,
        }).OrderByDescending(g => g.Rows.Count).ToList();

        var adKey = SellerKey(ad);
        var sellers = groups.Take(8).Select(g => new Seller(
            g.Name.Length > 0 ? g.Name : (g.Company ? "компания" : "частник"),
            g.Rows.Count, g.Company, g.Reviews, g.Key == adKey)).ToList();
        var top3 = rows.Count == 0 ? 0 : groups.Take(3).Sum(g => g.Rows.Count) / (double)rows.Count;

        // ---- поток: новые и ушедшие по дням --------------------------------
        var today = DateTimeOffset.FromUnixTimeMilliseconds(nowMs).ToLocalTime().Date;
        var flow = new List<Day>();
        for (var d = FlowDays - 1; d >= 0; d--)
        {
            var date = today.AddDays(-d);
            bool On(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().Date == date;
            flow.Add(new Day(date,
                rows.Count(r => !r.Bumped && On(r.Ad.SortTs)),
                rows.Count(r => r.Bumped && On(r.Ad.SortTs)),
                rows.Count(r => gone.TryGetValue(r.Id, out var at) && On(at))));
        }

        // ---- отзывы продавцов ----------------------------------------------
        (string Label, int From, int To)[] bands =
            [("нет", 0, 0), ("1–9", 1, 9), ("10–49", 10, 49), ("50–199", 50, 199), ("200–999", 200, 999), ("1000+", 1000, int.MaxValue)];
        var adReviews = groups.FirstOrDefault(g => g.Key == adKey)?.Reviews ?? 0;
        var reviewBands = bands.Select(b => new Band(b.Label,
            groups.Count(g => (g.Reviews ?? 0) >= b.From && (g.Reviews ?? 0) <= b.To),
            adReviews >= b.From && adReviews <= b.To)).ToList();

        // ---- верх выдачи ---------------------------------------------------
        var head = rows.OrderByDescending(r => r.Ad.SortTs).Take(TopOfFeed).ToList();
        var feed = new Top(
            Newcomers: head.Count(r => !r.Ad.Promoted && (r.Ad.SellerReviews ?? 0) < SmallSeller),
            Regulars: head.Count(r => !r.Ad.Promoted && (r.Ad.SellerReviews ?? 0) >= SmallSeller),
            Promoted: head.Count(r => r.Ad.Promoted),
            Raised: head.Count(r => r.Bumped));

        // ---- спицы ---------------------------------------------------------
        var enough = rows.Count >= MinSample;
        var axes = new List<Axis>();

        // Актуальный спрос — уходимость: какая доля объявлений, что были на
        // рынке неделю назад, с него ушла. Просмотров выдача Авито не отдаёт,
        // а ушедшее объявление — это почти всегда купленное.
        var weekAgo = nowMs - 7 * 86_400_000L;
        var exposed = rows.Count(r => r.FirstSeen < nowMs - 86_400_000L);
        var goneWeek = rows.Count(r => gone.TryGetValue(r.Id, out var at) && at > weekAgo);
        double? demand = knowsGone && exposed >= MinSample ? Math.Clamp(goneWeek / (double)exposed / 0.4, 0, 1) : null;

        // Просмотры — прямая мерка, уходимость — косвенная. Когда уточнено
        // хотя бы пять объявлений, спрос считается по просмотрам в день, как в
        // NicheMap по роликам: медиана, логарифм, 1 в день — 0, 100 — 1.
        var views = rows.Where(r => r.Detail is { Closed: false, Views: not null })
            .Select(r => (r.Id, PerDay: r.Detail!.ViewsPerDay(Math.Min(r.CreatedEst, r.Ad.SortTs), nowMs)!.Value, IsThis: r.Id == ad.Id))
            .OrderByDescending(v => v.PerDay)
            .ToList();
        if (views.Count >= MinViewed)
        {
            var median = Stat.Median(views.Select(v => v.PerDay))!.Value;
            axes.Add(new Axis("Актуальный спрос", Math.Clamp(Math.Log10(Math.Max(1, median)) / 2, 0, 1),
                $"медиана {median:0.#} просмотров в день по {views.Count} объявлениям",
                "просмотров в день у уточнённых объявлений рынка; 1 — 0, 100 и больше — 1"));
        }
        else if (deals?.PerSellerMonth is { } perMonth)
        {
            // Отзывы — следующая по силе мерка: каждый отзыв — состоявшаяся
            // сделка. 20 сделок в месяц у типичного продавца — полный балл.
            axes.Add(new Axis("Актуальный спрос", Math.Clamp(Math.Log10(1 + perMonth) / Math.Log10(21), 0, 1),
                $"типичный продавец закрывает ≈{perMonth:0.#} сделок в месяц по отзывам ({deals.Profiles} профилей)",
                "сделок в месяц у типичного продавца по отзывам на товары ниши; 20 и больше — 1"));
        }
        else
        {
            axes.Add(new Axis("Актуальный спрос", demand,
                demand is null
                    ? (knowsGone ? "мало объявлений, видимых дольше суток" : "станет видно после следующих проверок или «Уточнить с Авито»")
                    : $"за неделю ушло {goneWeek} из {exposed}",
                "доля объявлений, ушедших с рынка за неделю; 40% и больше — 1"));
        }

        // Новичок пробивается — сколько верха выдачи занимают продавцы почти
        // без отзывов и без продвижения. Верх — то, что видят первым; если он
        // весь куплен или занят магазинами, новому объявлению там не стоять.
        double? breakthrough = head.Count >= MinSample ? Math.Clamp(feed.Newcomers / (double)head.Count / 0.4, 0, 1) : null;
        axes.Add(new Axis("Новичок пробивается", breakthrough,
            head.Count > 0 ? $"{feed.Newcomers} из {head.Count} верхних — продавцы до {SmallSeller} отзывов без продвижения" : "—",
            $"доля первых {TopOfFeed} мест выдачи у продавцов до {SmallSeller} отзывов без «Продвинуто»; 40% — 1"));

        // Спрос поделён — сколько предложения держат три крупнейших продавца.
        // Рынок, где девять десятых — один магазин, диктует цену им.
        double? shared = enough ? Math.Clamp((0.8 - top3) / (0.8 - 0.15), 0, 1) : null;
        axes.Add(new Axis("Спрос поделён", shared,
            $"три крупнейших держат {top3:P0} объявлений",
            "доля объявлений у трёх крупнейших продавцов; 15% и меньше — 1, 80% и больше — 0"));

        // Мелкий конкурент — типичный продавец, взвешенный по объявлениям:
        // тот, с кем стоишь рядом в выдаче. Логарифм отзывов, как подписчики в
        // NicheMap: 3 отзыва — 1, тысяча — 0.
        double? rival = null;
        if (enough)
        {
            var mean = rows.Average(r => Math.Log10(1 + (r.Ad.SellerReviews ?? 0)));
            rival = Math.Clamp(1 - (mean - Math.Log10(4)) / (Math.Log10(1001) - Math.Log10(4)), 0, 1);
            axes.Add(new Axis("Мелкий конкурент", rival,
                $"у типичного соседа ≈{Math.Pow(10, mean) - 1:0} отзывов",
                "сколько отзывов у продавца за типичным объявлением; до 3 — 1, 1000 и больше — 0"));
        }
        else
        {
            axes.Add(new Axis("Мелкий конкурент", null, "мало объявлений", ""));
        }

        // Общая оценка — как в NicheMap: веса — порядок важности, а не
        // измерение; меньше трёх отвеченных спиц — оценки нет.
        var answered = axes.Where(a => a.Score is not null).ToList();
        double? overall = answered.Count >= 3
            ? answered.Sum(a => a.Score!.Value * Weights[a.Label]) / answered.Sum(a => Weights[a.Label])
            : null;

        // Доверие — про нас, а не про рынок: сколько объявлений и продавцов,
        // и знаем ли уходимость.
        var trust = (Math.Min(1, rows.Count / 60.0) + Math.Min(1, groups.Count / 20.0) + (knowsGone ? 1 : 0.3)) / 3;

        return new MarketReport
        {
            Ad = ad, Market = rows, MarketName = marketName, Axes = axes, Overall = overall, Trust = trust,
            Prices = prices, Percentile = percentile, Sellers = sellers, SellerCount = groups.Count,
            Top3Share = top3, Flow = flow, KnowsGone = knowsGone, Reviews = reviewBands, Feed = feed,
            Views = views, Detailed = rows.Count(r => r.Detail is not null), Closed = closedSeen.Count, Deals = deals,
        };
    }
}
