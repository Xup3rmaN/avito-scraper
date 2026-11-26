using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AvitoMap.Core.Analysis;

namespace AvitoMap.App;

/// <summary>
/// Общее у графиков разбора: краски темы, перерисовка при её смене и текст
/// одной строкой. Как NicheChart в NicheMap.
/// </summary>
public abstract class MarketChart : Control
{
    public static readonly StyledProperty<MarketReport?> ReportProperty =
        AvaloniaProperty.Register<MarketChart, MarketReport?>(nameof(Report));

    static MarketChart() => AffectsRender<MarketChart>(ReportProperty);

    public MarketReport? Report
    {
        get => GetValue(ReportProperty);
        set => SetValue(ReportProperty, value);
    }

    protected static Palette P => Palette.Current;

    /// <summary>Цвет вердикта по шкале 0..1 — плохо, так себе, хорошо. Те же тона, что в NicheMap.</summary>
    protected static Color Verdict(double score)
    {
        var light = Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light;
        return score switch
        {
            < 0.34 => Color.Parse(light ? "#a8342a" : "#e2645c"),
            < 0.67 => Color.Parse(light ? "#96690c" : "#e0b04a"),
            _ => Color.Parse(light ? "#1f7a43" : "#6fce93"),
        };
    }

    protected static FormattedText T(string text, double size, Color colour, FontWeight weight = FontWeight.Normal) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyle.Normal, weight), size, new SolidColorBrush(colour));

    protected static void Text(DrawingContext c, string text, Point at, Color colour, double size = 11,
        FontWeight weight = FontWeight.Normal, double align = 0)
    {
        var t = T(text, size, colour, weight);
        c.DrawText(t, new Point(at.X - t.Width * align, at.Y));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += Repaint;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ActualThemeVariantChanged -= Repaint;
    }

    private void Repaint(object? sender, EventArgs e) => InvalidateVisual();
}

/// <summary>
/// Рынок фигурой: четыре спицы, каждая 0..1, все в одну сторону. Перенос
/// NicheRadarChart: три кольца вместо сетки, заливка спокойным тоном, вердикт —
/// цветом вершины, число — на спице, потому что форму с экрана не измерить.
/// Спица без ответа стоит в нуле, а не пропадает: четырёхугольник,
/// ставший треугольником, читался бы как другой рынок.
/// </summary>
public sealed class RadarChart : MarketChart
{
    private const double LabelRoom = 120, NameRoom = 46;

    public RadarChart() => Height = 300;

    public override void Render(DrawingContext c)
    {
        if (Report?.Axes is not { Count: > 2 } axes) return;
        var p = P;
        var centre = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var radius = Math.Max(30, Math.Min((Bounds.Width - 2 * LabelRoom) / 2, Bounds.Height / 2 - NameRoom));
        var grid = new Pen(new SolidColorBrush(p.Grid), 1);

        for (var ring = 1; ring <= 3; ring++) c.DrawGeometry(null, grid, Polygon(centre, radius * ring / 3.0, axes.Count, _ => 1));
        for (var i = 0; i < axes.Count; i++) c.DrawLine(grid, centre, At(centre, radius, i, axes.Count));

        var ink = p.Link;
        c.DrawGeometry(new SolidColorBrush(ink, 0.22), new Pen(new SolidColorBrush(ink), 2),
            Polygon(centre, radius, axes.Count, i => Math.Clamp(axes[i].Score ?? 0, 0, 1)));

        for (var i = 0; i < axes.Count; i++)
        {
            var axis = axes[i];
            if (axis.Score is { } score)
                c.DrawEllipse(new SolidColorBrush(Verdict(score)), new Pen(new SolidColorBrush(p.Surface), 1.5),
                    At(centre, radius * Math.Clamp(score, 0, 1), i, axes.Count), 4.5, 4.5);

            var at = At(centre, radius + 14, i, axes.Count);
            var align = Math.Abs(at.X - centre.X) < 4 ? 0.5 : at.X < centre.X ? 1 : 0;
            var y = at.Y < centre.Y - 4 ? at.Y - 34 : at.Y > centre.Y + 4 ? at.Y : at.Y - 17;
            Text(c, axis.Label, new Point(at.X, y), p.Ink, 12, FontWeight.SemiBold, align);
            Text(c, axis.Score is { } s ? s.ToString("0.00", CultureInfo.GetCultureInfo("ru-RU")) : "нет данных",
                new Point(at.X, y + 17), axis.Score is { } v ? Verdict(v) : p.Muted, 12, FontWeight.SemiBold, align);
        }
    }

