using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Hush;

// Floating, fading 1-DIP hairline dividers inside cards (UI spec, 2026-11-25):
// a divider never touches the card's edge and thins out to nothing at both ends. Vertical lines start 16 DIP from
// top and bottom, horizontal lines 24 DIP from left and right; then the line is made 5 % longer, each end staying
// at least 8 DIP from the edge. Exactly 1 DIP thick, using the theme's Line color in the middle (never boosted) and
// fading to a zero-alpha copy of the same color at both ends so it never turns grey.
public sealed class Divided : Decorator
{
    public static readonly DependencyProperty LinesProperty = DependencyProperty.Register(
        nameof(Lines), typeof(Thickness), typeof(Divided),
        new FrameworkPropertyMetadata(default(Thickness), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LineBrushProperty = DependencyProperty.Register(
        nameof(LineBrush), typeof(Brush), typeof(Divided),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public Thickness Lines { get => (Thickness)GetValue(LinesProperty); set => SetValue(LinesProperty, value); }
    public Brush? LineBrush { get => (Brush?)GetValue(LineBrushProperty); set => SetValue(LineBrushProperty, value); }

    private const double VerticalInset = 16, HorizontalInset = 24, Longer = 1.05, MinInset = 8;

    public Divided()
    {
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        SetResourceReference(LineBrushProperty, "LineBrush");
    }

    // Start and length of a floating divider along "total": base inset, 5 % longer, never closer than 8 DIP to either edge.
    internal static (double Start, double Length) Span(double total, double inset)
    {
        double length = Math.Min(Math.Max(0, total - 2 * inset) * Longer, Math.Max(0, total - 2 * MinInset));
        return ((total - length) / 2, length);
    }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        var lines = Lines;
        if (lines == default) return;
        Color color = LineBrush is SolidColorBrush solid ? solid.Color
            : Application.Current?.Resources["LineBrush"] is SolidColorBrush fallback ? fallback.Color
            : Color.FromArgb(0x38, 0xA0, 0xBE, 0xE6);
        if (color.A == 0) return;

        double w = ActualWidth, h = ActualHeight;
        if (lines.Left > 0) DrawVertical(context, 0, h, color);
        if (lines.Right > 0) DrawVertical(context, w - 1, h, color);
        if (lines.Top > 0) DrawHorizontal(context, 0, w, color);
        if (lines.Bottom > 0) DrawHorizontal(context, h - 1, w, color);
    }

    private static void DrawVertical(DrawingContext context, double x, double height, Color color)
    {
        var (start, length) = Span(height, VerticalInset);
        if (length > 0) context.DrawRectangle(Fade(color, vertical: true), null, new Rect(x, start, 1, length));
    }

    private static void DrawHorizontal(DrawingContext context, double y, double width, Color color)
    {
        var (start, length) = Span(width, HorizontalInset);
        if (length > 0) context.DrawRectangle(Fade(color, vertical: false), null, new Rect(start, y, length, 1));
    }

    // Full Line color from 35 % to 65 % of a vertical divider (30 % to 70 % of a horizontal one), fading to a zero-alpha copy of the same color.
    private static LinearGradientBrush Fade(Color color, bool vertical)
    {
        var clear = Color.FromArgb(0, color.R, color.G, color.B);
        var (from, to) = vertical ? (0.35, 0.65) : (0.30, 0.70);
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = vertical ? new Point(0, 1) : new Point(1, 0),
            GradientStops = [new GradientStop(clear, 0), new GradientStop(color, from), new GradientStop(color, to), new GradientStop(clear, 1)]
        };
        brush.Freeze();
        return brush;
    }
}
