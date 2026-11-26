using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using AvitoMap.Core.Analysis;

namespace AvitoMap.App;

public enum MapMetric { Deal, Drop, Rating, Reviews, Bumps, Pack }

/// <summary>
/// Карта объявлений: точка — объявление, по горизонтали сколько назад оно
/// вышло, по вертикали цена; обе шкалы по умолчанию логарифмические — цены в
/// одной выдаче расходятся на порядок, а «пять минут» и «пять дней» должны
/// читаться одинаково хорошо.
///
/// Механика — из MapView NicheMap: размер точки — отзывы продавца (как там
/// подписчики), цвет — выбранный показатель, который же задаёт порядок списка;
/// колесо приближает вокруг курсора, и вид плавно догоняет цель; вид привязан
/// к данным; деления редеют при отдалении; попадание — ближайшая точка в
/// радиусе, а не пиксель; рамка правой кнопкой; новые точки проявляются;
/// зона выгоды — пятно под точками, а не прямоугольник вокруг порогов.
/// </summary>
public sealed class MapView : Control
{
    private const double PadLeft = 66, PadRight = 22, PadTop = 100, PadBottom = 78;
    private const double MinRadius = 3.5, MaxRadius = 10, HitRadius = 22;
    private const double MaxZoomIn = 14, MaxZoomOut = 1.15, ClickSlack = 4, FocusZoom = 4;
    private const double FadeMs = 650, ZoneBlob = 34, LabelPad = 8;
    private const double MinuteDays = 1.0 / 1440;

    // Зона выгоды: свежее суток, не поднято и хотя бы на 20% дешевле медианы.
    // Ниже 35% медианы — уже не выгода, а почти всегда приманка или аксессуар.
    public const double ZoneDays = 1, ZoneRatio = 0.8, SuspiciousRatio = 0.35;

    private static readonly Typeface Face = new("Segoe UI");

    private readonly List<(MapRow Row, Point At, double Radius)> _placed = [];
    private readonly Dictionary<long, DateTime> _born = [];
    private HashSet<long> _known = [];

    private bool _ready;
    private double _x0, _x1, _y0, _y1;           // показанный вид
    private double _wx0, _wx1, _wy0, _wy1;       // куда вид едет
    private double _dx0, _dx1, _dy0, _dy1;       // данные целиком
    private bool _chasing;

    private Point? _dragFrom;
    private (double X0, double X1, double Y0, double Y1) _dragView;
    private bool _dragMoved;
    private Point? _bandFrom, _bandTo;
    private bool _bandAdd;

    public IReadOnlyList<MapRow> Rows { get; private set; } = [];

    public long NowMs { get; private set; }

    public double? Median { get; private set; }

    public MapMetric Metric { get; set; } = MapMetric.Deal;

    public bool ByCreation { get; set; }

    public bool LogX { get; set; } = true;

    public bool LogY { get; set; } = true;

    public bool ShowZone { get; set; } = true;

    /// <summary>Объявление → номер пака, для цвета «по пакам».</summary>
    public IReadOnlyDictionary<long, int> PackOf { get; set; } = new Dictionary<long, int>();

    /// <summary>
    /// Проявлять ли новые точки. Только пока идёт сбор: открытый поиск —
    /// готовая вещь и должен быть на экране сразу, а пополнение во время сбора
    /// — растущее облако.
    /// </summary>
    public bool Collecting { get; set; }

    public MapRow? Hovered { get; private set; }

    public MapRow? Selected { get; private set; }

    public HashSet<long> Picked { get; private set; } = [];

    /// <summary>Выделение пришло от пака: остальная карта гаснет, чтобы его было видно.</summary>
    public bool Spotlight { get; private set; }

    public event Action<MapRow?>? HoverChanged;

    public event Action<MapRow?>? SelectedChanged;

    public event Action? PickedChanged;

    public event Action<MapRow>? OpenRequested;

    /// <summary>Вид сдвинулся — карточку над картой надо передвинуть.</summary>
    public event Action? ViewChanged;

    public MapView()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    // ---- данные ----------------------------------------------------------

