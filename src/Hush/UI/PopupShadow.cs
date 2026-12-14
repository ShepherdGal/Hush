using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace Hush;

// The popup's soft shadow, drawn ONCE per opening instead of once per frame (Phase 7, December 14, 2026). Every popup sits on a PopupShadowPlate that carries a
// large blur (40 DIP). While the popup and its scrim fade in and out, WPF redraws the whole popup every frame, and without a graphics card that blur alone took
// 100 to 150 ms per frame (measured: open About popup worst 150 ms with it, 50 ms without it, weak mode). The look is the same blur: the plate, its fill and its
// shadow are drawn into a picture at the screen's real pixel size when the popup opens (see Corners) (and again if it changes size while open), the picture stands where
// the plate's shadow was, and the plate itself is hidden. Nothing else is cached: the card, its text and its buttons are drawn as before. The picture is let go
// when the popup closes, so a closed popup keeps no memory.
internal static class PopupShadow
{
    private sealed class State
    {
        internal required Effect Shadow;
        internal Image? Picture;
        internal (double W, double H, double Scale, Color Fill) Drawn;
    }

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached("State", typeof(State), typeof(PopupShadow));

    // Called by Motion.OpenPopup just before the fade starts (the overlay was just made visible).
    internal static void Prepare(FrameworkElement overlay)
    {
        if (FindPlate(overlay) is not { } plate) return;
        if (plate.GetValue(StateProperty) is not State state)
        {
            if (plate.Effect is not DropShadowEffect shadow) return;
            var copy = shadow.Clone(); copy.Freeze();
            state = new State { Shadow = copy };
            plate.SetValue(StateProperty, state);
            plate.SizeChanged += (_, _) => { if (plate.IsVisible || state.Picture != null) Draw(plate, state); };
            overlay.IsVisibleChanged += (_, e) => { if (e.NewValue is false) Release(plate, state); };
        }
        overlay.UpdateLayout();   // the layout this frame needs anyway, done now so the picture has its size
        Draw(plate, state);
    }

    private static Border? FindPlate(FrameworkElement overlay)
    {
        if (overlay is not Decorator { Child: Panel holder }) return null;
        return holder.Children.OfType<Border>().FirstOrDefault(border => !border.IsHitTestVisible && (border.Effect is DropShadowEffect || border.GetValue(StateProperty) != null));
    }

    private static void Draw(Border plate, State state)
    {
        double width = plate.ActualWidth, height = plate.ActualHeight;
        if (width <= 0 || height <= 0 || plate.Parent is not Panel holder || PresentationSource.FromVisual(plate) is not { CompositionTarget: { } target, RootVisual: { } root }) return;
        // The size of one DIP in screen pixels here: the display's scale times Hush's own interface size.
        var toRoot = plate.TransformToAncestor(root) is Transform transform ? transform.Value : Matrix.Identity;
        double scale = Math.Sqrt(toRoot.M11 * toRoot.M11 + toRoot.M12 * toRoot.M12) * target.TransformToDevice.M11;
        var fill = plate.Background is SolidColorBrush solid ? solid.Color : Colors.Transparent;
        if (state.Picture != null && state.Drawn == (width, height, scale, fill)) return;
        var picture = Picture(state.Shadow, plate.CornerRadius, plate.Background, width, height, scale, out double pad);
        if (picture == null) return;   // smaller than the corners' reach (no popup is): it keeps its live shadow
        var size = new Size(width + 2 * pad, height + 2 * pad);
        if (state.Picture == null)
        {
            state.Picture = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
            RenderOptions.SetBitmapScalingMode(state.Picture, BitmapScalingMode.HighQuality);
            holder.Children.Insert(holder.Children.IndexOf(plate), state.Picture);
        }
        state.Picture.Source = picture;
        state.Picture.Width = size.Width; state.Picture.Height = size.Height;
        state.Picture.Margin = new Thickness(-pad);
        state.Drawn = (width, height, scale, fill);
        plate.Effect = null;
        plate.Opacity = 0;   // the picture holds the plate's fill too; the plate keeps its place in the layout
    }

    internal static BitmapSource? Picture(Effect effect, CornerRadius radius, Brush fill, double width, double height, double scale, out double pad)
    {
        var shadow = (DropShadowEffect)effect;
        pad = Math.Ceiling(shadow.BlurRadius + shadow.ShadowDepth + 4);
        var small = Corners(effect, radius, fill, scale, pad);
        var size = new Size(width + 2 * pad, height + 2 * pad);
        if (size.Width * scale < small.Width + 1 || size.Height * scale < small.Height + 1) return null;
        return Stretched(small, size, scale);
    }