    // Первая спица смотрит вверх, дальше по часовой.
    private static Point At(Point centre, double r, int i, int n)
    {
        var angle = -Math.PI / 2 + 2 * Math.PI * i / n;
        return new Point(centre.X + r * Math.Cos(angle), centre.Y + r * Math.Sin(angle));
    }

    private static StreamGeometry Polygon(Point centre, double r, int n, Func<int, double> scale)
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        for (var i = 0; i < n; i++)
        {
            var pt = At(centre, r * scale(i), i, n);
            if (i == 0) ctx.BeginFigure(pt, true);
            else ctx.LineTo(pt);
        }
        ctx.EndFigure(true);
        return g;
    }
}

/// <summary>
/// Где цена объявления среди цен рынка: каждая цена — точка, ящик — середина
/// рынка, черта — медиана, объявление — крупная точка с подписью. Шкала
/// логарифмическая: на одном рынке цены легко расходятся на порядок.
/// </summary>
public sealed class PriceStrip : MarketChart
{
    public PriceStrip() => Height = 110;

    public override void Render(DrawingContext c)
    {
        if (Report is not { Prices.Count: > 1 } r || r.Ad.Price is not { } price) return;
        var p = P;
        var prices = r.Prices;
        double lo = Math.Log10(prices[0]), hi = Math.Log10(prices[^1]);
        if (hi - lo < 0.05) { lo -= 0.05; hi += 0.05; }
        var left = 8.0;
        var width = Bounds.Width - 16;
        double X(double v) => left + (Math.Log10(Math.Max(1, v)) - lo) / (hi - lo) * width;
        var mid = 46.0;

        var q1 = Stat.Quantile(prices, 0.25)!.Value;
        var q3 = Stat.Quantile(prices, 0.75)!.Value;
        var med = Stat.Median(prices)!.Value;
        c.DrawRectangle(new SolidColorBrush(p.Grid), null, new Rect(X(q1), mid - 14, Math.Max(2, X(q3) - X(q1)), 28), 4, 4);
        c.DrawLine(new Pen(new SolidColorBrush(p.Ink2), 2), new Point(X(med), mid - 16), new Point(X(med), mid + 16));

        // Точки разносятся по высоте детерминированно, чтобы одинаковые цены не
        // сливались в одну и картинка не дрожала между открытиями.
        var i = 0;
        foreach (var v in prices)
        {
            var jitter = ((i++ * 7919) % 23 - 11) * 1.0;
            c.DrawEllipse(new SolidColorBrush(p.Muted, 0.75), null, new Point(X(v), mid + jitter), 2.6, 2.6);
        }

        var at = new Point(X(price), mid);
        var mark = price <= med ? p.Cheap : p.Dear;
        c.DrawEllipse(new SolidColorBrush(mark), new Pen(new SolidColorBrush(p.Surface), 2), at, 7, 7);

        Text(c, MapView.ShortMoney(prices[0]), new Point(left, mid + 24), p.Muted, 11);
        Text(c, MapView.ShortMoney(prices[^1]), new Point(left + width, mid + 24), p.Muted, 11, align: 1);
        Text(c, "медиана " + MapView.ShortMoney(med), new Point(X(med), mid + 24), p.Ink2, 11, align: 0.5);
        var label = r.Percentile is { } pc ? $"{MapView.Money(price)} · дешевле {pc:P0} рынка" : MapView.Money(price);
        Text(c, label, new Point(Math.Clamp(at.X, left + 60, left + width - 60), 4), mark, 12, FontWeight.SemiBold, 0.5);
    }
}