    public void SetRows(IReadOnlyList<MapRow> rows, long nowMs, bool fresh)
    {
        var now = DateTime.UtcNow;
        if (!fresh && Collecting)
            foreach (var row in rows)
                if (!_known.Contains(row.Id)) _born[row.Id] = now;
        _known = rows.Select(r => r.Id).ToHashSet();

        Rows = rows;
        NowMs = nowMs;
        Median = Stat.Median(rows.Where(r => r.Rejected is null && r.Price > 0).Select(r => (double)r.Price!.Value));

        if (Selected is { } s) Selected = rows.FirstOrDefault(r => r.Id == s.Id);
        if (Hovered is { } h) Hovered = rows.FirstOrDefault(r => r.Id == h.Id);

        if (fresh || !_ready)
        {
            _ready = false;
            ResetView(false);
        }
        else
        {
            // Не дёргать вид под читателем — только расширить границы данных.
            if (Fit() is { } e) (_dx0, _dx1, _dy0, _dy1) = e;
            (_x0, _x1) = ClampAxis(_x0, _x1, _dx0, _dx1);
            (_y0, _y1) = ClampAxis(_y0, _y1, _dy0, _dy1);
            Settle();
            InvalidateVisual();
        }
    }

    public double Age(MapRow row) => row.AgeDays(NowMs, ByCreation);

    public static bool Suspicious(MapRow row, double? median) =>
        median is { } m && row.Price is { } p && p < m * SuspiciousRatio;

    public bool InZone(MapRow row) =>
        Median is { } m && row.Rejected is null && !row.Bumped && !Suspicious(row, Median)
        && row.Ad.SortTs > NowMs - ZoneDays * 86_400_000 && row.Price <= m * ZoneRatio;

    /// <summary>Значение показателя — то, что красит точку и упорядочивает список.</summary>
    public double? Value(MapRow r) => Metric switch
    {
        MapMetric.Deal => r.Price > 0 && Median > 0 ? Math.Log2(r.Price!.Value / Median.Value) : null,
        MapMetric.Drop => r.DropPercent > 0 ? r.DropPercent : null,
        MapMetric.Rating => r.Ad.SellerRating,
        MapMetric.Reviews => r.Ad.SellerReviews > 0 ? Math.Log10(r.Ad.SellerReviews!.Value) : null,
        MapMetric.Bumps => r.Bumps > 0 || r.Bumped ? Math.Min(10, r.Bumps + (r.Bumped ? 1 : 0)) : null,
        MapMetric.Pack => PackOf.TryGetValue(r.Id, out var p) ? p : null,
        _ => null,
    };

    private Color ColourFor(MapRow row, Palette palette)
    {
        var value = Value(row);
        if (value is not { } v) return palette.Muted;
        return Metric switch
        {
            MapMetric.Deal => palette.Diverging(Math.Clamp(v, -1, 1)),
            MapMetric.Pack => palette.Hue((int)v),
            MapMetric.Drop => palette.Step(v / 30),
            MapMetric.Rating => palette.Step((v - 3.5) / 1.5),
            MapMetric.Reviews => palette.Step(v / 4),
            _ => palette.Step(v / 10),
        };
    }

    /// <summary>
    /// Размер — отзывы продавца, логарифмом: от «новый частник» до магазина с
    /// десятью тысячами отзывов. Большие круги наверху — магазины, маленькие
    /// внизу — частники, у которых и стоит искать.
    /// </summary>
    private static double RadiusFor(MapRow row)
    {
        if (row.Ad.SellerReviews is not > 0) return MinRadius;
        var t = Math.Log10(row.Ad.SellerReviews.Value) / 4;
        return Math.Clamp(MinRadius + t * (MaxRadius - MinRadius), MinRadius, MaxRadius);
    }

    // ---- шкалы -----------------------------------------------------------

    private double Sx(double days) => LogX ? Math.Log10(Math.Max(MinuteDays, days)) : days;

    private double Sy(double price) => LogY ? Math.Log10(Math.Max(1, price)) : price;

    private Rect Plot => new(PadLeft, PadTop, Math.Max(10, Bounds.Width - PadLeft - PadRight), Math.Max(10, Bounds.Height - PadTop - PadBottom));

    private Point ToScreen(Rect p, double x, double y) => new(
        p.X + (x - _x0) / (_x1 - _x0) * p.Width,
        p.Bottom - (y - _y0) / (_y1 - _y0) * p.Height);

    public Point? ScreenOf(MapRow row)
    {
        foreach (var placed in _placed)
            if (placed.Row.Id == row.Id) return placed.At;
        return null;
    }

