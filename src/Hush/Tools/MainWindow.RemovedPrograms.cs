using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Hush;

// One trace a removed program left (a folder, a key, a shortcut, a start-up entry or a task), with its proof: what is inside, when it last changed, and why.
internal sealed class HuntTraceRow : INotifyPropertyChanged
{
    internal HuntTraceRow(HuntFinding finding, bool elevated, HuntProgramRow program)
    {
        Finding = finding; Program = program;
        CanCheck = finding.Group != HuntGroup.Leave && (elevated || !finding.Item.NeedsAdministrator);
    }
    internal HuntFinding Finding { get; }
    internal HuntProgramRow Program { get; }
    public bool CanCheck { get; }
    public string Title => Short(Finding.Item.Kind == LeftoverKind.RunValue ? Finding.Item.Path.Replace("|", " → ", StringComparison.Ordinal) : Finding.Item.Path);
    public string FullPath => Finding.Item.Path;
    public string Detail => string.Join(" · ", new[] { KindName, Finding.Inside, Age, Finding.Item.Bytes > 0 ? InstalledProgram.FormatBytes(Finding.Item.Bytes) : "" }.Where(part => part.Length > 0));
    public string Proof => "Why: " + Finding.Item.Why + (CanCheck || Finding.Group == HuntGroup.Leave ? "" : " · needs administrator mode");
    public string BadgeText => RemovedProgramsText.Badge(Finding.Group);
    public BadgeTone BadgeTone => RemovedProgramsText.Tone(Finding.Group);
    private string KindName => Finding.Item.Kind switch { LeftoverKind.Folder => "Folder", LeftoverKind.File => "Shortcut", LeftoverKind.RegistryKey => "Settings key", LeftoverKind.RunValue => "Start-up entry", _ => "Scheduled task" };
    private string Age => Finding.Changed is { } when && when > DateTime.MinValue.AddYears(1) ? "last changed " + Ago(DateTime.UtcNow - when) : "";
    private static string Ago(TimeSpan span) => span.TotalDays < 1 ? "today" : span.TotalDays < 60 ? $"{(int)span.TotalDays} days ago" : span.TotalDays < 730 ? $"{(int)(span.TotalDays / 30)} months ago" : $"{(int)(span.TotalDays / 365)} years ago";
    private static string Short(string path)
    {
        if (path.Length <= 64) return path;
        var parts = path.Split('\\');
        return parts[0] + "\\…\\" + string.Join("\\", parts.Skip(Math.Max(1, parts.Length - 3)));
    }
    private bool isChecked;
    public bool Checked { get => isChecked; set { if (isChecked == value || !CanCheck) return; isChecked = value; Changed(nameof(Checked)); Program.RowChanged(); } }
    internal void Set(bool value) { if (isChecked == value || !CanCheck) return; isChecked = value; Changed(nameof(Checked)); }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string property) => PropertyChanged?.Invoke(this, new(property));
}