/// <summary>
/// Верх выдачи — пятьдесят мест, которые покупатель видит первыми, — одной
/// полосой: кому они достались. Новичок — это зелёный отрезок.
/// </summary>
public sealed class FeedMix : MarketChart
{
    public FeedMix() => Height = 78;

    public override void Render(DrawingContext c)
    {
        if (Report is not { } r || r.Feed.Total == 0) return;
        var p = P;
        var parts = new (int N, Color Colour, string Label)[]
        {
            (r.Feed.Newcomers, p.Cheap, "новички"),
            (r.Feed.Regulars, p.Link, "с отзывами"),
            (r.Feed.Promoted, p.Dear, "продвинутые"),
        };
        var x = 0.0;
        var width = Bounds.Width;
        foreach (var (n, colour, _) in parts)
        {
            if (n == 0) continue;
            var w = width * n / r.Feed.Total;
            c.DrawRectangle(new SolidColorBrush(colour, 0.85), new Pen(new SolidColorBrush(p.Surface), 1), new Rect(x, 6, w, 22));
            if (w > 26) Text(c, n.ToString(), new Point(x + w / 2, 9), Colors.White, 12, FontWeight.SemiBold, 0.5);
            x += w;
        }
        var lx = 0.0;
        foreach (var (n, colour, label) in parts)
        {
            c.DrawEllipse(new SolidColorBrush(colour), null, new Point(lx + 5, 46), 4, 4);
            var t = T($"{label} {n}", 11, p.Ink2);
            c.DrawText(t, new Point(lx + 13, 39));
            lx += t.Width + 28;
        }
        Text(c, $"из них вернулись наверх после продления или подъёма: {r.Feed.Raised} из {r.Feed.Total}",
            new Point(0, 58), p.Muted, 10.5);
    }
}

/// <summary>
/// Поток по дням: вверх — новые объявления, вниз — ушедшие. Ушедшие видны
/// только после двух проходов, запомнивших глубину, — до тех пор нижняя
/// половина пуста и подписана, а не нарисована нулями.
/// </summary>
public sealed class FlowBars : MarketChart
{
    public FlowBars() => Height = 150;

    public override void Render(DrawingContext c)
    {
        if (Report is not { Flow.Count: > 0 } r) return;
        var p = P;
        var max = Math.Max(1, r.Flow.Max(d => Math.Max(d.Fresh + d.Raised, d.Gone)));
        var axis = 66.0;
        var step = Bounds.Width / r.Flow.Count;
        var barWidth = Math.Max(3, step * 0.62);

        c.DrawLine(new Pen(new SolidColorBrush(p.Axis), 1), new Point(0, axis), new Point(Bounds.Width, axis));
        for (var i = 0; i < r.Flow.Count; i++)
        {
            var day = r.Flow[i];
            var x = i * step + (step - barWidth) / 2;
            var up = 54.0 * day.Fresh / max;
            var raised = 54.0 * day.Raised / max;
            var down = 54.0 * day.Gone / max;
            // Вернувшиеся наверх — под новыми, бледнее: это тоже предложение,
            // но не новое.
            if (raised > 0) c.DrawRectangle(new SolidColorBrush(p.Muted, 0.55), null, new Rect(x, axis - raised, barWidth, raised), 2, 2);
            if (up > 0) c.DrawRectangle(new SolidColorBrush(p.Link, 0.9), null, new Rect(x, axis - raised - up, barWidth, up), 2, 2);
            if (down > 0) c.DrawRectangle(new SolidColorBrush(p.Cheap, 0.85), null, new Rect(x, axis + 1, barWidth, down), 2, 2);
            if (i % 3 == r.Flow.Count % 3 - 1 || i == r.Flow.Count - 1)
                Text(c, i == r.Flow.Count - 1 ? "сегодня" : day.Date.ToString("d MMM", CultureInfo.GetCultureInfo("ru-RU")),
                    new Point(x + barWidth / 2, axis + 60), p.Muted, 10, align: 0.5);
        }

        var head = T("▲ новые", 11, p.Link, FontWeight.SemiBold);
        c.DrawText(head, new Point(0, 0));
        Text(c, "· вернулись наверх", new Point(head.Width + 6, 0), p.Muted, 11, FontWeight.SemiBold);
        Text(c, r.KnowsGone ? "▼ ушли — проданы или сняты" : "▼ ушедшие появятся после следующих проверок",
            new Point(0, axis + 40), r.KnowsGone ? p.Cheap : p.Muted, 11, FontWeight.SemiBold);
    }
}

