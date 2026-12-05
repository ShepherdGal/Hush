using System.Windows;
using System.Windows.Controls;

namespace Hush;

// The five tones of the one shared badge (Phase 4B, owner, December 5, 2026: "soft filled pill").
// Good = green (all fine), New = the main color (something waits), Check = amber (worth a look),
// Risk = the Clean red (real risk only: the only red in Hush), Neutral = muted (a plain fact).
public enum BadgeTone { Neutral, Good, New, Check, Risk }

// The one status badge of Hush (Phase 4B): a soft filled pill, 22 high, 11 corners, 12 SemiBold text, 10 padding at the sides. The tone picks one
// theme brush that colors the text and, at low opacity, the fill, so every badge looks the same everywhere and follows the theme and main color.
// The look lives in App.xaml (the implicit StatusBadge style); never hand-build a chip again (`BadgeChecks` in the tests fails on one).
public sealed class StatusBadge : Control
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(StatusBadge), new PropertyMetadata(""));
    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(nameof(Tone), typeof(BadgeTone), typeof(StatusBadge),
        new PropertyMetadata(BadgeTone.Neutral, (d, e) => ((StatusBadge)d).ApplyTone()));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public BadgeTone Tone { get => (BadgeTone)GetValue(ToneProperty); set => SetValue(ToneProperty, value); }

    static StatusBadge()
    {
        FocusableProperty.OverrideMetadata(typeof(StatusBadge), new FrameworkPropertyMetadata(false));
        IsTabStopProperty.OverrideMetadata(typeof(StatusBadge), new FrameworkPropertyMetadata(false));
    }

    public StatusBadge() => ApplyTone();

    // The theme brush of each tone (the same keys the rest of Hush uses for these meanings).
    public static string BrushKey(BadgeTone tone) => tone switch
    {
        BadgeTone.Good => "GoodBrush",
        BadgeTone.New => "TealTextBrush",
        BadgeTone.Check => "MeterWarnBrush",
        BadgeTone.Risk => "CleanTextBrush",
        _ => "MutedBrush",
    };

    private void ApplyTone() => SetResourceReference(ForegroundProperty, BrushKey(Tone));
}
