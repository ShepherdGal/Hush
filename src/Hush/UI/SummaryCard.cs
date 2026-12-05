using System.Windows;
using System.Windows.Controls;

namespace Hush;

// One group of a search's summary: how many rows, their size (0 = no size to show) and the plain reason the rows are in it.
public sealed record SummaryGroup(int Count, long Bytes, string Why)
{
    public string CountText => Count.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
    public string SizeText => Bytes > 0 ? InstalledProgram.FormatBytes(Bytes) : "";
    public Visibility SizeVisibility => Bytes > 0 ? Visibility.Visible : Visibility.Collapsed;
}

// What a search found, in the three groups every tool uses (Phase 4B, owner's pick A of the 4B mockup): Safe to remove, Check first,
// Leave alone. Each tool puts each row in a group by a written rule with a reason the person can read; never a guess. CanTick = false for tools whose
// rule is "nothing is ticked for the person" (Duplicates, Game Session, Old devices): the card then shows no button and says so.
public sealed record SearchSummary(string Title, SummaryGroup Safe, SummaryGroup First, SummaryGroup Leave, string Advice, bool CanTick,
    string SafeName = "Safe to remove", string FirstName = "Check first", string LeaveName = "Leave alone")
{
    public int Total => Safe.Count + First.Count + Leave.Count;
    public string TotalText => $"{Total:N0} in all";
    public string TickText => $"Tick the {Safe.Count:N0} safe one{(Safe.Count == 1 ? "" : "s")}";
    public Visibility TickVisibility => CanTick && Safe.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NoTickVisibility => CanTick ? Visibility.Collapsed : Visibility.Visible;
}

// The one summary card after every search (Phase 4B): three tiles side by side (a 3 DIP colored line, the group's name in its color, the count in
// light figures, the size and a one-line reason), one sentence of advice in a soft accent box, and one button that ticks ONLY the Safe group
// (the tool's TickSafe handler does the ticking). The look is the implicit SummaryCard style in App.xaml; hidden while Summary is null.
public sealed class SummaryCard : Control
{
    public static readonly DependencyProperty SummaryProperty = DependencyProperty.Register(nameof(Summary), typeof(SearchSummary), typeof(SummaryCard),
        new PropertyMetadata(null, (d, e) => ((SummaryCard)d).Visibility = e.NewValue == null ? Visibility.Collapsed : Visibility.Visible));

    public SearchSummary? Summary { get => (SearchSummary?)GetValue(SummaryProperty); set => SetValue(SummaryProperty, value); }

    // Raised when the person presses "Tick the N safe ones"; the tool ticks its Safe rows and nothing else.
    public event EventHandler? TickSafe;

    static SummaryCard()
    {
        FocusableProperty.OverrideMetadata(typeof(SummaryCard), new FrameworkPropertyMetadata(false));
        IsTabStopProperty.OverrideMetadata(typeof(SummaryCard), new FrameworkPropertyMetadata(false));
    }

    public SummaryCard() => Visibility = Visibility.Collapsed;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("TickButton") is Button button) button.Click += (_, _) => PressTick();
    }

    // Also the test seam: pressing the button.
    internal void PressTick() { if (Summary is { CanTick: true, Safe.Count: > 0 }) TickSafe?.Invoke(this, EventArgs.Empty); }
}
