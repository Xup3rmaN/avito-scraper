using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace AvitoMap.App;

/// <summary>
/// Краски карты — из VizPalette NicheMap, для бумаги и для тёмной темы.
/// Карта рисуется руками, и стилевые кисти до неё не доходят, поэтому цвета
/// здесь, а не в ресурсах.
/// </summary>
public sealed record Palette(
    Color Surface, Color Grid, Color Axis, Color Muted, Color Ink, Color Ink2,
    Color Link, Color Pick, Color Zone, Color Cheap, Color Mid, Color Dear,
    Color[] Ramp, Color[] Hues)
{
    public static Palette Dark { get; } = new(
        Surface: Color.Parse("#1f1f1f"), Grid: Color.Parse("#2f2f2f"), Axis: Color.Parse("#3d3d3d"),
        Muted: Color.Parse("#8a8a8a"), Ink: Color.Parse("#e8e8e8"), Ink2: Color.Parse("#cccccc"),
        Link: Color.Parse("#3a9ae8"), Pick: Color.Parse("#3a96dd"), Zone: Color.Parse("#e8685a"),
        Cheap: Color.Parse("#6fce93"), Mid: Color.Parse("#6b6b70"), Dear: Color.Parse("#dd7351"),
        Ramp: [Color.Parse("#cbe6fb"), Color.Parse("#9ecdf0"), Color.Parse("#6fabdf"), Color.Parse("#4886c8"), Color.Parse("#2c64a8"), Color.Parse("#1a457d")],
        Hues: [Color.Parse("#4aa8f0"), Color.Parse("#e8a33a"), Color.Parse("#6fce93"), Color.Parse("#e8685a"),
               Color.Parse("#b48ef0"), Color.Parse("#4fd1c5"), Color.Parse("#f08fc0"), Color.Parse("#c9c96a")]);

    public static Palette Paper { get; } = new(
        Surface: Color.Parse("#f4ecd8"), Grid: Color.Parse("#e2d8c2"), Axis: Color.Parse("#cdc0a6"),
        Muted: Color.Parse("#8a7d6a"), Ink: Color.Parse("#3b3226"), Ink2: Color.Parse("#5c5142"),
        Link: Color.Parse("#2b7fd0"), Pick: Color.Parse("#0078d4"), Zone: Color.Parse("#c0392b"),
        Cheap: Color.Parse("#1f7a43"), Mid: Color.Parse("#b3a68f"), Dear: Color.Parse("#d76f4a"),
        Ramp: [Color.Parse("#dceaf7"), Color.Parse("#aecde9"), Color.Parse("#79a9d8"), Color.Parse("#4681be"), Color.Parse("#265b96"), Color.Parse("#123a67")],
        Hues: [Color.Parse("#2b7fd0"), Color.Parse("#b8741a"), Color.Parse("#1f7a43"), Color.Parse("#c0392b"),
               Color.Parse("#7a52c7"), Color.Parse("#1d8f86"), Color.Parse("#c2477f"), Color.Parse("#7d7d1f")]);

    public static Palette Current =>
        Application.Current?.ActualThemeVariant == ThemeVariant.Light ? Paper : Dark;

    public static Color Mix(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromRgb(
            (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    }

    /// <summary>Точка на последовательной шкале, 0..1.</summary>
    public Color Step(double t)
    {
        t = Math.Clamp(t, 0, 1) * (Ramp.Length - 1);
        var i = Math.Min((int)t, Ramp.Length - 2);
        return Mix(Ramp[i], Ramp[i + 1], t - i);
    }

    /// <summary>Расходящаяся шкала «дешевле — дороже», −1..1.</summary>
    public Color Diverging(double t) => t < 0 ? Mix(Mid, Cheap, -t) : Mix(Mid, Dear, t);

    public Color Hue(int index) => Hues[((index % Hues.Length) + Hues.Length) % Hues.Length];
}