    /// <summary>Данные с запасом, чтобы крайние точки не резались осью.</summary>
    private static (double, double) FitWithAir(double min, double max, double minimumSpan)
    {
        var span = Math.Max(max - min, minimumSpan) * 1.08;
        var c = (min + max) / 2;
        return (c - span / 2, c + span / 2);
    }

    private (double, double, double, double)? Fit()
    {
        var priced = Rows.Where(r => r.Price > 0).ToList();
        if (priced.Count == 0) return null;
        var xs = priced.Select(r => Sx(Age(r))).ToList();
        var ys = priced.Select(r => Sy(r.Price!.Value)).ToList();
        var (x0, x1) = FitWithAir(xs.Min(), xs.Max(), LogX ? 0.3 : 1.0 / 24);
        var (y0, y1) = FitWithAir(ys.Min(), ys.Max(), LogY ? 0.2 : Math.Max(100, ys.Max() * 0.1));
        return (x0, x1, y0, y1);
    }

    /// <summary>
    /// Вид привязан к данным: не глубже MaxZoomIn и чуть дальше полного
    /// размаха. Ограничивается весь вид, а не только центр — иначе отдаление
    /// за предел тянуло карту к курсору при каждом щелчке колеса.
    /// </summary>
    private static (double, double) ClampAxis(double min, double max, double dMin, double dMax)
    {
        var dSpan = Math.Max(1e-9, dMax - dMin);
        var span = Math.Clamp(max - min, dSpan / MaxZoomIn, dSpan * MaxZoomOut);
        var margin = dSpan * (MaxZoomOut - 1) / 2;
        var lo = dMin - margin + span / 2;
        var hi = dMax + margin - span / 2;
        var c = lo <= hi ? Math.Clamp((min + max) / 2, lo, hi) : (dMin + dMax) / 2;
        return (c - span / 2, c + span / 2);
    }

    private void Settle() => (_wx0, _wx1, _wy0, _wy1) = (_x0, _x1, _y0, _y1);

    public void ResetView(bool smooth = true)
    {
        if (Fit() is not { } e)
        {
            _ready = false;
            InvalidateVisual();
            return;
        }
        (_dx0, _dx1, _dy0, _dy1) = e;
        if (!_ready || !smooth)
        {
            (_x0, _x1, _y0, _y1) = e;
            _ready = true;
            Settle();
            InvalidateVisual();
            ViewChanged?.Invoke();
            return;
        }
        (_wx0, _wx1, _wy0, _wy1) = e;
        Chase();
    }

    /// <summary>
    /// Колесо правит только цель, а картинка догоняет её долей расстояния за
    /// кадр. Десять щелчков подряд — одно длинное плавное приближение, а не
    /// десять рывков; погоня сама затухает.
    /// </summary>
    private void Chase()
    {
        if (_chasing) return;
        if (TopLevel.GetTopLevel(this) is not { } top)
        {
            (_x0, _x1, _y0, _y1) = (_wx0, _wx1, _wy0, _wy1);
            InvalidateVisual();
            return;
        }
        _chasing = true;

        void Frame(TimeSpan _)
        {
            const double k = 0.28;
            _x0 += (_wx0 - _x0) * k; _x1 += (_wx1 - _x1) * k;
            _y0 += (_wy0 - _y0) * k; _y1 += (_wy1 - _y1) * k;
            var cx = (_wx1 - _wx0) * 1e-3;
            var cy = (_wy1 - _wy0) * 1e-3;
            var done = Math.Abs(_wx0 - _x0) < cx && Math.Abs(_wx1 - _x1) < cx && Math.Abs(_wy0 - _y0) < cy && Math.Abs(_wy1 - _y1) < cy;
            if (done)
            {
                (_x0, _x1, _y0, _y1) = (_wx0, _wx1, _wy0, _wy1);
                _chasing = false;
            }
            InvalidateVisual();
            ViewChanged?.Invoke();
            if (!done) top.RequestAnimationFrame(Frame);
        }

        top.RequestAnimationFrame(Frame);
    }

    // ---- выбор -----------------------------------------------------------

    /// <summary>Навести на точку извне — из строки списка: кольцо и маленькая карточка.</summary>
    public void Hover(MapRow? row)
    {
        if (row?.Id == Hovered?.Id) return;
        Hovered = row;
        HoverChanged?.Invoke(row);
        InvalidateVisual();
    }