// One removed program (owner's pick A of the 4C mockup): its own checkbox for all its traces, a badge for the most careful group it holds, and a chevron
// that opens its traces with their proof. Closed at first; nothing is ticked for the person.
internal sealed class HuntProgramRow : INotifyPropertyChanged
{
    internal HuntProgramRow(string name, IEnumerable<HuntFinding> findings, bool elevated, Action changed)
    {
        Name = name; this.changed = changed;
        Rows = findings.Select(finding => new HuntTraceRow(finding, elevated, this)).ToList();
    }
    private readonly Action changed;
    public string Name { get; }
    public List<HuntTraceRow> Rows { get; }
    public string Initial { get { char first = Name.FirstOrDefault(char.IsLetterOrDigit); return first == default ? "?" : char.ToUpperInvariant(first).ToString(); } }
    public Brush TileBrush => ProgramIcons.TileFor(Name);
    internal long Bytes => Rows.Sum(row => row.Finding.Item.Bytes);
    public string SizeText => Bytes > 0 ? InstalledProgram.FormatBytes(Bytes) : "";
    public string Detail
    {
        get
        {
            int safe = Rows.Count(row => row.Finding.Group == HuntGroup.Safe);
            return $"{Rows.Count} place{(Rows.Count == 1 ? "" : "s")}" + (safe > 0 ? $" · {safe} safe to remove" : "");
        }
    }
    // The most careful group it holds: Leave alone only when nothing else can be ticked.
    internal HuntGroup Worst => Rows.All(row => row.Finding.Group == HuntGroup.Leave) ? HuntGroup.Leave : Rows.Any(row => row.Finding.Group == HuntGroup.First) ? HuntGroup.First : HuntGroup.Safe;
    public string BadgeText => RemovedProgramsText.Badge(Worst);
    public BadgeTone BadgeTone => RemovedProgramsText.Tone(Worst);
    public bool CanCheck => Rows.Any(row => row.CanCheck);
    public string SelectName => "Select everything " + Name + " left behind";
    public string OpenName => "Show what " + Name + " left behind";
    private bool isOpen;
    public bool IsOpen { get => isOpen; set { if (isOpen == value) return; isOpen = value; PropertyChanged?.Invoke(this, new(nameof(IsOpen))); } }
    public bool? Checked
    {
        get { var usable = Rows.Where(row => row.CanCheck).ToList(); int on = usable.Count(row => row.Checked); return on == 0 ? false : on == usable.Count ? true : null; }
        set { bool target = value ?? false; foreach (var row in Rows) row.Set(target); RowChanged(); }
    }
    internal void RowChanged() { PropertyChanged?.Invoke(this, new(nameof(Checked))); changed(); }
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal static class RemovedProgramsText
{
    internal static string Badge(HuntGroup group) => group switch { HuntGroup.Safe => "Safe to remove", HuntGroup.First => "Check first", _ => "Leave alone" };
    internal static BadgeTone Tone(HuntGroup group) => group switch { HuntGroup.Safe => BadgeTone.Good, HuntGroup.First => BadgeTone.Check, _ => BadgeTone.Neutral };
}

// Tools > Programs > Removed programs (Phase 4C, owner, December 5, 2026; owner's picks of the 4C mockup: icon tabs Installed | Removed programs, one row per
// removed program, the search by name here). Read only when the tab is opened (or the person searches); Cancel stops the search at once.
public partial class MainWindow
{
    // Test seam: the test runner points the hunt at fixture folders, a fixture registry key and a made-up world for every window.
    internal static Func<CancellationToken, LeftoverHunt> LeftoverHuntFactory = RealHunt;

    private static LeftoverHunt RealHunt(CancellationToken token)
    {
        var places = LeftoverPlacesFactory();
        var tasks = TaskSystemFactory().List();
        var world = HuntWorld.Read(ProgramSystemFactory().List(), () => StoreAppSystemFactory().List(), () => ServiceSystemFactory().List(), tasks, places, token);
        return new LeftoverHunt(places, world, tasks, DateTime.UtcNow);
    }

    private static readonly Geometry InstalledIcon = Frozen("M3,3.5 H8.5 V9 H3 Z M11.5,3.5 H17 V9 H11.5 Z M3,11 H8.5 V16.5 H3 Z M11.5,11 H17 V16.5 H11.5 Z");
    private static readonly Geometry RemovedIcon = Frozen("M4,5.5 H16 M7.5,5.5 V3.5 H12.5 V5.5 M5.5,5.5 L6.5,16.5 H13.5 L14.5,5.5 M8.5,8.5 V13.5 M11.5,8.5 V13.5");

    private readonly List<TweaksTab> programsViews =
    [
        new("installed", "Installed") { IconGeometry = InstalledIcon, CountIsWaiting = false, Open = true },
        new("removed", "Removed programs") { IconGeometry = RemovedIcon, CountIsWaiting = false },
    ];
    private string programsView = "installed";
    private List<HuntProgramRow> huntRows = [];
    private CancellationTokenSource? huntCancellation;
    private bool huntBusy, huntRead;
    private string huntQuery = "";

    internal string ProgramsView => programsView;
    internal IReadOnlyList<HuntProgramRow> HuntRows => huntRows;
    internal bool HuntBusy => huntBusy;

