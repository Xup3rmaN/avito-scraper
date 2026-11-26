namespace AvitoMap.Core.Analysis;

/// <summary>
/// Когда объявление на самом деле создано.
///
/// Авито показывает только время последнего поднятия, а настоящую дату
/// создания в выдаче не отдаёт. Зато номера объявлений выдаются по
/// возрастанию — объявление с большим номером создано позже. Отсюда два
/// ответа разной силы.
///
/// <b>Граница</b>: объявление создано не позже, чем самое раннее время,
/// виденное у любого объявления с номером не меньше его. Чем больше поисков и
/// проходов в базе, тем она точнее, и она никогда не врёт в сторону «новее,
/// чем есть».
///
/// <b>Оценка</b>: интерполяция номера по опорам — объявлениям, которые сбор
/// застал свежими (увидел меньше чем через час после их времени) и чьё время
/// ни с кем не совпадает. Одна выдача для этого не годится: магазины
/// поднимают сотни объявлений одной секундой, и такая пачка с номерами из
/// разных месяцев выглядит «созданной одновременно». Поэтому на первом проходе
/// оценки нет — только граница, — а по мере работы сбора она появляется сама.
/// </summary>
public sealed class CreationDates
{
    private const long AnchorFreshMs = 3_600_000;
    private const long WindowMs = 6 * 3_600_000;
    private const long MinSpanMs = 30 * 60_000;

    private readonly Dictionary<long, long> _bounds;
    private readonly Dictionary<long, long> _estimates;

    private CreationDates(Dictionary<long, long> bounds, Dictionary<long, long> estimates)
    {
        _bounds = bounds;
        _estimates = estimates;
    }

    public long? Bound(long id) => _bounds.TryGetValue(id, out var b) ? b : null;

    public long? Estimate(long id) => _estimates.TryGetValue(id, out var e) ? e : null;

    public static CreationDates From(IReadOnlyList<(long Id, long FirstSortTs, long FirstSeen)> points)
    {
        var bounds = new Dictionary<long, long>(points.Count);
        long? running = null;
        foreach (var p in points.OrderByDescending(p => p.Id))
        {
            var own = Math.Min(p.FirstSortTs, p.FirstSeen);
            running = running is { } r ? Math.Min(r, own) : own;
            bounds[p.Id] = running.Value;
        }

        var shared = points.GroupBy(p => p.FirstSortTs).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var anchors = points
            .Where(p => p.FirstSeen - p.FirstSortTs is >= 0 and <= AnchorFreshMs)
            .Where(p => !shared.Contains(p.FirstSortTs))
            .Where(p => bounds[p.Id] == p.FirstSortTs)
            .Select(p => (p.Id, T: p.FirstSortTs))
            .OrderBy(a => a.Id)
            .ToList();

        // Только свежая часть: темп выдачи номеров — по последним часам, а не
        // по разрозненным старым точкам.
        if (anchors.Count > 0)
        {
            var newest = anchors.Max(a => a.T);
            anchors = anchors.Where(a => a.T >= newest - WindowMs).ToList();
        }

        if (anchors.Count < 3 || anchors[^1].T - anchors[0].T < MinSpanMs)
            return new CreationDates(bounds, new Dictionary<long, long>(bounds));

        var ids = anchors.Select(a => a.Id).ToList();
        var rate = (double)(anchors[^1].T - anchors[0].T) / Math.Max(1, anchors[^1].Id - anchors[0].Id);
        var estimates = new Dictionary<long, long>(bounds.Count);

        foreach (var (id, bound) in bounds)
        {
            var k = ids.BinarySearch(id);
            double estimate;
            if (k >= 0)
            {
                estimate = anchors[k].T;
            }
            else
            {
                k = ~k;
                if (k > 0 && k < ids.Count)
                {
                    var (i0, t0) = anchors[k - 1];
                    var (i1, t1) = anchors[k];
                    estimate = t0 + (double)(t1 - t0) * (id - i0) / (i1 - i0);
                }
                else if (k == 0)
                {
                    estimate = anchors[0].T - (anchors[0].Id - id) * rate;
                }
                else
                {
                    estimate = bound;
                }
            }
            estimates[id] = (long)Math.Min(bound, estimate);
        }

        return new CreationDates(bounds, estimates);
    }
}
