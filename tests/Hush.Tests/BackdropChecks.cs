using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hush;

// The window background without bands (owner, November 20, 2026: "the background of the app is jagged and not smooth"). Before the fix one 840 px row of the
// dark window held 34 flat bands, the widest 42 px. These checks lock the fix: the dithered picture matches the brushes it replaces on average, holds no long flat
// run, and the real window shows it at its device-pixel size in both themes.
internal static class BackdropChecks
{
    internal static void RunUi(CleanupEngine engine, string fixture, Action<bool, string> check)
    {
        // 1. The painter alone: top-centre bell-falloff glow (Evening #0E1828 -> #18294A) with interleaved gradient noise dithering;
        //    brightest at top-centre, exact base outside the ellipse, and no flat stripe >= 20 px inside the glow slope.
        Color baseColor = (Color)ColorConverter.ConvertFromString("#0E1828"), glowColor = (Color)ColorConverter.ConvertFromString("#18294A");
        var painted = GradientDither.Paint(840, 600, baseColor, glowColor);
        var pixels = new byte[840 * 600 * 4]; painted.CopyPixels(pixels, 840 * 4, 0);
        // Outside the 60 % height ellipse (y = 540..592): matches baseColor exactly on average.
        double worstBase = 0;
        for (int blockY = 540; blockY < 592; blockY += 8)
            for (int blockX = 40; blockX < 800; blockX += 8)
            {
                double sum = 0;
                for (int y = blockY; y < blockY + 8; y++) for (int x = blockX; x < blockX + 8; x++) sum += pixels[(y * 840 + x) * 4];
                worstBase = Math.Max(worstBase, Math.Abs(sum / 64 - baseColor.B));
            }
        check(worstBase < 0.6, $"The Evening backdrop matches the flat base outside the glow (worst 8 x 8 block {worstBase:0.00} levels off)");
        int topMidB = pixels[(2 * 840 + 420) * 4], bottomB = pixels[(560 * 840 + 420) * 4];
        check(topMidB > bottomB + 25, $"The glow is brightest at top-centre ({topMidB} vs base {bottomB})");
        int glowRun = LongestRun(pixels, 840, 120, 120, 720);
        check(glowRun < 20, $"The top-centre glow shows no flat band (longest run of one color across glow row: {glowRun} px)");

        // Also check floating-fading divider geometry (Divided.Span, 2026-11-25): 16 px vertical / 24 px horizontal, +5 % longer, floor 8 px.
        var (vStart, vLen) = Divided.Span(135, 16);
        var (hStart, hLen) = Divided.Span(900, 24);
        check(Math.Abs(vLen - 108.15) < 0.1 && Math.Abs(vStart - 13.425) < 0.1 && hStart >= 8.0 && Math.Abs(hLen - 884.0) < 0.1,
            $"Floating dividers inset cleanly and stay >= 8 DIP from card edges (135->len {vLen:0.0} inset {vStart:0.0}, 900->inset {hStart:0.0})");

        // 2. The real window: the layer appears, at the device-pixel size, in Dark (Evening) and again after a switch to Light (Morning).
        string preferences = Path.Combine(fixture, "backdrop-preferences.json");
        new Preferences { TermsAccepted = Terms.Version, RunAsAdmin = false }.Save(preferences);
        var window = new MainWindow(engine, preferencesPath: preferences) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var layer = (Border)window.FindName("BackdropLayer");
            var root = (FrameworkElement)window.Content;
            foreach (bool light in new[] { false, true })
            {
                if (window.IsLightTheme != light) window.ToggleTheme();
                UiLayoutChecks.Wait(500);
                var image = (Image)window.FindName("BackdropImage");
                UiLayoutChecks.PumpUntil(() => layer.Visibility == Visibility.Visible && layer.Opacity >= 1 && image.Source is BitmapSource);
                var bitmap = (BitmapSource)image.Source;
                var dpi = VisualTreeHelper.GetDpi(window);
                check(Math.Abs(bitmap.PixelWidth - layer.ActualWidth * dpi.DpiScaleX) <= 1 && Math.Abs(bitmap.PixelHeight - layer.ActualHeight * dpi.DpiScaleY) <= 1
                    && RenderOptions.GetBitmapScalingMode(image) == BitmapScalingMode.NearestNeighbor && Math.Abs(image.ActualWidth - layer.ActualWidth) < 1,
                    $"The dithered background is shown 1:1 at the window's device-pixel size ({(light ? "Morning" : "Evening")}: {bitmap.PixelWidth} x {bitmap.PixelHeight})");
                var size = new Size(920, 820);
                UiLayoutChecks.Layout(root, size);
                var shot = UiLayoutChecks.Render(root, size);
                var rendered = new byte[920 * 820 * 4]; shot.CopyPixels(rendered, 920 * 4, 0);
                int run = LongestRun(rendered, 920, 140, 80, 320);   // open glow area beside the Home heading
                check(run < 20, $"The window's top glow shows no band ({(light ? "Morning" : "Evening")}: longest flat run {run} px)");
                if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string directory)
                    UiLayoutChecks.Save(root, size, Path.Combine(directory, $"backdrop-{(light ? "light" : "dark")}.png"));
            }
        }
        finally { window.Close(); }
    }

    // The longest stretch of one exact color along a row (x from "left" to "right").
    private static int LongestRun(byte[] pixels, int stride, int y, int left, int right)
    {
        int longest = 0, run = 0; int previous = -1;
        for (int x = left; x < right; x++)
        {
            int offset = (y * stride + x) * 4, color = pixels[offset] | pixels[offset + 1] << 8 | pixels[offset + 2] << 16;
            run = color == previous ? run + 1 : 1; previous = color; longest = Math.Max(longest, run);
        }
        return longest;
    }
}