    // Test seam: the largest difference, in one colour channel (0-255), between this picture and the plate blurred whole as before.
    internal static int DifferenceFromWholeBlur(Effect effect, CornerRadius radius, Brush fill, double width, double height, double scale)
    {
        if (Picture(effect, radius, fill, width, height, scale, out double pad) is not { } picture) return 255;
        var source = new Border { Width = width, Height = height, Margin = new Thickness(pad), CornerRadius = radius, Background = fill, Effect = effect };
        var size = new Size(width + 2 * pad, height + 2 * pad);
        source.Measure(size); source.Arrange(new Rect(size));
        var whole = new RenderTargetBitmap(picture.PixelWidth, picture.PixelHeight, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        whole.Render(source);
        var a = new byte[picture.PixelWidth * picture.PixelHeight * 4]; var b = new byte[a.Length];
        picture.CopyPixels(a, picture.PixelWidth * 4, 0); whole.CopyPixels(b, picture.PixelWidth * 4, 0);
        int worst = 0;
        for (int i = 0; i < a.Length; i++) worst = Math.Max(worst, Math.Abs(a[i] - b[i]));
        return worst;
    }

    // The blur of a straight edge is the same all along it, so the shadow of any popup is the shadow of one small plate whose middle row and column are
    // repeated: only that small plate is blurred (once per screen scale and theme fill, kept), and a popup's picture is made from it by copying pixels.
    // Blurring the whole popup took about 100 ms in weak mode; this takes a few.
    private static readonly Dictionary<(double Scale, Color Fill, CornerRadius Corners), (int[] Pixels, int Width, int Height, int Cut)> corners = [];
    private static (int[] Pixels, int Width, int Height, int Cut) Corners(Effect effect, CornerRadius radius, Brush fill, double scale, double pad)
    {
        var key = (scale, (fill as SolidColorBrush)?.Color ?? Colors.Transparent, radius);
        if (corners.TryGetValue(key, out var made)) return made;
        var shadow = (DropShadowEffect)effect;
        // Far enough from every corner that the middle row and column are untouched by the corners' curves and their blur.
        double reach = pad + Math.Max(Math.Max(radius.TopLeft, radius.TopRight), Math.Max(radius.BottomLeft, radius.BottomRight)) + shadow.BlurRadius + shadow.ShadowDepth;
        double plate = 2 * (reach - pad) + 4;
        var source = new Border { Width = plate, Height = plate, Margin = new Thickness(pad), CornerRadius = radius, Background = fill, Effect = effect };
        var size = new Size(plate + 2 * pad, plate + 2 * pad);
        source.Measure(size); source.Arrange(new Rect(size));
        var small = new RenderTargetBitmap((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        small.Render(source);
        var pixels = new int[small.PixelWidth * small.PixelHeight];
        small.CopyPixels(pixels, small.PixelWidth * 4, 0);
        made = (pixels, small.PixelWidth, small.PixelHeight, (int)Math.Ceiling(reach * scale));
        if (corners.Count > 8) corners.Clear();
        corners[key] = made;
        return made;
    }

    private static BitmapSource Stretched((int[] Pixels, int Width, int Height, int Cut) small, Size size, double scale)
    {
        int width = Math.Max(small.Width, (int)Math.Round(size.Width * scale)), height = Math.Max(small.Height, (int)Math.Round(size.Height * scale));
        var pixels = new int[width * height];
        int cut = small.Cut, right = width - small.Width, bottom = height - small.Height;
        for (int y = 0; y < height; y++)
        {
            int from = (y < cut ? y : y >= cut + bottom ? y - bottom : cut) * small.Width, to = y * width;
            Array.Copy(small.Pixels, from, pixels, to, cut);
            Array.Fill(pixels, small.Pixels[from + cut], to + cut, right);
            Array.Copy(small.Pixels, from + cut, pixels, to + cut + right, small.Width - cut);
        }
        var picture = BitmapSource.Create(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32, null, pixels, width * 4);
        picture.Freeze();
        return picture;
    }

    private static void Release(Border plate, State state)
    {
        if (state.Picture == null) return;
        ((Panel)plate.Parent).Children.Remove(state.Picture);
        state.Picture = null;
        state.Drawn = default;
        plate.Opacity = 1;
        plate.Effect = state.Shadow;   // closed: the plate is collapsed with its overlay, so this costs nothing until the next opening draws the picture again
    }
}