/// <summary>
/// Кто держит рынок: продавцы столбиками по числу объявлений, продавец этого
/// объявления выделен. Так «спрос поделён» видно, а не вычитывается.
/// </summary>
public sealed class SellerBars : MarketChart
{
    public SellerBars() => Height = 200;

    public override void Render(DrawingContext c)
    {
        if (Report is not { Sellers.Count: > 0 } r) return;
        var p = P;
        var max = r.Sellers.Max(s => s.Ads);
        var rowHeight = Math.Min(22, (Bounds.Height - 22) / r.Sellers.Count);
        var nameWidth = 130.0;
        var barRoom = Bounds.Width - nameWidth - 34;

        for (var i = 0; i < r.Sellers.Count; i++)
        {
            var s = r.Sellers[i];
            var y = i * rowHeight;
            var name = s.Name.Length > 18 ? s.Name[..18] + "…" : s.Name;
            Text(c, name, new Point(nameWidth - 6, y + 2), s.IsThis ? p.Ink : p.Ink2, 11.5, s.IsThis ? FontWeight.SemiBold : FontWeight.Normal, 1);
            var w = Math.Max(2, barRoom * s.Ads / max);
            var colour = s.IsThis ? Verdict(1) : s.Company ? p.Dear : p.Link;
            c.DrawRectangle(new SolidColorBrush(colour, s.IsThis ? 1 : 0.7), null, new Rect(nameWidth, y + 3, w, rowHeight - 7), 3, 3);
            Text(c, s.Ads.ToString(), new Point(nameWidth + w + 5, y + 2), p.Muted, 11);
        }
        var rest = r.SellerCount - r.Sellers.Count;
        Text(c, (rest > 0 ? $"и ещё {rest} продавцов · " : "") + "оранжевые — компании, синие — частники",
            new Point(0, r.Sellers.Count * rowHeight + 4), p.Muted, 11);
    }
}

/// <summary>
/// Сколько отзывов у продавцов рынка: столбики по полосам, полоса продавца
/// этого объявления подсвечена. Видно, с кем придётся стоять рядом.
/// </summary>
public sealed class ReviewBins : MarketChart
{
    public ReviewBins() => Height = 150;