    public void Select(MapRow? row)
    {
        Selected = row;
        Spotlight = false;
        Picked = row is null ? [] : [row.Id];
        SelectedChanged?.Invoke(row);
        PickedChanged?.Invoke();
        InvalidateVisual();
    }

    /// <summary>Показать пак: только эти точки, остальное гаснет.</summary>
    public int MarkOnly(IEnumerable<long> ids)
    {
        var wanted = ids.ToHashSet();
        Picked = Rows.Where(r => wanted.Contains(r.Id)).Select(r => r.Id).ToHashSet();
        Spotlight = true;
        Selected = null;
        SelectedChanged?.Invoke(null);
        PickedChanged?.Invoke();
        InvalidateVisual();
        return Picked.Count;
    }

    public void ClearMarked()
    {
        Picked = [];
        Spotlight = false;
        PickedChanged?.Invoke();
        InvalidateVisual();
    }

    /// <summary>Приехать к объявлению: приблизить вокруг него и выбрать.</summary>
    public void FocusOn(MapRow row)
    {
        if (!_ready || row.Price is not { } price) return;
        var w = (_dx1 - _dx0) / FocusZoom;
        var h = (_dy1 - _dy0) / FocusZoom;
        var cx = Sx(Age(row));
        var cy = Sy(price);
        (_wx0, _wx1) = ClampAxis(cx - w / 2, cx + w / 2, _dx0, _dx1);
        (_wy0, _wy1) = ClampAxis(cy - h / 2, cy + h / 2, _dy0, _dy1);
        Select(row);
        Chase();
    }

    // ---- рисование -------------------------------------------------------

