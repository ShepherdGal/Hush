using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Hush;

// The shared waiting look (owner, November 20, 2026: "nothing in the app should be blank for waiting"; mockup B, "ticking steps + bar"): a short title, the
// named steps of what is happening, each ticking off with a green check (and its own result line) as it finishes, the step in progress turning a small accent
// arc, and one bar under them that eases toward full and completes only when all is done (EasedProgress). Built once in code; the arc's rotation is the only
// endless animation and runs only while a step is in progress and the control is visible (PerformanceRuleChecks allows it here and in the two gauge cues).
// Phase 4A (owner, December 5, 2026, mockup "progress-and-cancel", picks B and "build as shown"): the same piece shows searches AND doing-actions. A wait that
// can be stopped safely carries its Cancel on the heading line (AllowCancel); one that must finish shows no Cancel and one line under the bar saying why
// (MustFinish). Every long action and its choice is listed in UI/LongActions.cs.
public sealed class WaitSteps : StackPanel
{
    private sealed class Step
    {
        public required Grid Row; public required TextBlock Title, Detail; public required Grid Marker; public required Path Arc; public required TextBlock Check;
        public string State = "pending";
    }

    private readonly TextBlock heading = new() { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
    private readonly StackPanel list = new();
    private readonly Button cancel = new() { Content = "Cancel", Height = 32, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(12, 0, 0, 8), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    private readonly MustFinishLine note = new() { Margin = new Thickness(0, 8, 0, 0) };
    private Action? onCancel;
    private readonly Border track = new() { Height = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 12, 0, 0) };
    private readonly List<Step> steps = [];
    private readonly RotateTransform spin = new(0, 8, 8);
    private bool spinning;

    public WaitSteps()
    {
        Visibility = Visibility.Collapsed;
        heading.SetResourceReference(TextBlock.FontSizeProperty, "BodyFontSize");
        heading.SetResourceReference(TextBlock.ForegroundProperty, "HeadingBrush");
        track.SetResourceReference(Border.BackgroundProperty, "GlassEdgeBrush");
        var fill = new Border { CornerRadius = new CornerRadius(2), RenderTransformOrigin = new Point(0, 0.5), RenderTransform = new ScaleTransform(0, 1) };
        fill.SetResourceReference(Border.BackgroundProperty, "TealTextBrush");
        track.Child = fill;
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition());
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.VerticalAlignment = VerticalAlignment.Center;
        cancel.SetResourceReference(StyleProperty, "QuietButton");
        cancel.Click += (_, _) => PressCancel();
        Grid.SetColumn(cancel, 1);
        head.Children.Add(heading); head.Children.Add(cancel);
        Children.Add(head); Children.Add(list); Children.Add(track); Children.Add(note);
        IsVisibleChanged += (_, _) => UpdateSpin();
        System.Windows.Automation.AutomationProperties.SetName(this, "Working");
    }

    // Test seam: each step's state ("pending", "now", "done") and its result line.
    internal IReadOnlyList<(string Title, string State, string Detail)> Shown => steps.Select(step => (step.Title.Text, step.State, step.Detail.Text)).ToList();
    internal bool IsSpinning => spinning;
    internal bool CancelShown => cancel.Visibility == Visibility.Visible && cancel.IsEnabled;
    internal string MustFinishNote => note.Shown;
    internal string Title => heading.Text;

    // A wait that is safe to stop: Cancel sits on the heading line until the work ends. A press answers at once ("Stopping…", disabled) and calls `stop`;
    // the caller then ends the wait with Cancel() and says in its own result line what was done before the stop.
    public void AllowCancel(Action stop, string label = "Cancel")
    {
        onCancel = stop;
        cancel.Content = label; cancel.IsEnabled = true; cancel.Visibility = Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetName(cancel, label + ": " + heading.Text);
        note.Hide();
    }

    // A wait that must not be stopped halfway: no Cancel, and one plain line under the bar says why.
    public void MustFinish(string why)
    {
        onCancel = null; cancel.Visibility = Visibility.Collapsed;
        note.Show(why);
    }

    internal void PressCancel()
    {
        if (onCancel == null || !cancel.IsEnabled) return;
        cancel.IsEnabled = false; cancel.Content = "Stopping…";
        var stop = onCancel; onCancel = null;
        stop();
    }

    private void HideControls() { onCancel = null; cancel.Visibility = Visibility.Collapsed; note.Hide(); }

    // Starts a new wait: the heading, the step names, and how long the whole thing is expected to take (the bar's pace, not a promise).
    public void Begin(string title, double expectedSeconds, params string[] names)
    {
        heading.Text = title;
        HideControls();
        list.Children.Clear(); steps.Clear();
        foreach (string name in names) AddStep(name);
        EasedProgress.SetExpectedSeconds(track, expectedSeconds);
        EasedProgress.SetState(track, "idle");
        EasedProgress.SetState(track, "working");
        track.Visibility = Visibility.Visible;
        Visibility = Visibility.Visible;
        if (steps.Count > 0) Now(0);
    }

