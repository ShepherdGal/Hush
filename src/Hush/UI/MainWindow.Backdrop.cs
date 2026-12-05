using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Hush;

// The Evening / Morning window background without bands (UI spec, 2026-11-25, GlowBackdrop):
// a flat night-blue (#0E1828) or pale-blue (#EEF3FA) base with ONE soft radial glow centred on the top edge
// (radii 70 % width × 60 % height) using a bell-shaped falloff f = (e^(-2.6 d^2) - e^(-2.6)) / (1 - e^(-2.6))
// and interleaved gradient noise dithering (at most one shade per pixel — zero visible grain, zero flat stripes).
// Painted on a worker thread into an opaque Bgr32 bitmap at exact device-pixel size and shown 1:1.
internal static class GradientDither
{
    private const double RadiusX = 0.70, RadiusY = 0.60;

    internal static BitmapSource Paint(int width, int height, Color baseColor, Color glowColor, double dpiX = 96, double dpiY = 96)
    {
        var pixels = new byte[width * height * 4];   // Bgr32: opaque, so the renderer copies it instead of blending every pixel
        double cx = width / 2.0;
        double rx = width * RadiusX;
        double ry = height * RadiusY;
        double floor = Math.Exp(-2.6);
        static double Fraction(double v) => v - Math.Floor(v);
        static byte Channel(byte from, byte to, double f, double noise) =>
            (byte)Math.Clamp((int)Math.Round(from + (to - from) * f + noise), 0, 255);

        for (int y = 0; y < height; y++)
        {
            double dy = y / ry;
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                double dx = (x - cx) / rx;
                double d2 = dx * dx + dy * dy;
                double f = d2 >= 1 ? 0 : (Math.Exp(-2.6 * d2) - floor) / (1 - floor);
                // Interleaved gradient noise in [-0.5, 0.5): shifts a pixel by at most one shade.
                double n = Fraction(52.9829189 * Fraction(0.06711056 * x + 0.00583715 * y)) - 0.5;
                int index = row + x * 4;
                pixels[index] = Channel(baseColor.B, glowColor.B, f, n);
                pixels[index + 1] = Channel(baseColor.G, glowColor.G, f, n);
                pixels[index + 2] = Channel(baseColor.R, glowColor.R, f, n);
                pixels[index + 3] = 0;
            }
        }
        var bitmap = BitmapSource.Create(width, height, dpiX, dpiY, PixelFormats.Bgr32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }
}

public partial class MainWindow
{
    private bool backdropQueued;
    private int backdropRequest;
    // Test seam: off makes every window keep the plain brushes (nothing else changes).
    internal static bool BackdropDitherEnabled = true;

    internal void RequestBackdrop()
    {
        if (!BackdropDitherEnabled || backdropQueued) return;
        backdropQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => { backdropQueued = false; _ = PaintBackdropAsync(); }));
    }

    private async Task PaintBackdropAsync()
    {
        var layer = BackdropLayer;
        if (layer.ActualWidth < 1 || layer.ActualHeight < 1) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        double scale = WindowSurface.LayoutTransform is ScaleTransform zoom ? zoom.ScaleX : 1;
        int width = (int)Math.Round(layer.ActualWidth * scale * dpi.DpiScaleX), height = (int)Math.Round(layer.ActualHeight * scale * dpi.DpiScaleY);
        if (width < 1 || height < 1 || width > 8000 || height > 8000) return;
        var swatch = AccentPalette.Find(prefs.Accent);
        Color baseColor = (Color)ColorConverter.ConvertFromString(light ? "#EEF3FA" : "#0E1828");
        Color glowColor = (Color)ColorConverter.ConvertFromString(swatch.GlowFor(light));
        int request = ++backdropRequest;
        double dpiX = 96 * scale * dpi.DpiScaleX, dpiY = 96 * scale * dpi.DpiScaleY;
        var bitmap = await Task.Run(() => GradientDither.Paint(width, height, baseColor, glowColor, dpiX, dpiY));
        if (request != backdropRequest) return;
        BackdropImage.Source = bitmap;
        backdropCovers = baseColor;
        // WindowGlowBrush uses the same 5-stop bell curve as GradientDither, so the settled brush and dithered bitmap match pixel-for-pixel;
        // showing the opaque Bgr32 bitmap directly avoids 150 ms of full-window software alpha blending and premultiplied rounding bumps.
        layer.BeginAnimation(OpacityProperty, null);
        layer.Opacity = 1;
        layer.Visibility = Visibility.Visible;
        Underlay(covered: true);
    }

    private Color backdropCovers;
    private void Underlay(bool covered)
    {
        if (covered)
        {
            WindowGlowLayer.Visibility = Visibility.Hidden;
            var plain = new SolidColorBrush(backdropCovers);
            plain.Freeze();
            WindowSurface.Background = plain;
        }
        else
        {
            WindowGlowLayer.Visibility = Visibility.Visible;
            WindowSurface.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "WindowGradientBrush");
        }
    }

    private async void RefreshBackdropForTheme(bool animate)
    {
        if (!BackdropDitherEnabled) return;
        ++backdropRequest;
        Underlay(covered: false);
        if (animate && BackdropLayer.Visibility == Visibility.Visible)
        {
            BackdropLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(ThemePalette.Milliseconds)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            await Task.Delay(TimeSpan.FromMilliseconds(ThemePalette.Milliseconds + 40));
        }
        RequestBackdrop();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        RequestBackdrop();
    }
}