    public override void Render(DrawingContext c)
    {
        if (Report is not { Reviews.Count: > 0 } r) return;
        var p = P;
        var max = Math.Max(1, r.Reviews.Max(b => b.Sellers));
        var step = Bounds.Width / r.Reviews.Count;
        var floor = Bounds.Height - 34;

        for (var i = 0; i < r.Reviews.Count; i++)
        {
            var band = r.Reviews[i];
            var h = (floor - 18) * band.Sellers / max;
            var x = i * step + step * 0.18;
            var w = step * 0.64;
            // Мелкие продавцы — тёплым к зелёному, крупные — к оранжевому.
            var colour = Palette.Mix(p.Cheap, p.Dear, (double)i / (r.Reviews.Count - 1));
            c.DrawRectangle(new SolidColorBrush(colour, band.HasThis ? 1 : 0.55),
                band.HasThis ? new Pen(new SolidColorBrush(p.Ink), 1.5) : null, new Rect(x, floor - h, w, h), 3, 3);
            Text(c, band.Sellers.ToString(), new Point(x + w / 2, floor - h - 16), p.Ink2, 11, align: 0.5);
            Text(c, band.Label, new Point(x + w / 2, floor + 4), band.HasThis ? p.Ink : p.Muted, 11,
                band.HasThis ? FontWeight.SemiBold : FontWeight.Normal, 0.5);
        }
        Text(c, "отзывов у продавца · обведён продавец этого объявления", new Point(0, floor + 20), p.Muted, 10.5);
    }
}

/// <summary>
/// Просмотры в день у уточнённых объявлений рынка — столбиками, это объявление
/// выделено. Прямая мерка спроса: сколько людей открывают такие объявления.
/// </summary>
public sealed class ViewsBars : MarketChart
{
    public ViewsBars() => Height = 190;

    public override void Render(DrawingContext c)
    {
        if (Report is not { Views.Count: > 0 } r) return;
        var p = P;
        var views = r.Views.Take(15).ToList();
        var max = Math.Max(1, views.Max(v => v.PerDay));
        var step = Bounds.Width / views.Count;
        var floor = Bounds.Height - 22;
        var median = Stat.Median(r.Views.Select(v => v.PerDay))!.Value;

        for (var i = 0; i < views.Count; i++)
        {
            var (_, perDay, isThis) = views[i];
            var h = (floor - 18) * perDay / max;
            var x = i * step + step * 0.16;
            var w = step * 0.68;
            c.DrawRectangle(new SolidColorBrush(isThis ? Verdict(1) : p.Link, isThis ? 1 : 0.7), null, new Rect(x, floor - h, w, h), 3, 3);
            Text(c, perDay < 10 ? perDay.ToString("0.#") : perDay.ToString("0"), new Point(x + w / 2, floor - h - 15), isThis ? p.Ink : p.Ink2, 10.5,
                isThis ? FontWeight.SemiBold : FontWeight.Normal, 0.5);
        }
        var my = floor - (floor - 18) * median / max;
        c.DrawLine(new Pen(new SolidColorBrush(p.Muted), 1, new DashStyle([4, 4], 0)), new Point(0, my), new Point(Bounds.Width, my));
        Text(c, $"просмотров в день · медиана {median:0.#} · зелёный — это объявление", new Point(0, floor + 5), p.Muted, 10.5);
    }
}

/// <summary>
/// Сделки по дням за месяц: столбик — отзывы на товары ниши в этот день,
/// бледная подложка — прибавка отзывов у продавцов рынка, замеченная сбором.
/// Отзыв оставляют только после сделки, поэтому это почти прямой счётчик продаж.
/// </summary>
public sealed class DealsBars : MarketChart
{
    public DealsBars() => Height = 150;