    // The step in progress (the ones before it count as done when they were not ticked yet).
    public void Now(int index, string detail = "")
    {
        for (int i = 0; i < steps.Count; i++)
        {
            if (i < index && steps[i].State != "done") Set(steps[i], "done", steps[i].Detail.Text);
            else if (i == index) Set(steps[i], "now", detail);
        }
        UpdateSpin();
    }

    // One step finished, with what it found ("4 updates found").
    public void Done(int index, string detail = "") { if (index < steps.Count) Set(steps[index], "done", detail); UpdateSpin(); }

    // All done: every step ticked, the bar completes and fades, and the whole thing leaves after a short moment so the last tick can be seen.
    public async Task FinishAsync()
    {
        foreach (var step in steps.Where(step => step.State != "done")) Set(step, "done", step.Detail.Text);
        UpdateSpin();
        HideControls();
        EasedProgress.SetState(track, "done");
        if (Motion.Animates && IsVisible) await Task.Delay(650);   // the last tick is seen; a wait nobody can see (a quiet read in a hidden tab) leaves at once
        Visibility = Visibility.Collapsed;
        EasedProgress.SetState(track, "idle");
    }

    // Stopped or failed: it leaves at once.
    public void Cancel() { HideControls(); Visibility = Visibility.Collapsed; EasedProgress.SetState(track, "idle"); UpdateSpin(); }

    private void AddStep(string name)
    {
        var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var marker = new Grid { Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
        var disc = new Ellipse { StrokeThickness = 1 }; disc.SetResourceReference(Shape.FillProperty, "RaisedBrush"); disc.SetResourceReference(Shape.StrokeProperty, "GlassEdgeBrush");   // the edge keeps a waiting step visible on a popup, whose fill is close to RaisedBrush
        var arc = new Path { Data = Geometry.Parse("M 8,1.5 A 6.5,6.5 0 1 1 1.5,8"), StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Width = 16, Height = 16,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, RenderTransform = spin, Visibility = Visibility.Collapsed };
        arc.SetResourceReference(Shape.StrokeProperty, "TealTextBrush");
        var check = new TextBlock { Text = "✓", FontSize = 11, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        check.SetResourceReference(TextBlock.ForegroundProperty, "GoodBrush");
        marker.Children.Add(disc); marker.Children.Add(arc); marker.Children.Add(check);
        var text = new StackPanel();
        var title = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap };
        title.SetResourceReference(TextBlock.FontSizeProperty, "SupportFontSize");
        title.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var detail = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        text.Children.Add(title); text.Children.Add(detail);
        Grid.SetColumn(text, 1);
        row.Children.Add(marker); row.Children.Add(text);
        list.Children.Add(row);
        steps.Add(new Step { Row = row, Title = title, Detail = detail, Marker = marker, Arc = arc, Check = check });
    }

    private static void Set(Step step, string state, string detail)
    {
        step.State = state;
        step.Arc.Visibility = state == "now" ? Visibility.Visible : Visibility.Collapsed;
        step.Check.Visibility = state == "done" ? Visibility.Visible : Visibility.Collapsed;
        step.Title.SetResourceReference(TextBlock.ForegroundProperty, state == "pending" ? "MutedBrush" : "HeadingBrush");
        step.Detail.Text = detail;
        step.Detail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // The arc turns only while a step is in progress and the control is on screen.
    private void UpdateSpin()
    {
        bool want = IsVisible && Visibility == Visibility.Visible && steps.Any(step => step.State == "now") && Motion.Animates;
        if (want == spinning) return;
        spinning = want;
        spin.BeginAnimation(RotateTransform.AngleProperty, want ? new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900)) { RepeatBehavior = RepeatBehavior.Forever } : null);
    }
}

// The one "this step must finish" line (Phase 4A): a small amber dot and one plain sentence, shown where an action cannot be stopped safely instead of a
// Cancel. WaitSteps uses it under its bar; row-based waits (System health, SSD Trim, Software Updates) put it under their rows.
public sealed class MustFinishLine : Grid
{
    private readonly TextBlock text = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap };

    // A grid, not a horizontal stack: a stack gives the text endless width, so a long reason ran out of a narrow popup instead of wrapping.
    public MustFinishLine()
    {
        Visibility = Visibility.Collapsed;
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition());
        var dot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 6, 8, 0), VerticalAlignment = VerticalAlignment.Top };
        dot.SetResourceReference(Shape.FillProperty, "MeterWarnBrush");
        text.SetResourceReference(TextBlock.ForegroundProperty, "FaintBrush");
        SetColumn(text, 1);
        Children.Add(dot); Children.Add(text);
    }

    internal string Shown => Visibility == Visibility.Visible ? text.Text : "";
    public void Show(string why) { text.Text = why; System.Windows.Automation.AutomationProperties.SetName(this, why); Visibility = Visibility.Visible; }
    public void Hide() => Visibility = Visibility.Collapsed;
}