    internal void ShowProgramsView(string view)
    {
        programsView = view;
        ProgramsViewTabs.ItemsSource ??= programsViews;
        foreach (var tab in programsViews) tab.Open = tab.Key == view;
        ProgramsInstalledView.Visibility = ProgramsInstalledBar.Visibility = view == "installed" ? Visibility.Visible : Visibility.Collapsed;
        ProgramsRemovedView.Visibility = view == "removed" ? Visibility.Visible : Visibility.Collapsed;
        if (view == "removed" && !huntRead && !huntBusy) _ = RefreshHuntAsync();
    }

    private void ProgramsViewTab_Select(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is TweaksTab tab && tab.Key != programsView) { ShowProgramsView(tab.Key); Motion.Reveal(programsView == "removed" ? ProgramsRemovedView : ProgramsInstalledView); }
    }

    private void HuntLook_Click(object sender, RoutedEventArgs e) => _ = RefreshHuntAsync(HuntSearch.Text);
    private void HuntSearch_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; _ = RefreshHuntAsync(HuntSearch.Text); } }
    private void HuntSearch_Changed(object sender, TextChangedEventArgs e)
    {
        // Clearing the box goes back to the whole hunt; a name is searched when the person presses Enter or Look.
        if (HuntSearch.Text.Trim().Length == 0 && huntQuery.Length > 0 && !huntBusy) _ = RefreshHuntAsync("");
    }

    // The whole hunt (text empty) or the search by name. Cancel answers at once and says what was looked at; nothing is ever changed by looking.
    internal async Task RefreshHuntAsync(string? text = null)
    {
        if (huntBusy) return;
        string query = (text ?? huntQuery).Trim();
        if (query.Length is > 0 and < 3) { ShowHuntStatus("Type at least three letters of a program or company name."); return; }
        huntBusy = true;
        huntCancellation = new CancellationTokenSource();
        var token = huntCancellation.Token;
        HuntStatus.Visibility = Visibility.Collapsed;
        HuntLookButton.IsEnabled = false;
        int reached = 0;
        try
        {
            HuntWait.Begin(query.Length == 0 ? "Looking for what removed programs left" : $"Looking for \"{query}\"", 8,
                "Installed programs, Store apps, services and tasks", "Folders in the usual places", "Settings in the registry", "Shortcuts, start-up entries and tasks");
            HuntWait.AllowCancel(() => huntCancellation?.Cancel());
            HuntWait.Now(0);
            var hunt = await Task.Run(() => LeftoverHuntFactory(token), token);
            HuntWait.Done(0); reached = 1; HuntWait.Now(1);
            var progress = new Progress<int>(step => { for (int i = reached; i < step; i++) HuntWait.Done(i); reached = Math.Max(reached, step); if (step < 4) HuntWait.Now(step); });
            var found = await Task.Run(() => query.Length == 0 ? hunt.Find(token, progress) : hunt.Search(query, token, progress), token);
            for (int i = reached; i < 4; i++) HuntWait.Done(i);
            await HuntWait.FinishAsync();
            huntQuery = query; huntRead = true;
            ShowHunt(found, query);
        }
        catch (OperationCanceledException)
        {
            HuntWait.Cancel();
            ShowHuntStatus(reached == 0 ? "Stopped before Hush looked at anything. Nothing was changed." : "Stopped. Hush had read what is installed but had not finished looking at folders and settings. Nothing was changed.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            HuntWait.Cancel();
            ShowHuntStatus("Hush could not look right now: " + ex.Message);
        }
        finally { huntBusy = false; HuntLookButton.IsEnabled = true; huntCancellation?.Dispose(); huntCancellation = null; }
    }

    private void ShowHunt(IReadOnlyList<HuntFinding> found, string query)
    {
        bool elevated = ToolsElevated;
        huntRows = found.GroupBy(finding => finding.Program, StringComparer.OrdinalIgnoreCase)
            .Select(group => new HuntProgramRow(group.Key, group.OrderBy(finding => finding.Group).ThenByDescending(finding => finding.Item.Bytes), elevated, UpdateHuntSelected))
            .OrderBy(row => row.Worst == HuntGroup.Leave ? 1 : 0).ThenByDescending(row => row.Bytes).ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        HuntList.ItemsSource = huntRows;
        var rows = huntRows.SelectMany(row => row.Rows).ToList();
        HuntSummaryCard.Summary = rows.Count > 0 ? HuntSummaryOf(rows, query) : null;
        HuntEmpty.Text = query.Length > 0 ? $"Nothing named like \"{query}\" was found." : "Nothing left behind by removed programs was found. Only what nothing on this PC uses and nothing changed for 30 days is shown.";
        HuntEmpty.Visibility = huntRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        programsViews[1].Count = huntRows.Count(row => row.Worst != HuntGroup.Leave).ToString(System.Globalization.CultureInfo.CurrentCulture);
        UpdateHuntSelected();
    }

    private void UpdateHuntSelected()
    {
        int count = huntRows.Sum(row => row.Rows.Count(trace => trace.Checked));
        HuntRemoveButton.IsEnabled = count > 0 && !huntBusy;
        HuntRemoveButton.Content = count > 0 ? $"Remove {count} selected" : "Remove selected";
    }

    private void ShowHuntStatus(string text) { HuntStatus.Text = text; HuntStatus.Visibility = Visibility.Visible; }

    private void HuntSummary_TickSafe(object? sender, EventArgs e)
    {
        foreach (var row in huntRows.SelectMany(program => program.Rows).Where(row => row.CanCheck && row.Finding.Group == HuntGroup.Safe)) row.Checked = true;
    }

    // Removing what the person ticked: asks first, backs everything up (one backup per program), removes, then shows what happened and looks again.
    private async void HuntRemove_Click(object sender, RoutedEventArgs e)
    {
        var chosen = huntRows.Select(program => (program.Name, Items: program.Rows.Where(row => row.Checked).Select(row => row.Finding.Item).ToList())).Where(pair => pair.Items.Count > 0).ToList();
        int total = chosen.Sum(pair => pair.Items.Count);
        if (total == 0 || huntBusy) return;
        if (!await AskConsent($"Remove {total} thing{(total == 1 ? "" : "s")} left behind?", "Hush backs everything up first, then removes it. You can put it back from \"Removed leftovers you can restore\" below.", "Remove", "Cancel")) return;
        huntBusy = true; HuntRemoveButton.IsEnabled = false; HuntLookButton.IsEnabled = false;
        var reports = new List<(string Program, LeftoverReport Report)>();
        try
        {
            HuntWait.Begin("Removing what removed programs left", Math.Max(2, total * 0.5), [.. chosen.Select(pair => pair.Name)]);
            HuntWait.MustFinish("Removing runs to the end once started, so the backup always matches what was removed.");
            var remover = Remover();
            for (int i = 0; i < chosen.Count; i++)
            {
                HuntWait.Now(i);
                var (name, items) = chosen[i];
                var report = await Task.Run(() => remover.Remove(name, items));
                reports.Add((name, report));
                HuntWait.Done(i, report.Removed + report.AtRestart > 0 ? $"{report.Removed + report.AtRestart} removed" : "left alone");
            }
            await HuntWait.FinishAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { HuntWait.Cancel(); ShowHuntStatus("Removing stopped: " + ex.Message); }
        finally { huntBusy = false; HuntLookButton.IsEnabled = true; }
        RefreshBackups();
        if (reports.Count > 0)
        {
            int removed = reports.Sum(r => r.Report.Removed + r.Report.AtRestart), failed = reports.Sum(r => r.Report.Failed);
            var lines = reports.Select(r => new ResultLine(r.Report.Failed == 0, r.Program + ": " + r.Report.Text)).ToList();
            await ShowResultAsync(failed == 0 ? "Leftovers removed" : "Some leftovers stayed", $"{removed} removed and backed up" + (failed > 0 ? $" · {failed} left alone" : ""), lines,
                "To put something back, open \"Removed leftovers you can restore\" in Programs.");
        }
        huntRead = false;
        await RefreshHuntAsync();
    }
}