    public override void Render(DrawingContext c)
    {
        if (Report?.Deals is not { Daily.Count: > 0 } d) return;
        var p = P;
        var max = Math.Max(1, d.Daily.Max(x => Math.Max(x.Growth, x.Reviewed)));
        var floor = Bounds.Height - 36;
        var step = Bounds.Width / d.Daily.Count;
        var w = Math.Max(2, step * 0.7);

        for (var i = 0; i < d.Daily.Count; i++)
        {
            var day = d.Daily[i];
            var x = i * step + (step - w) / 2;
            var g = (floor - 14) * day.Growth / max;
            var r = (floor - 14) * day.Reviewed / max;
            if (g > 0) c.DrawRectangle(new SolidColorBrush(p.Muted, 0.45), null, new Rect(x - 1, floor - g, w + 2, g), 2, 2);
            if (r > 0) c.DrawRectangle(new SolidColorBrush(p.Cheap, 0.9), null, new Rect(x, floor - r, w, r), 2, 2);
            if (i % 7 == (d.Daily.Count - 1) % 7)
                Text(c, i == d.Daily.Count - 1 ? "сегодня" : day.Date.ToString("d MMM", CultureInfo.GetCultureInfo("ru-RU")),
                    new Point(x + w / 2, floor + 4), p.Muted, 10, align: 0.5);
        }
        c.DrawLine(new Pen(new SolidColorBrush(p.Axis), 1), new Point(0, floor), new Point(Bounds.Width, floor));
        var head = T("■ отзывы на товары ниши", 11, p.Cheap, FontWeight.SemiBold);
        c.DrawText(head, new Point(0, floor + 20));
        Text(c, d.KnowsGrowth ? "■ прибавка отзывов у продавцов" : "прибавка отзывов появится после следующих сборов",
            new Point(head.Width + 14, floor + 20), p.Muted, 11, FontWeight.SemiBold);
    }
}

/// <summary>Что покупают: товары ниши из отзывов, столбиками по числу сделок.</summary>
public sealed class TopItemsBars : MarketChart
{
    public TopItemsBars() => Height = 190;

    public override void Render(DrawingContext c)
    {
        if (Report?.Deals is not { TopItems.Count: > 0 } d) return;
        var p = P;
        var max = d.TopItems.Max(x => x.Count);
        var rowHeight = Math.Min(22, Bounds.Height / d.TopItems.Count);
        var nameWidth = Math.Min(260, Bounds.Width * 0.6);
        var barRoom = Bounds.Width - nameWidth - 30;
        for (var i = 0; i < d.TopItems.Count; i++)
        {
            var (item, count) = d.TopItems[i];
            var y = i * rowHeight;
            var name = item.Length > 40 ? item[..40] + "…" : item;
            Text(c, name, new Point(nameWidth - 6, y + 2), p.Ink2, 11.5, align: 1);
            var bw = Math.Max(2, barRoom * count / max);
            c.DrawRectangle(new SolidColorBrush(p.Cheap, 0.8), null, new Rect(nameWidth, y + 3, bw, rowHeight - 7), 3, 3);
            Text(c, count.ToString(), new Point(nameWidth + bw + 5, y + 2), p.Muted, 11);
        }
    }
}

/// <summary>
/// Оценки покупателей ниши одной полосой: от единиц слева до пятёрок справа.
/// Доля недовольных подписана — это и есть «что не заходит».
/// </summary>
public sealed class ScoreBar : MarketChart
{
    public ScoreBar() => Height = 62;

    public override void Render(DrawingContext c)
    {
        if (Report?.Deals is not { } d || d.Scores.Sum() == 0) return;
        var p = P;
        var total = d.Scores.Sum();
        var x = 0.0;
        for (var s = 0; s < 5; s++)
        {
            if (d.Scores[s] == 0) continue;
            var w = Bounds.Width * d.Scores[s] / total;
            var colour = Palette.Mix(p.Zone, p.Cheap, s / 4.0);
            c.DrawRectangle(new SolidColorBrush(colour, 0.85), new Pen(new SolidColorBrush(p.Surface), 1), new Rect(x, 4, w, 22));
            if (w > 34) Text(c, $"{s + 1}★ {d.Scores[s]}", new Point(x + w / 2, 7), Colors.White, 11.5, FontWeight.SemiBold, 0.5);
            x += w;
        }
        var bad = d.Scores[0] + d.Scores[1] + d.Scores[2];
        Text(c, $"недовольных (1–3★): {bad} из {total} — {(double)bad / total:P0}", new Point(0, 36), bad * 5 > total ? p.Zone : p.Muted, 11.5, FontWeight.SemiBold);
    }
}
