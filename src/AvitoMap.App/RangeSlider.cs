using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace AvitoMap.App;

/// <summary>
/// Ползунок с двумя бегунками: «с какого по какой».
///
/// Своё, а не два обычных Slider-а: два отдельных ползунка позволяют
/// поставить «с» правее «по», и тогда условие ничего не пропускает, а
/// человек не понимает почему. Здесь бегунки живут на одной дорожке и
/// пройти друг через друга не могут.
///
/// Значения — доли дорожки, 0..1. Что они значат — часы по логарифму, рубли
/// — решает тот, кто ползунок поставил: шкалы у периода и цены разные, а
/// бегать по ним должно одинаково.
/// </summary>
public sealed class RangeSlider : Control
{
    public static readonly StyledProperty<double> LowerProperty =
        AvaloniaProperty.Register<RangeSlider, double>(nameof(Lower), 0);

    public static readonly StyledProperty<double> UpperProperty =
        AvaloniaProperty.Register<RangeSlider, double>(nameof(Upper), 1);

    static RangeSlider()
    {
        AffectsRender<RangeSlider>(LowerProperty, UpperProperty);
        FocusableProperty.OverrideDefaultValue<RangeSlider>(true);
    }

    public double Lower
    {
        get => GetValue(LowerProperty);
        set => SetValue(LowerProperty, Math.Clamp(value, 0, 1));
    }

    public double Upper
    {
        get => GetValue(UpperProperty);
        set => SetValue(UpperProperty, Math.Clamp(value, 0, 1));
    }

    /// <summary>Шаг, к которому липнут бегунки; 0 — без шага.</summary>
    public double Step { get; set; } = 0.01;

    public event EventHandler? RangeChanged;

    private const double Thumb = 8;
    private int _dragging = -1;

    public RangeSlider()
    {
        Height = 26;
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    private double Left => Thumb + 1;

    private double Width_ => Math.Max(1, Bounds.Width - 2 * (Thumb + 1));

    private double X(double t) => Left + t * Width_;

    private double T(double x)
    {
        var t = Math.Clamp((x - Left) / Width_, 0, 1);
        return Step > 0 ? Math.Round(t / Step) * Step : t;
    }

    public override void Render(DrawingContext context)
    {
        var accent = Application.Current?.TryGetResource("SystemAccentColor", ActualThemeVariant, out var a) == true && a is Color c
            ? c : Color.Parse("#4aa8f0");
        var palette = Palette.Current;
        var y = Bounds.Height / 2;

        context.DrawLine(new Pen(new SolidColorBrush(palette.Axis), 4, lineCap: PenLineCap.Round),
            new Point(Left, y), new Point(Left + Width_, y));
        context.DrawLine(new Pen(new SolidColorBrush(accent), 4, lineCap: PenLineCap.Round),
            new Point(X(Lower), y), new Point(X(Upper), y));

        foreach (var (t, index) in new[] { (Lower, 0), (Upper, 1) })
        {
            var r = _dragging == index ? Thumb + 1 : Thumb;
            context.DrawEllipse(new SolidColorBrush(palette.Surface), new Pen(new SolidColorBrush(accent), 2.5),
                new Point(X(t), y), r, r);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var x = e.GetPosition(this).X;
        // Ближний бегунок; на одном месте — тот, что может сдвинуться в сторону нажатия.
        var dl = Math.Abs(x - X(Lower));
        var du = Math.Abs(x - X(Upper));
        _dragging = dl < du || (Math.Abs(dl - du) < 0.5 && x < X(Lower)) ? 0 : 1;
        e.Pointer.Capture(this);
        Move(x);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragging >= 0) Move(e.GetPosition(this).X);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragging = -1;
        e.Pointer.Capture(null);
        InvalidateVisual();
    }

    private void Move(double x)
    {
        var t = T(x);
        if (_dragging == 0) Lower = Math.Min(t, Upper);
        else Upper = Math.Max(t, Lower);
        RangeChanged?.Invoke(this, EventArgs.Empty);
    }
}