    private static FormattedText Text(string text, double size, Color colour, FontWeight weight = FontWeight.Normal) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(Face.FontFamily, FontStyle.Normal, weight), size, new SolidColorBrush(colour));

    public override void Render(DrawingContext context)
    {
        _placed.Clear();
        var palette = Palette.Current;
        context.FillRectangle(new SolidColorBrush(palette.Surface), new Rect(Bounds.Size));
        if (!_ready || Rows.Count == 0) return;

        var plot = Plot;
        DrawGrid(context, plot, palette);
        using (context.PushClip(plot))
        {
            if (ShowZone) DrawZone(context, plot, palette);
            DrawPoints(context, plot, palette);
            DrawSelectedExtras(context, plot, palette);
        }
        DrawBand(context, palette);
    }

    private static readonly (double Minutes, string Label, bool Major)[] AgeTicks =
    [
        (1, "1 мин", false), (2, "2 мин", false), (5, "5 мин", false), (10, "10 мин", false), (15, "15 мин", false), (30, "30 мин", false),
        (60, "1 ч", true), (120, "2 ч", false), (180, "3 ч", false), (360, "6 ч", false), (720, "12 ч", false),
        (1440, "1 д", true), (2880, "2 д", false), (4320, "3 д", false), (10080, "1 нед", true), (20160, "2 нед", false),
        (43200, "1 мес", true), (86400, "2 мес", false), (129600, "3 мес", false), (259200, "6 мес", false),
        (525600, "1 год", true), (1051200, "2 года", false),
    ];

    private IEnumerable<(double Days, string Label, bool Major)> TimeTicks()
    {
        if (LogX)
        {
            foreach (var t in AgeTicks)
            {
                var d = t.Minutes / 1440;
                if (Sx(d) >= _x0 && Sx(d) <= _x1) yield return (d, t.Label, t.Major);
            }
            yield break;
        }
        // Линейная шкала: шаг из того же ряда, чтобы делений было 5–9.
        var span = _x1 - _x0;
        var step = AgeTicks.Select(t => t.Minutes / 1440).FirstOrDefault(d => span / d <= 8, AgeTicks[^1].Minutes / 1440);
        for (var d = Math.Ceiling(Math.Max(0, _x0) / step) * step; d <= _x1; d += step)
            yield return (d, FormatAge(d), true);
    }

    /// <summary>
    /// Деления цены редеют при отдалении: одни десятичные порядки читаются так,
    /// будто 1–10–100 тысяч — равные шаги.
    /// </summary>
    private IEnumerable<(double Value, bool Major)> PriceTicks()
    {
        if (LogY)
        {
            var span = _y1 - _y0;
            double[] m = span switch
            {
                > 4 => [1],
                > 2 => [1, 3],
                > 1 => [1, 2, 5],
                > 0.5 => [1, 2, 3, 5, 7],
                _ => [1, 1.5, 2, 2.5, 3, 4, 5, 6, 7, 8, 9],
            };
            for (var d = Math.Floor(_y0); d <= Math.Ceiling(_y1); d++)
                foreach (var k in m)
                {
                    var value = k * Math.Pow(10, d);
                    var y = Math.Log10(value);
                    if (y >= _y0 && y <= _y1) yield return (value, k == 1);
                }
            yield break;
        }
        var raw = (_y1 - _y0) / 6;
        var p = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var stepY = new[] { 1, 2, 5, 10 }.Select(k => k * p).First(s => s >= raw);
        for (var v = Math.Ceiling(_y0 / stepY) * stepY; v <= _y1; v += stepY) yield return (v, true);
    }

    private void DrawGrid(DrawingContext context, Rect plot, Palette palette)
    {
        var major = new Pen(new SolidColorBrush(palette.Grid), 1);
        var minor = new Pen(new SolidColorBrush(palette.Grid, 0.55), 1);

        var lastRight = double.NegativeInfinity;
        foreach (var (days, label, isMajor) in TimeTicks())
        {
            var x = Math.Round(ToScreen(plot, Sx(days), _y0).X) + 0.5;
            context.DrawLine(isMajor ? major : minor, new Point(x, plot.Top), new Point(x, plot.Bottom));
            var text = Text(label, 11, isMajor ? palette.Ink2 : palette.Muted);
            if (x - text.Width / 2 > lastRight + LabelPad)
            {
                context.DrawText(text, new Point(x - text.Width / 2, plot.Bottom + 6));
                lastRight = x + text.Width / 2;
            }
        }

        var lastTop = double.PositiveInfinity;
        foreach (var (value, isMajor) in PriceTicks())
        {
            var y = Math.Round(ToScreen(plot, _x0, Sy(value)).Y) + 0.5;
            context.DrawLine(isMajor ? major : minor, new Point(plot.Left, y), new Point(plot.Right, y));
            if (y + 6 < lastTop - 2)
            {
                var text = Text(ShortMoney(value), 11, isMajor ? palette.Ink2 : palette.Muted);
                context.DrawText(text, new Point(plot.Left - 8 - text.Width, y - text.Height / 2));
                lastTop = y - 6;
            }
        }

        // Медиана — пунктир поперёк: от неё и читается «дёшево».
        if (Median is { } median)
        {
            var y = ToScreen(plot, _x0, Sy(median)).Y;
            if (y > plot.Top && y < plot.Bottom)
            {
                context.DrawLine(new Pen(new SolidColorBrush(palette.Muted), 1, new DashStyle([4, 4], 0)),
                    new Point(plot.Left, y), new Point(plot.Right, y));
                var text = Text($"медиана {ShortMoney(median)}", 11, palette.Ink2);
                context.DrawText(text, new Point(plot.Left + 6, y - text.Height - 1));
            }
        }

        var axis = new Pen(new SolidColorBrush(palette.Axis), 1);
        context.DrawLine(axis, new Point(plot.Left + 0.5, plot.Top), new Point(plot.Left + 0.5, plot.Bottom + 0.5));
        context.DrawLine(axis, new Point(plot.Left, plot.Bottom + 0.5), new Point(plot.Right, plot.Bottom + 0.5));

        // Подписи осей — как в NicheMap: величина над осью, время справа под ней.
        var yTitle = Text("цена", 13, palette.Ink2);
        context.DrawText(yTitle, new Point(plot.Left - 8, plot.Top - yTitle.Height - 6));
        var xTitle = Text(ByCreation ? "публикация — сколько назад" : "последнее поднятие — сколько назад", 13, palette.Ink2);
        context.DrawText(xTitle, new Point(plot.Right - xTitle.Width, plot.Bottom + 34));
    }

    /// <summary>
    /// Пятно под подходящими точками, а не прямоугольник вокруг порогов. Одним
    /// слоем прозрачности, а не прозрачными дисками по отдельности: альфа
    /// складывается, и середина толпы вышла бы сплошной.
    /// </summary>
    private void DrawZone(DrawingContext context, Rect plot, Palette palette)
    {
        var inside = Rows.Where(InZone).ToList();
        if (inside.Count == 0) return;
        var stain = new SolidColorBrush(palette.Zone);
        using (context.PushOpacity(0.14))
            foreach (var row in inside)
                context.DrawEllipse(stain, null, ToScreen(plot, Sx(Age(row)), Sy(row.Price!.Value)), ZoneBlob, ZoneBlob);
    }

    private double Arrival(long id, DateTime now)
    {
        if (!_born.TryGetValue(id, out var born)) return 1;
        var t = (now - born).TotalMilliseconds / FadeMs;
        if (t >= 1)
        {
            _born.Remove(id);
            return 1;
        }
        return 1 - Math.Pow(1 - t, 3);
    }

    private void DrawPoints(DrawingContext context, Rect plot, Palette palette)
    {
        var now = DateTime.UtcNow;
        var spotlight = Spotlight && Picked.Count > 0;
        var fading = false;
        var surfaceRing = new Pen(new SolidColorBrush(palette.Surface), 1.5);

        // Сначала крупные и дорогие; мелкие дешёвые — сверху: их и ищут.
        foreach (var row in Rows.Where(r => r.Price > 0).OrderByDescending(RadiusFor).ThenByDescending(r => r.Price))
        {
            var at = ToScreen(plot, Sx(Age(row)), Sy(row.Price!.Value));
            if (at.X < plot.Left - 40 || at.X > plot.Right + 40 || at.Y < plot.Top - 40 || at.Y > plot.Bottom + 40) continue;

            var r = RadiusFor(row);
            var a = Arrival(row.Id, now);
            if (a < 1)
            {
                r *= 0.55 + 0.45 * a;
                fading = true;
            }

            var lit = !spotlight || Picked.Contains(row.Id);
            var colour = ColourFor(row, palette);
            var alpha = (row.Rejected is not null ? 0.18 : lit ? 0.88 : 0.09) * a;

            // Поднятое объявление — кольцо: оно выглядит свежим, но им не является.
            if (row.Bumped && !ByCreation)
            {
                context.DrawEllipse(new SolidColorBrush(palette.Surface, 0.9 * a), new Pen(new SolidColorBrush(colour, alpha), 2), at, r, r);
            }
            else
            {
                context.DrawEllipse(new SolidColorBrush(colour, alpha), lit && row.Rejected is null ? surfaceRing : null, at, r, r);
            }

            // Известно лишь «создано не позже»: хвост говорит, что на деле старше.
            if (ByCreation && row.Bumped && !row.HasEstimate && lit)
            {
                var pen = new Pen(new SolidColorBrush(palette.Ink2, 0.5 * a), 1.2);
                context.DrawLine(pen, new Point(at.X + r + 1, at.Y), new Point(at.X + r + 9, at.Y));
                context.DrawLine(pen, new Point(at.X + r + 6, at.Y - 3), new Point(at.X + r + 9, at.Y));
                context.DrawLine(pen, new Point(at.X + r + 6, at.Y + 3), new Point(at.X + r + 9, at.Y));
            }

            if (lit && Suspicious(row, Median))
                context.DrawText(Text("!", 11, palette.Zone, FontWeight.Bold), new Point(at.X + r + 1, at.Y - r - 9));

            _placed.Add((row, at, r));
        }

        void Ring(MapRow row, Color colour, double width)
        {
            foreach (var placed in _placed)
                if (placed.Row.Id == row.Id)
                {
                    context.DrawEllipse(null, new Pen(new SolidColorBrush(colour), width), placed.At, placed.Radius + 4, placed.Radius + 4);
                    return;
                }
        }

        if (Hovered is { } hovered && hovered.Id != Selected?.Id) Ring(hovered, Color.FromArgb(140, palette.Ink2.R, palette.Ink2.G, palette.Ink2.B), 1.5);
        if (!Spotlight)
            foreach (var placed in _placed)
                if (Picked.Contains(placed.Row.Id)) Ring(placed.Row, palette.Pick, 2.5);

        if (fading)
            Avalonia.Threading.Dispatcher.UIThread.Post(InvalidateVisual, Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>
    /// Для выбранного — то, что на всех сразу было бы стогом сена: усы от даты
    /// создания до последнего поднятия и прежние цены.
    /// </summary>
    private void DrawSelectedExtras(DrawingContext context, Rect plot, Palette palette)
    {
        if (Selected is not { Price: { } price } row) return;
        var at = ToScreen(plot, Sx(Age(row)), Sy(price));
        var pen = new Pen(new SolidColorBrush(palette.Ink, 0.5), 1.5);

        if (row.Bumped)
        {
            var created = Math.Max(MinuteDays, (NowMs - row.CreatedEst) / 86_400_000.0);
            var bumped = Math.Max(MinuteDays, (NowMs - row.Ad.SortTs) / 86_400_000.0);
            var xa = ToScreen(plot, Sx(created), 0).X;
            var xb = ToScreen(plot, Sx(bumped), 0).X;
            context.DrawLine(pen, new Point(xa, at.Y), new Point(xb, at.Y));
            context.DrawLine(pen, new Point(xa, at.Y - 4), new Point(xa, at.Y + 4));
            context.DrawLine(pen, new Point(xb, at.Y - 4), new Point(xb, at.Y + 4));
        }

        var history = row.Prices.Where(h => h.Price is { } p && p != price).ToList();
        if (history.Count > 0)
        {
            var top = ToScreen(plot, 0, Sy(history.Max(h => h.Price!.Value))).Y;
            context.DrawLine(new Pen(pen.Brush, 1.5, new DashStyle([3, 3], 0)), new Point(at.X, top), at);
            foreach (var h in history)
                context.DrawEllipse(null, pen, new Point(at.X, ToScreen(plot, 0, Sy(h.Price!.Value)).Y), 3, 3);
        }
    }

    private Rect? Band => _bandFrom is { } a && _bandTo is { } b
        ? new Rect(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y))
        : null;

    private void DrawBand(DrawingContext context, Palette palette)
    {
        if (Band is not { } band) return;
        context.DrawRectangle(new SolidColorBrush(palette.Muted, 0.14), new Pen(new SolidColorBrush(palette.Muted), 1), band);
    }

    // ---- жесты -----------------------------------------------------------

    private MapRow? Nearest(Point p)
    {
        MapRow? best = null;
        var bestDistance = HitRadius;
        // Показан пак — отвечают только его точки. Погашенные остаются
        // фоном: наведение на них уводило бы карточку к чужому объявлению.
        var onlyPicked = Spotlight && Picked.Count > 0;
        foreach (var placed in _placed)
        {
            if (onlyPicked && !Picked.Contains(placed.Row.Id)) continue;
            var d = Point.Distance(p, placed.At);
            if (d <= bestDistance)
            {
                bestDistance = d;
                best = placed.Row;
            }
        }
        return best;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!_ready) return;
        var point = e.GetCurrentPoint(this);
        var at = point.Position;
        Focus();

        if (point.Properties.IsLeftButtonPressed && e.ClickCount == 2)
        {
            if (Nearest(at) is { } row) OpenRequested?.Invoke(row);
            return;
        }

        e.Pointer.Capture(this);
        if (point.Properties.IsRightButtonPressed)
        {
            _bandFrom = _bandTo = at;
            _bandAdd = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        }
        else if (point.Properties.IsLeftButtonPressed)
        {
            _dragFrom = at;
            _dragView = (_x0, _x1, _y0, _y1);
            _dragMoved = false;
        }
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var at = e.GetPosition(this);

        if (_bandFrom is not null)
        {
            _bandTo = at;
            InvalidateVisual();
            return;
        }

        if (_dragFrom is { } from)
        {
            if (!_dragMoved && Point.Distance(at, from) > ClickSlack)
            {
                _dragMoved = true;
                Cursor = new Cursor(StandardCursorType.SizeAll);
            }
            if (_dragMoved)
            {
                var p = Plot;
                var dx = (at.X - from.X) / p.Width * (_dragView.X1 - _dragView.X0);
                var dy = (at.Y - from.Y) / p.Height * (_dragView.Y1 - _dragView.Y0);
                (_x0, _x1) = ClampAxis(_dragView.X0 - dx, _dragView.X1 - dx, _dx0, _dx1);
                (_y0, _y1) = ClampAxis(_dragView.Y0 + dy, _dragView.Y1 + dy, _dy0, _dy1);
                Settle();
                InvalidateVisual();
                ViewChanged?.Invoke();
            }
            return;
        }

        var row = Nearest(at);
        Cursor = row is null ? Cursor.Default : new Cursor(StandardCursorType.Hand);
        if (row?.Id != Hovered?.Id)
        {
            Hovered = row;
            HoverChanged?.Invoke(row);
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var at = e.GetPosition(this);
        e.Pointer.Capture(null);

        if (_bandFrom is not null)
        {
            FinishBand();
            return;
        }
        if (_dragFrom is null) return;

        var moved = _dragMoved;
        _dragFrom = null;
        Cursor = Cursor.Default;
        if (moved) return;

        var row = Nearest(at);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && row is not null)
        {
            if (!Picked.Remove(row.Id)) Picked.Add(row.Id);
            Spotlight = false;
            PickedChanged?.Invoke();
            InvalidateVisual();
            return;
        }
        Select(row is not null && row.Id != Selected?.Id ? row : null);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_dragFrom is not null || _bandFrom is not null || Hovered is null) return;
        Hovered = null;
        HoverChanged?.Invoke(null);
        InvalidateVisual();
    }

    private void FinishBand()
    {
        var band = Band;
        _bandFrom = _bandTo = null;
        if (band is not { } b || (b.Width < 4 && b.Height < 4))
        {
            InvalidateVisual();
            return;
        }
        if (!_bandAdd) Picked = [];
        foreach (var placed in _placed)
            if (b.Contains(placed.At)) Picked.Add(placed.Row.Id);
        Spotlight = false;
        Selected = null;
        SelectedChanged?.Invoke(null);
        PickedChanged?.Invoke();
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        e.Handled = true;
        if (!_ready) return;

        var requested = e.Delta.Y > 0 ? 0.85 : 1 / 0.85;
        // Сколько из запрошенного разрешают пределы. На пределе — ничего не
        // делать вовсе, иначе центр всё равно ползёт к курсору.
        var current = (_wx1 - _wx0) / Math.Max(1e-9, _dx1 - _dx0);
        var target = Math.Clamp(current * requested, 1 / MaxZoomIn, MaxZoomOut);
        var factor = target / current;
        if (Math.Abs(factor - 1) < 1e-9) return;

        // Вокруг курсора, и от цели, а не от показанного: щелчки идут быстрее,
        // чем картинка их догоняет.
        var p = Plot;
        var at = e.GetPosition(this);
        var ax = _wx0 + (at.X - p.X) / p.Width * (_wx1 - _wx0);
        var ay = _wy0 + (p.Bottom - at.Y) / p.Height * (_wy1 - _wy0);
        (_wx0, _wx1) = ClampAxis(ax - (ax - _wx0) * factor, ax + (_wx1 - ax) * factor, _dx0, _dx1);
        (_wy0, _wy1) = ClampAxis(ay - (ay - _wy0) * factor, ay + (_wy1 - ay) * factor, _dy0, _dy1);
        Chase();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is Key.D0 or Key.NumPad0) ResetView();
        if (e.Key == Key.Escape)
        {
            Select(null);
            ClearMarked();
        }
    }

    // ---- форматы ---------------------------------------------------------

    public static string Money(double? value) =>
        value is { } v ? Math.Round(v).ToString("N0", CultureInfo.GetCultureInfo("ru-RU")).Replace(' ', ' ') + " ₽" : "—";

    public static string ShortMoney(double v) => v switch
    {
        >= 1e6 => (v / 1e6).ToString("0.#", CultureInfo.GetCultureInfo("ru-RU")) + " млн",
        >= 1e3 => (v / 1e3).ToString("0.#", CultureInfo.GetCultureInfo("ru-RU")) + " тыс",
        _ => Math.Round(v) + " ₽",
    };

    public static string FormatAge(double days)
    {
        var m = days * 1440;
        if (m < 1) return "<1 мин";
        if (m < 60) return $"{Math.Round(m)} мин";
        if (m < 1440) return $"{Math.Round(m / 60)} ч";
        if (days < 14) return $"{Math.Round(days)} д";
        if (days < 60) return $"{Math.Round(days / 7)} нед";
        if (days < 365) return $"{Math.Round(days / 30)} мес";
        return (days / 365).ToString("0.#", CultureInfo.GetCultureInfo("ru-RU")) + " г";
    }
}
