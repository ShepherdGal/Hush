using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace Hush;

// One row of a Tools list. Rows notify only what changes (the tick).
internal abstract class ToolRow : INotifyPropertyChanged
{
    public abstract string Name { get; }
    public abstract string Detail { get; }
    public string Initial { get { char first = Name.FirstOrDefault(char.IsLetterOrDigit); return first == default ? "?" : char.ToUpperInvariant(first).ToString(); } }
    public string Topic { get; internal set; } = "";
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Changed(string property) => PropertyChanged?.Invoke(this, new(property));
}

internal sealed class ProgramRow(InstalledProgram program) : ToolRow
{
    internal InstalledProgram Program { get; } = program;
    public override string Name => Program.Name;
    public override string Detail => Program.UninstallerMissing ? (Program.Detail.Length > 0 ? Program.Detail + " · " : "") + "its uninstaller is missing" : Program.Detail;
    public string ActionLabel => Program.UninstallerMissing ? "Remove leftovers" : "Uninstall";
    public string ActionName => ActionLabel + " " + Name;
    public string SelectName => "Select " + Name + " to uninstall with others";
    private bool isChecked;
    public bool Checked { get => isChecked; set { if (isChecked == value) return; isChecked = value; Changed(nameof(Checked)); } }

    // The Phase D row: who made it and when (or that its uninstaller is gone), its size and its share of the largest program as a bar.
    public string Meta => Program.UninstallerMissing ? "Uninstaller missing" + (Program.InstallLocation != null ? " · folder left behind" : "")
        : string.Join(" · ", new[] { Program.Publisher, Program.Installed is { } date ? "installed " + date.ToString("d MMM yyyy", System.Globalization.CultureInfo.CurrentCulture) : "", UsedText }.Where(part => part.Length > 0));
    // Owner, November 28, 2026: when Windows last saw the program started (Tools/CareInsights.cs ProgramUsage). Empty until it has been read.
    private DateTime? lastUsed; private bool usageRead;
    internal DateTime? LastUsed => lastUsed;
    internal void SetLastUsed(DateTime? when) { lastUsed = when; usageRead = true; Changed(nameof(Meta)); }
    internal bool UnusedFor(TimeSpan span) => usageRead && lastUsed is { } when && DateTime.UtcNow - when > span;
    private string UsedText => !usageRead ? "" : lastUsed is not { } when ? "no record of use" : "last used " + Ago(DateTime.UtcNow - when);
    private static string Ago(TimeSpan span) => span.TotalDays < 1 ? "today" : span.TotalDays < 2 ? "yesterday" : span.TotalDays < 60 ? $"{(int)span.TotalDays} days ago"
        : span.TotalDays < 730 ? $"{(int)(span.TotalDays / 30.4)} months ago" : $"{(int)(span.TotalDays / 365)} years ago";
    public string SizeLabel => Program.Bytes > 0 ? InstalledProgram.FormatBytes(Program.Bytes) : "—";
    private double share;
    internal double Share { get => share; set { share = Math.Clamp(value, 0, 1); Changed(nameof(ShareStar)); Changed(nameof(RestStar)); } }
    public System.Windows.GridLength ShareStar => new(Math.Max(share, 0.001), System.Windows.GridUnitType.Star);
    public System.Windows.GridLength RestStar => new(Math.Max(1 - share, 0.001), System.Windows.GridUnitType.Star);
    // Its own icon, read on a worker thread after the list is shown (owner's pick: a letter tile in a soft color from its name until then, or when it has none).
    private System.Windows.Media.ImageSource? icon;
    public System.Windows.Media.ImageSource? Icon { get => icon; internal set { icon = value; Changed(nameof(Icon)); Changed(nameof(HasIcon)); } }
    public bool HasIcon => icon != null;
    public System.Windows.Media.Brush TileBrush => ProgramIcons.TileFor(Name);
    public double TileOpacity => Program.UninstallerMissing ? 0.5 : 1;   // a program that is mostly gone looks faded, as in the mockup
}

// One Store app (round 2, owner's pick A, December 14, 2026): its own logo (a letter tile until it arrives, or
// when it has none), name, publisher and installed date, a green dot while it runs, its size, and plain buttons on the row: Close (only while it runs),
// Reset and Remove. A Leave alone app shows a lock with its reason and offers only Close.
internal sealed class StoreAppRow(StoreApp app) : ToolRow
{
    internal StoreApp App { get; } = app;
    public override string Name => App.Name;
    public override string Detail => App.Detail;
    public string Meta => string.Join(" · ", new[] { App.Publisher, App.Installed is { } date ? "installed " + date.ToString("d MMM yyyy", System.Globalization.CultureInfo.CurrentCulture) : "" }.Where(part => part.Length > 0));
    public Visibility MetaVisibility => Meta.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string SizeLabel => App.Bytes > 0 ? InstalledProgram.FormatBytes(App.Bytes) : "—";
    public long Bytes => App.Bytes;
    public DateTime InstalledSort => App.Installed ?? DateTime.MinValue;   // public: the list sorts by it
    internal StoreGroup Group => StoreAppRules.GroupOf(App);
    public bool Locked => App.LeaveReason != null;
    public string BadgeText => Locked ? "Leave alone" : "Check first";
    public BadgeTone BadgeTone => Locked ? BadgeTone.Neutral : BadgeTone.Check;
    public string BadgeTip => App.LeaveReason ?? "Only you know whether you still use it";
    public Visibility LockVisibility => Locked ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ChangeVisibility => Locked ? Visibility.Collapsed : Visibility.Visible;
    private bool running;
    public bool Running { get => running; set { running = value; Changed(nameof(Running)); Changed(nameof(RunningVisibility)); } }
    public Visibility RunningVisibility => running ? Visibility.Visible : Visibility.Collapsed;
    public string RemoveName => "Remove " + Name;
    public string ResetName => "Reset " + Name;
    public string CloseName => "Close " + Name;
    public System.Windows.Media.Brush TileBrush => ProgramIcons.TileFor(Name);
    private System.Windows.Media.ImageSource? icon;
    public System.Windows.Media.ImageSource? Icon { get => icon; internal set { icon = value; Changed(nameof(Icon)); Changed(nameof(HasIcon)); } }
    public bool HasIcon => icon != null;
}

// The plain-text label over one group of Store apps (owner, December 14, 2026: "safe to remove text without background and borders"): its title, how many
// and why, and for the extras one "Remove all" (it asks first, listing them).
internal sealed record StoreGroupHead(StoreGroup Group, string Title, int Count, string Why)
{
    public string CountWhy => $"· {Count} · {Why}";
    public Visibility RemoveAllVisibility => Group == StoreGroup.Extra && Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    public string RemoveAllText => $"Remove all {Count}";
}

// Picks the head or the app template for the one Store apps list (a flat list, so the visible-rows panel still builds only what is on screen).
public sealed class StoreRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? App { get; set; }
    public DataTemplate? Head { get; set; }
    public override DataTemplate? SelectTemplate(object item, DependencyObject container) => item is StoreGroupHead ? Head : App;
}

internal sealed class ExtensionRow(BrowserExtension extension) : ToolRow
{
    internal BrowserExtension Extension { get; } = extension;
    public override string Name => Extension.Name;
    public override string Detail => Extension.Detail;
    public bool Locked => Extension.ByPolicy;
    public string ActionLabel => Extension.Chromium ? "Remove in " + Extension.Browser : "Remove";
    public string ActionName => (Extension.Chromium ? "Open " + Extension.Browser + " to remove " : "Remove ") + Name;
    public System.Windows.Media.Brush TileBrush => ProgramIcons.TileFor(Name);
    // Phase 4G (owner, December 5, 2026: "the extension's own icon"): read from its own folder or file; the letter tile only when it has none.
    private System.Windows.Media.ImageSource? icon;
    public System.Windows.Media.ImageSource? Icon { get => icon; internal set { icon = value; Changed(nameof(Icon)); Changed(nameof(HasIcon)); } }
    public bool HasIcon => icon != null;
}

internal sealed class BackupRow(LeftoverBackup backup)
{
    internal LeftoverBackup Backup { get; } = backup;
    public string Name => Backup.Program;
    public string Detail => Backup.When.ToString("d MMM yyyy, HH:mm", System.Globalization.CultureInfo.CurrentCulture) + $" · {Backup.Items} item{(Backup.Items == 1 ? "" : "s")}" + (Backup.Bytes > 0 ? " · " + InstalledProgram.FormatBytes(Backup.Bytes) : "") + (Backup.Restored ? " · restored" : "");
    public string RestoreName => "Restore what was removed from " + Name;
    public string DeleteName => "Delete the backup of " + Name;
}

internal sealed class StepItem(string label) : INotifyPropertyChanged
{
    public string Label { get; } = label;
    public bool More { get; init; } = true;   // a short line joins it to the next step (not after the last)
    private bool lit, current;
    public bool Lit { get => lit; set { lit = value; PropertyChanged?.Invoke(this, new(nameof(Lit))); } }
    public bool Current { get => current; set { current = value; PropertyChanged?.Invoke(this, new(nameof(Current))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed class LeftoverRow : INotifyPropertyChanged
{
    internal LeftoverRow(Leftover item, bool elevated, LeftoverGroupRow group)
    {
        Item = item; Group = group;
        CanCheck = elevated || !item.NeedsAdministrator;
        isChecked = item.Safe && CanCheck;
    }
    internal Leftover Item { get; }
    internal LeftoverGroupRow Group { get; }
    public bool CanCheck { get; }
    // A long path keeps its end (the part that names the program); the full path is in the tooltip.
    public string Title => Short(Item.Kind == LeftoverKind.RunValue ? Item.Path.Replace("|", " → ", StringComparison.Ordinal) : Item.Path);
    public string FullPath => Item.Path;
    private static string Short(string path)
    {
        if (path.Length <= 64) return path;
        var parts = path.Split('\\');
        string tail = string.Join("\\", parts.Skip(Math.Max(1, parts.Length - 3)));
        return parts[0] + "\\…\\" + tail;
    }
    public string Detail => Item.Why + (Item.Bytes > 0 ? " · " + InstalledProgram.FormatBytes(Item.Bytes) : "") + (CanCheck ? "" : " · needs administrator mode");
    private bool isChecked;
    public bool Checked { get => isChecked; set { if (isChecked == value || !CanCheck) return; isChecked = value; PropertyChanged?.Invoke(this, new(nameof(Checked))); Group.RowChanged(); } }
    internal void Set(bool value) { if (isChecked == value || !CanCheck) return; isChecked = value; PropertyChanged?.Invoke(this, new(nameof(Checked))); }
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed class LeftoverGroupRow : INotifyPropertyChanged
{
    internal LeftoverGroupRow(string name, IEnumerable<Leftover> items, bool elevated, Action changed)
    {
        Name = name; this.changed = changed;
        Rows = items.Select(item => new LeftoverRow(item, elevated, this)).ToList();
    }
    private readonly Action changed;
    public string Name { get; }
    public List<LeftoverRow> Rows { get; }
    public bool CanCheck => Rows.Any(row => row.CanCheck);
    public string SelectName => "Select all " + Name.ToLowerInvariant();
    public string Summary { get { long bytes = Rows.Sum(row => row.Item.Bytes); return $" · {Rows.Count}" + (bytes > 0 ? " · " + InstalledProgram.FormatBytes(bytes) : ""); } }
    private bool isOpen;
    public bool IsOpen { get => isOpen; set { isOpen = value; PropertyChanged?.Invoke(this, new(nameof(IsOpen))); } }
    // Ticked when every row that can be ticked is, empty when none is, mixed otherwise; ticking it ticks or clears the whole group.
    public bool? Checked
    {
        get { var usable = Rows.Where(row => row.CanCheck).ToList(); int on = usable.Count(row => row.Checked); return on == 0 ? false : on == usable.Count ? true : null; }
        set { bool target = value ?? false; foreach (var row in Rows) row.Set(target); RowChanged(); }
    }
    internal void RowChanged() { PropertyChanged?.Invoke(this, new(nameof(Checked))); changed(); }
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed record WipeDrive(string Root, string Label)
{
    public string ActionName => "Wipe the free space of " + Root;
}

// Tools (owner, November 19, 2026; Pro only). A page like Settings with four cards: Programs, Store apps, Browser extensions and Shredder. Every card reads its
// list when it is opened, never when the page opens.
public partial class MainWindow
{
    // Test seams: the test runner installs fakes and throw-away places for every window; the product uses the real ones.
    internal static Func<IProgramSystem> ProgramSystemFactory = () => new RegistryProgramSystem();
    internal static Func<LeftoverPlaces> LeftoverPlacesFactory = LeftoverPlaces.Default;
    internal static Func<IStoreAppSystem> StoreAppSystemFactory = () => new WindowsStoreAppSystem();
    internal static Func<IReadOnlyList<BrowserRoot>> BrowserRootsFactory = BrowserExtensionFinder.DefaultRoots;
    internal static Func<string, bool> BrowserIsRunning = BrowserExtensionFinder.BrowserRunning;
    internal static Action<string, string> ProgramStarter = (exe, arguments) =>
    {
        try { Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = true })?.Dispose(); } catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
    };
    internal static Func<IReadOnlyList<string>> ShredNeverFactory = Shredder.DefaultNever;
    internal static Func<IReadOnlyList<WipeDrive>> WipeDrivesFactory = () => DriveInfo.GetDrives()
        .Where(drive => drive.IsReady && drive.DriveType is DriveType.Fixed or DriveType.Removable)
        .Select(drive => new WipeDrive(drive.RootDirectory.FullName, $"{drive.RootDirectory.FullName.TrimEnd('\\')} {drive.VolumeLabel}".Trim() + " · " + InstalledProgram.FormatBytes(drive.AvailableFreeSpace) + " free")).ToList();
    internal static Func<string, string> WipeFolderFor = Shredder.WipeFolder;
    internal static long? WipeLimitForTests;

    private string toolsDataFolder = CleanupEngine.DataDirectory;
    private IProgramSystem? programSystem;
    private IProgramSystem Programs => programSystem ??= ProgramSystemFactory();
    private List<ProgramRow> programRows = [];
    private readonly ObservableCollection<string> shredItems = [];
    private CancellationTokenSource? shredCancellation;
    internal IReadOnlyList<ProgramRow> ProgramRows => programRows;

    private bool ToolsElevated => AdminMode.Elevation.IsElevated;

    // Elevated: backups live in the administrator-only folder (an elevated restore must never read a list another program could have written).
    private string LeftoverBackupRoot => ToolsElevated && toolsDataFolder == CleanupEngine.DataDirectory
        ? AdminOnlyDirectory.Ensure(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Hush", "Uninstall backups"))
        : Path.Combine(toolsDataFolder, "Uninstall backups");
    private LeftoverRemover Remover() => new(LeftoverBackupRoot, Path.Combine(toolsDataFolder, "Logs", "uninstall.jsonl"), LeftoverPlacesFactory(), ToolsElevated);

    private void Tools_Click(object sender, RoutedEventArgs e)
    {
        if (busy || !IsProMode) return;
        // The Tools tab while a tool is open goes back to the Overview.
        if (ToolsPage.Visibility == Visibility.Visible) { if (!ToolsHomeShown) { ShowToolsHome(); Motion.Reveal(ToolFocusCard); } return; }
        SelectTab("Tools");
        if (SettingsPage.Visibility == Visibility.Visible) { settingsVisit++; StopResourceIndicators(); }
        Motion.EnterPage(MainContent, () =>
        {
            ScanPage.Visibility = ReviewPage.Visibility = SettingsPage.Visibility = TweaksPage.Visibility = Visibility.Collapsed;
            ToolsPage.Visibility = Visibility.Visible;
        });
        if (WipeDrivesList.ItemsSource == null) WipeDrivesList.ItemsSource = WipeDrivesFactory();
        ShredList.ItemsSource ??= shredItems;
        // Owner, November 20, 2026: Tools opens on the overview of every tool (nothing is read until a tool is opened).
        ShowToolsHome();
    }

    // ----- Programs -----

    private void Programs_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        ProgramsViewTabs.ItemsSource ??= programsViews;
        if (programRows.Count == 0) _ = RefreshProgramsAsync();
    }
    private void RefreshPrograms_Click(object sender, RoutedEventArgs e) => _ = RefreshProgramsAsync();

    private bool programsBusy;
    internal async Task RefreshProgramsAsync()
    {
        if (programsBusy) return;
        programsBusy = true;
        try
        {
            ProgramsWait.Begin("Reading your programs", 4, "Installed programs and their sizes");   // never blank while waiting
            var programs = await Task.Run(() => Programs.List());
            _ = ProgramsWait.FinishAsync();
            foreach (var row in programRows) row.PropertyChanged -= ProgramRowChanged;
            programRows = programs.Select(program => new ProgramRow(program)).ToList();
            foreach (var row in programRows) row.PropertyChanged += ProgramRowChanged;
            // Phase D (owner, November 20, 2026): ONE ordered list with a sort switch (largest first by default) instead of date topics, so the order is what the
            // person chose; each row shows its share of the largest program as a bar.
            long largest = Math.Max(1, programRows.Count == 0 ? 1 : programRows.Max(row => row.Program.Bytes));
            foreach (var row in programRows) row.Share = row.Program.Bytes / (double)largest;
            ShowProgramsSort();
            ApplyProgramsView();
            LoadProgramIcons(programRows);
            LoadProgramUsage(programRows);
            RefreshToolTiles();
            int missing = programRows.Count(row => row.Program.UninstallerMissing);
            ProgramsSummary.Text = programRows.Count == 0 ? "No installed programs were found" : $"{programRows.Count} program{(programRows.Count == 1 ? "" : "s")} installed" + (missing > 0 ? $" · {missing} with a missing uninstaller" : "");
            RefreshBackups();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { ProgramsWait.Cancel(); ProgramsSummary.Text = "The installed programs can't be read right now"; }
        finally { programsBusy = false; UpdateUninstallSelected(); }
    }

    private void ApplyProgramsView()
    {
        string search = ProgramsSearch.Text.Trim();
        var shown = search.Length == 0 ? programRows : programRows.Where(row => row.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase) || row.Program.Publisher.Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToList();
        ProgramsList.ItemsSource = SortPrograms(shown).ToList();
        ProgramsEmpty.Visibility = shown.Count == 0 && programRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ProgramsSearch_Changed(object sender, TextChangedEventArgs e) { if (programRows.Count > 0) ApplyProgramsView(); }
    private void ProgramRowChanged(object? sender, PropertyChangedEventArgs e) => UpdateUninstallSelected();

    private void UpdateUninstallSelected()
    {
        int count = programRows.Count(row => row.Checked);
        UninstallSelectedButton.IsEnabled = count > 0 && !uninstallOpen;
        UninstallSelectedButton.Content = count > 1 ? $"Uninstall {count} programs" : "Uninstall selected";
    }

    private void UninstallProgram_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ProgramRow row) OpenUninstall([row.Program]);
    }

    private void UninstallSelected_Click(object sender, RoutedEventArgs e)
    {
        var chosen = programRows.Where(row => row.Checked).Select(row => row.Program).ToList();
        if (chosen.Count > 0) OpenUninstall(chosen);
    }

    // ----- The uninstall popup: Prepare → Uninstaller → Leftovers → Review -----

    private enum UninstallPhase { Prepare, Running, WaitingForPerson, Searching, Review, Removing, Done }
    private UninstallPhase uninstallPhase;
    private bool uninstallOpen;
    private List<InstalledProgram> uninstallQueue = [];
    private LeftoverDepth leftoverDepth = LeftoverDepth.Moderate;
    private readonly List<StepItem> uninstallSteps = [new("Prepare"), new("Uninstaller"), new("Leftovers"), new("Review") { More = false }];
    private List<LeftoverGroupRow> leftoverGroups = [];
    private CancellationTokenSource? uninstallCancellation;
    private TaskCompletionSource<bool>? uninstallContinue;
    private IInputElement? uninstallReturnFocus;
    private string uninstallProgramNames = "";
    internal IReadOnlyList<LeftoverGroupRow> LeftoverGroupRows => leftoverGroups;
    internal bool UninstallPopupOpen => uninstallOpen;
    internal string UninstallStatusText => UninstallText.Text;

    internal void OpenUninstall(IReadOnlyList<InstalledProgram> programs)
    {
        if (uninstallOpen || busy || programs.Count == 0) return;
        uninstallOpen = true;
        uninstallQueue = programs.ToList();
        uninstallProgramNames = programs.Count == 1 ? programs[0].Name : $"{programs.Count} programs";
        leftoverGroups = [];
        UninstallSteps.ItemsSource ??= uninstallSteps;
        bool forced = programs.All(program => program.UninstallerMissing);
        UninstallTitle.Text = programs.Count == 1 ? (forced ? $"Remove what {programs[0].Name} left behind?" : $"Uninstall {programs[0].Name}?") : $"Uninstall {programs.Count} programs?";
        UninstallText.Text = programs.Count == 1
            ? (forced ? $"{programs[0].Name}'s own uninstaller is missing, so Hush only looks for what it left behind. You choose what goes; everything is backed up first."
                      : $"Hush runs {programs[0].Name}'s own uninstaller first (Windows may ask for permission). Then it looks for what it left behind, and you choose what goes. Everything is backed up first.")
            : "Hush runs each program's own uninstaller, one after another (Windows may ask for permission). Then it looks for what they left behind, and you choose what goes. Everything is backed up first.";
        SetDepth(LeftoverDepth.Moderate);
        UninstallDepthPanel.Visibility = Visibility.Visible;
        LeftoverScroll.Visibility = Visibility.Collapsed;
        LeftoverSummary.Summary = null;
        SetUninstallPhase(UninstallPhase.Prepare, forced ? "Find leftovers" : "Uninstall", "Cancel");
        uninstallReturnFocus = Keyboard.FocusedElement;
        AppSurface.IsEnabled = false;
        SetBackdropBlur(7);
        UninstallOverlay.Visibility = Visibility.Visible;
        Motion.OpenPopup(UninstallOverlay);
        UninstallCancelButton.Focus();
        UpdateUninstallSelected();
    }

    private void SetUninstallPhase(UninstallPhase phase, string? action, string? cancel, bool danger = false)
    {
        uninstallPhase = phase;
        if (phase is not (UninstallPhase.Running or UninstallPhase.Searching or UninstallPhase.Removing) && UninstallWait.Visibility == Visibility.Visible) UninstallWait.Cancel();
        int step = phase switch { UninstallPhase.Prepare => 0, UninstallPhase.Running or UninstallPhase.WaitingForPerson => 1, UninstallPhase.Searching => 2, _ => 3 };
        for (int i = 0; i < uninstallSteps.Count; i++) { uninstallSteps[i].Lit = i <= step; uninstallSteps[i].Current = i == step; }
        UninstallActionButton.Visibility = action == null ? Visibility.Collapsed : Visibility.Visible;
        if (action != null) UninstallActionButton.Content = action;
        UninstallActionButton.SetResourceReference(StyleProperty, danger ? "PopupDangerAction" : "PopupAction");   // Phase D popup buttons
        UninstallCancelButton.Visibility = cancel == null ? Visibility.Hidden : Visibility.Visible;
        if (cancel != null) UninstallCancelButton.Content = cancel;
        UninstallActionButton.IsEnabled = phase != UninstallPhase.Review || leftoverGroups.Any(group => group.Rows.Any(row => row.Checked));
    }

    private void SetDepth(LeftoverDepth depth)
    {
        leftoverDepth = depth;
        DepthSafeButton.Tag = depth == LeftoverDepth.Safe ? "On" : "Off";
        DepthModerateButton.Tag = depth == LeftoverDepth.Moderate ? "On" : "Off";
        DepthDeepButton.Tag = depth == LeftoverDepth.Deep ? "On" : "Off";
        UninstallDepthNote.Text = depth switch
        {
            LeftoverDepth.Safe => "Safe: its install folder, folders named exactly like it, its shortcuts and its entry in the programs list.",
            LeftoverDepth.Moderate => "Moderate: also its registry settings, its publisher's folder when nothing else of that publisher is left, and start-up entries pointing at it.",
            _ => "Deep: also folders and settings whose name only matches part of its name. More to read; none of the extra ones are ticked for you."
        };
    }

    private void Depth_Click(object sender, RoutedEventArgs e)
    {
        if (uninstallPhase != UninstallPhase.Prepare) return;
        SetDepth(ReferenceEquals(sender, DepthSafeButton) ? LeftoverDepth.Safe : ReferenceEquals(sender, DepthDeepButton) ? LeftoverDepth.Deep : LeftoverDepth.Moderate);
    }

    private async void UninstallAction_Click(object sender, RoutedEventArgs e)
    {
        switch (uninstallPhase)
        {
            case UninstallPhase.Prepare: await RunUninstallAsync(); break;
            case UninstallPhase.WaitingForPerson: uninstallContinue?.TrySetResult(true); break;
            case UninstallPhase.Review: await RemoveLeftoversAsync(); break;
            case UninstallPhase.Done: await CloseUninstall(); break;
        }
    }

    private async void UninstallCancel_Click(object sender, RoutedEventArgs e)
    {
        if (uninstallPhase is UninstallPhase.Removing) return;
        uninstallCancellation?.Cancel();
        uninstallContinue?.TrySetResult(false);
        await CloseUninstall();
    }

    private async Task RunUninstallAsync()
    {
        using var change = TrackChange("an uninstall");
        UninstallDepthPanel.Visibility = Visibility.Collapsed;
        uninstallCancellation = new CancellationTokenSource();
        var token = uninstallCancellation.Token;
        var found = new List<Leftover>();
        var notes = new List<string>();
        foreach (var program in uninstallQueue)
        {
            if (token.IsCancellationRequested || !uninstallOpen) return;
            bool forced = program.UninstallerMissing;
            if (!forced)
            {
                SetUninstallPhase(UninstallPhase.Running, null, "Cancel");
                UninstallText.Text = $"{program.Name}'s own uninstaller is running. Its window may be behind Hush. Cancel stops Hush waiting; it does not stop that uninstaller.";
                UninstallWait.Begin($"Uninstalling {program.Name}", 60, "Its own uninstaller");
                var run = await Programs.RunUninstallerAsync(program, token);
                if (token.IsCancellationRequested || !uninstallOpen) return;
                if (!run.Started) { notes.Add($"{program.Name}: {run.Problem}"); continue; }
                if (await Task.Run(() => Programs.StillInstalled(program)))
                {
                    // Many uninstallers hand over to a copy of themselves and return at once: let the person say when its window is finished.
                    SetUninstallPhase(UninstallPhase.WaitingForPerson, "Continue", "Cancel");
                    UninstallText.Text = $"{program.Name}'s uninstaller may still be open in its own window. Finish it there, then press Continue.";
                    uninstallContinue = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!await uninstallContinue.Task || !uninstallOpen) return;
                    if (await Task.Run(() => Programs.StillInstalled(program)))
                    {
                        notes.Add($"{program.Name} is still installed (its uninstall may have been cancelled), so Hush did not look for its leftovers.");
                        continue;
                    }
                }
            }
            SetUninstallPhase(UninstallPhase.Searching, null, "Cancel");
            UninstallText.Text = $"Looking for what {program.Name} left behind. Nothing is removed until you choose.";
            UninstallWait.Begin("Looking for leftovers", 8, "Files, folders, settings and start-up entries");
            var depth = leftoverDepth;
            var places = LeftoverPlacesFactory();
            try
            {
                found.AddRange(await Task.Run(() =>
                {
                    var remaining = Programs.List().Where(other => !other.Id.Equals(program.Id, StringComparison.OrdinalIgnoreCase)).ToList();
                    return new LeftoverFinder(places).Find(program, depth, remaining, uninstallEntryLeft: forced && Programs.StillInstalled(program));
                }, token));
            }
            catch (OperationCanceledException) { return; }
        }
        if (!uninstallOpen) return;
        var distinct = found.GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToList();
        string note = notes.Count > 0 ? "\n\n" + string.Join("\n", notes) : "";
        _ = RefreshProgramsAsync();
        if (distinct.Count == 0)
        {
            UninstallText.Text = (uninstallQueue.Count == notes.Count ? "Nothing was uninstalled." : $"{uninstallProgramNames} left nothing behind that Hush can find.") + note;
            SetUninstallPhase(UninstallPhase.Done, "Done", null);
            return;
        }
        bool elevated = ToolsElevated;
        leftoverGroups = distinct.GroupBy(item => item.Group).OrderBy(group => group.Key == "Files and folders" ? 0 : group.Key == "Registry keys" ? 1 : 2)
            .Select(group => new LeftoverGroupRow(group.Key, group, elevated, LeftoverSelectionChanged)).ToList();
        LeftoverGroups.ItemsSource = leftoverGroups;
        LeftoverScroll.Visibility = Visibility.Visible;
        LeftoverSummary.Summary = LeftoverSummaryOf(leftoverGroups.SelectMany(group => group.Rows).ToList());
        long bytes = distinct.Sum(item => item.Bytes);
        UninstallText.Text = $"Found {distinct.Count} item{(distinct.Count == 1 ? "" : "s")}" + (bytes > 0 ? $" ({InstalledProgram.FormatBytes(bytes)})" : "") + ". Only clear matches are ticked; read the rest before you tick them. Everything is backed up before it is removed." + note;
        SetUninstallPhase(UninstallPhase.Review, "Remove selected", "Keep them", danger: true);
    }

    private void LeftoverSelectionChanged()
    {
        if (uninstallPhase == UninstallPhase.Review) UninstallActionButton.IsEnabled = leftoverGroups.Any(group => group.Rows.Any(row => row.Checked));
    }

    private async Task RemoveLeftoversAsync()
    {
        var chosen = leftoverGroups.SelectMany(group => group.Rows).Where(row => row.Checked).Select(row => row.Item).ToList();
        if (chosen.Count == 0) return;
        using var change = TrackChange("removing what a program left behind");
        SetUninstallPhase(UninstallPhase.Removing, null, null);
        LeftoverScroll.IsEnabled = false;
        UninstallText.Text = $"Removing {chosen.Count} item{(chosen.Count == 1 ? "" : "s")}. A backup is made first.";
        UninstallWait.Begin("Removing what you chose", Math.Clamp(chosen.Count * 0.3, 3, 60), "Backing up", "Removing");
        UninstallWait.MustFinish("Removing must finish once it has started, so the backup always matches what was removed.");
        string name = uninstallProgramNames;
        LeftoverReport report;
        try { var remover = Remover(); report = await Task.Run(() => remover.Remove(name, chosen)); await UninstallWait.FinishAsync(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { UninstallWait.Cancel(); report = new(0, 0, chosen.Count, 0, null, [ex.Message]); }
        LeftoverScroll.IsEnabled = true;
        LeftoverScroll.Visibility = Visibility.Collapsed;
        LeftoverSummary.Summary = null;
        UninstallText.Text = report.Text + (report.Problems.Count > 0 ? "\n\n" + string.Join("\n", report.Problems.Take(4)) + (report.Problems.Count > 4 ? $"\n…and {report.Problems.Count - 4} more (see Logs\\uninstall.jsonl)." : "") : "");
        ProgramsStatus.Text = report.Text; ProgramsStatus.Visibility = Visibility.Visible;
        SetUninstallPhase(UninstallPhase.Done, "Done", null);
        RefreshBackups();
    }

    internal async Task CloseUninstall()
    {
        if (!uninstallOpen) return;
        uninstallOpen = false;
        UninstallOverlay.IsEnabled = false;
        SetBackdropBlur(0);
        await Motion.FadeOut(UninstallOverlay);
        UninstallOverlay.Visibility = Visibility.Collapsed;
        UninstallOverlay.IsEnabled = true;
        AppSurface.IsEnabled = true;
        LeftoverGroups.ItemsSource = null;
        LeftoverSummary.Summary = null;
        if (uninstallReturnFocus != null) Keyboard.Focus(uninstallReturnFocus);
        foreach (var row in programRows) row.Checked = false;
        UpdateUninstallSelected();
    }

    // Test seam: drive the popup without clicking.
    internal Task PressUninstallAction() { UninstallAction_Click(this, new RoutedEventArgs()); return Task.CompletedTask; }

    // ----- Backups of removed leftovers -----

    private void RefreshBackups()
    {
        IReadOnlyList<LeftoverBackup> backups;
        try { backups = Remover().Backups(); } catch (IOException) { backups = []; }
        BackupsList.ItemsSource = backups.Select(backup => new BackupRow(backup)).ToList();
        BackupsCount.Text = $" · {backups.Count}";
        BackupsPanel.Visibility = backups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RestoreBackup_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not BackupRow row) return;
        if (!await AskConsent($"Restore what was removed from {row.Name}?", "Hush puts the backed-up files, registry settings and start-up entries back where they were. Files that exist again are left as they are. The program itself is not reinstalled.", "Restore", "Cancel")) return;
        LeftoverReport report;
        ProgramsStatus.Visibility = Visibility.Collapsed;
        ProgramsWait.Begin($"Restoring what was removed from {row.Name}", 8, "Files, registry settings and start-up entries");
        ProgramsWait.MustFinish("Putting things back must finish once it has started, so nothing is left half-restored.");
        try { var remover = Remover(); report = await Task.Run(() => remover.Restore(row.Backup.Folder)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { report = new(0, 0, 1, 0, null, [ex.Message]); }
        if (report.Failed == 0) await ProgramsWait.FinishAsync(); else ProgramsWait.Cancel();
        ProgramsStatus.Text = report.Failed == 0 ? $"Restored {report.Removed} item{(report.Removed == 1 ? "" : "s")} for {row.Name}." : $"Restored {report.Removed}; {report.Failed} could not be restored: {string.Join("; ", report.Problems.Take(2))}";
        ProgramsStatus.Visibility = Visibility.Visible;
        RefreshBackups();
    }

    private async void DeleteBackup_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not BackupRow row) return;
        if (!await AskConsent($"Delete the backup of {row.Name}?", "After this, what was removed cannot be restored any more.", "Delete backup", "Keep it")) return;
        try { Remover().DeleteBackup(row.Backup.Folder); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ProgramsStatus.Text = ex.Message; ProgramsStatus.Visibility = Visibility.Visible; }
        RefreshBackups();
    }

    // ----- Store apps -----
    // Round 2 (owner's pick A, December 14, 2026: "A with safe to remove text without background and borders"): three short boxes say what Remove, Reset and
    // Close do; the apps are grouped by what you would do (extras you can remove, apps you may want to keep, apps to leave alone), each group under a plain
    // text label; each row has its own plain buttons. Nothing is ticked for the person; the Sort menu and the search still work inside the groups.

    private IStoreAppSystem? storeApps;
    private IStoreAppSystem StoreApps => storeApps ??= StoreAppSystemFactory();
    private bool storeBusy;
    private CancellationTokenSource? storeCancellation;
    internal IReadOnlyList<StoreAppRow> StoreAppRows { get; private set; } = [];

    private void StoreApps_Expanded(object sender, RoutedEventArgs e) { if (ReferenceEquals(e.OriginalSource, sender) && StoreAppRows.Count == 0) _ = RefreshStoreAppsAsync(); }
    private void RefreshStoreApps_Click(object sender, RoutedEventArgs e) => _ = RefreshStoreAppsAsync();

    private void StoreAppsSearch_Changed(object sender, TextChangedEventArgs e) => ApplyStoreView();

    private string storeSort = "size";
    internal string StoreSort => storeSort;

    private void StoreAppsSort_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string sort || sort == storeSort) return;
        storeSort = sort;
        ApplyStoreView();
        Motion.Reveal(StoreAppsList);
    }

    private static readonly (StoreGroup Group, string Title, string Why)[] StoreGroups =
    [
        (StoreGroup.Extra, "You can remove these", "Extras that came with Windows."),
        (StoreGroup.Keep, "You may want to keep these", "Remove only what you no longer use."),
        (StoreGroup.Leave, "Leave these alone", "Hush never removes them."),
    ];

    // One flat list: each group's plain label, then its apps in the chosen order (the visible-rows panel builds only what is on screen).
    private void ApplyStoreView()
    {
        var buttons = new[] { StoreSortSizeButton, StoreSortNameButton, StoreSortDateButton };
        foreach (var button in buttons) button.SetResourceReference(ForegroundProperty, (string)button.Tag == storeSort ? "TealTextBrush" : "MutedBrush");
        foreach (var button in buttons) if ((string)button.Tag != storeSort) SegmentPanel.SetIsSelected(button, false);
        foreach (var button in buttons) if ((string)button.Tag == storeSort) SegmentPanel.SetIsSelected(button, true);
        if (StoreAppRows.Count == 0) { StoreAppsList.ItemsSource = null; StoreAppsEmpty.Visibility = Visibility.Collapsed; StoreLegend.Visibility = Visibility.Collapsed; return; }
        string text = StoreAppsSearch.Text.Trim();
        var shown = StoreAppRows.Where(app => text.Length == 0 || app.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || app.Detail.Contains(text, StringComparison.OrdinalIgnoreCase));
        shown = storeSort switch
        {
            "size" => shown.OrderByDescending(app => app.Bytes).ThenBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase),
            "date" => shown.OrderByDescending(app => app.InstalledSort).ThenBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => shown.OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase),
        };
        var items = new List<object>();
        foreach (var (group, title, why) in StoreGroups)
        {
            var members = shown.Where(app => app.Group == group).ToList();
            if (members.Count == 0) continue;
            items.Add(new StoreGroupHead(group, title, members.Count, why));
            items.AddRange(members);
        }
        StoreAppsList.ItemsSource = items;
        StoreAppsEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        StoreLegend.Visibility = Visibility.Visible;
    }

    private void ShredderMode_Click(object sender, RoutedEventArgs e)
    {
        bool wipe = ReferenceEquals(sender, ShredModeWipeButton);
        ShredModeFilesButton.Tag = wipe ? "Off" : "On";
        ShredModeWipeButton.Tag = wipe ? "On" : "Off";
        SegmentPanel.SetIsSelected(ShredModeFilesButton, !wipe);   // the Show menu's tick and its line (Phase 11)
        SegmentPanel.SetIsSelected(ShredModeWipeButton, wipe);
        ShredFilesPanel.Visibility = wipe ? Visibility.Collapsed : Visibility.Visible;
        WipeSpacePanel.Visibility = wipe ? Visibility.Visible : Visibility.Collapsed;
    }

    internal async Task RefreshStoreAppsAsync()
    {
        if (storeBusy) return;
        storeBusy = true;
        storeCancellation?.Dispose();
        storeCancellation = new CancellationTokenSource();
        var token = storeCancellation.Token;
        try
        {
            StoreWait.Begin("Reading your Store apps", 6, "Apps installed from the Store, with their size", "Which ones are running now");
            StoreWait.AllowCancel(() => storeCancellation?.Cancel());
            var (apps, running) = await Task.Run(() =>
            {
                var list = StoreApps.List();
                token.ThrowIfCancellationRequested();
                return (list, StoreApps.RunningNow(list));
            }, token);
            if (token.IsCancellationRequested) { StoreWait.Cancel(); StoreAppsSummary.Text = "Reading cancelled"; return; }
            _ = StoreWait.FinishAsync();
            var rows = apps.Select(app => new StoreAppRow(app) { Running = running.Contains(app.FullName) }).ToList();
            StoreAppRows = rows;
            StoreSortBar.Visibility = rows.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            ApplyStoreView();
            long total = rows.Sum(row => row.Bytes);
            StoreAppsSummary.Text = rows.Count == 0 ? "No Store apps you can remove were found"
                : $"{rows.Count} Store app{(rows.Count == 1 ? "" : "s")}" + (total > 0 ? " · " + InstalledProgram.FormatBytes(total) : "");
            FillIcons(rows, row => ProgramIcons.Get(row.App.Logo), (row, icon) => row.Icon = icon);
        }
        catch (OperationCanceledException) { StoreWait.Cancel(); StoreAppsSummary.Text = "Reading cancelled"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        { StoreWait.Cancel(); StoreAppsSummary.Text = "The Store apps can't be read right now"; }
        finally
        {
            storeBusy = false;
            storeCancellation?.Dispose(); storeCancellation = null;
        }
    }

    // The row's own buttons (round 2). A Leave alone app has no Remove or Reset; the methods refuse it as well.
    private void StoreRemove_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is StoreAppRow { Locked: false } row) _ = UninstallStoreAppAsync(row); }
    private void StoreReset_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is StoreAppRow { Locked: false } row) _ = ResetStoreAppAsync(row); }
    private void StoreClose_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is StoreAppRow row) _ = CloseStoreAppAsync(row); }
    private void StoreRemoveAll_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is StoreGroupHead { Group: StoreGroup.Extra }) _ = RemoveStoreExtrasAsync(); }

    internal async Task UninstallStoreAppAsync(StoreAppRow row)
    {
        if (storeBusy || row.Locked) return;
        if (!await AskConsent($"Remove {row.Name}?", $"{row.Name} is removed for your account, with its data. You can get it back from Windows' own Store any time.", "Remove", "Keep it")) return;
        await StoreAction(row, "Removed", () => StoreApps.UninstallAsync(row.App), refresh: true, working: ($"Removing {row.Name}", "Windows removes the app and its data"));
    }

    internal async Task ResetStoreAppAsync(StoreAppRow row)
    {
        if (storeBusy || row.Locked) return;
        if (!await AskConsent($"Reset {row.Name}?", $"{row.Name} goes back to how it was when you installed it. Its settings, sign-ins and data are cleared; the app stays installed.", "Reset", "Not now")) return;
        await StoreAction(row, "Reset", () => StoreApps.ResetAsync(row.App), refresh: false, working: ($"Resetting {row.Name}", "Windows clears the app's settings and data"));
    }

    internal async Task CloseStoreAppAsync(StoreAppRow row)
    {
        if (storeBusy) return;
        if (!await AskConsent($"Close {row.Name}?", $"{row.Name} is closed at once. Anything you have not saved in it is lost.", "Close", "Not now")) return;
        await StoreAction(row, "Closed", () => Task.Run(() => StoreApps.End(row.App)), refresh: false);
    }

    // Remove all extras (the "You can remove these" group): one question that lists them, then one app at a time. Each removal is one Windows step that must
    // finish, so Cancel stops after the app being removed now; the result says how many were removed before the stop.
    internal async Task RemoveStoreExtrasAsync()
    {
        if (storeBusy) return;
        var extras = StoreAppRows.Where(row => row.Group == StoreGroup.Extra && !row.Locked).ToList();
        if (extras.Count == 0) return;
        if (!await AskConsent($"Remove {extras.Count} apps?", string.Join(", ", extras.Select(row => row.Name)) + ". Each is removed for your account, with its data. You can get each one back from Windows' own Store.",
            $"Remove {extras.Count}", "Keep them")) return;
        storeBusy = true;
        StoreAppsStatus.Visibility = Visibility.Collapsed;
        using var stop = new CancellationTokenSource();
        StoreWait.Begin($"Removing {extras.Count} apps", 10.0 * extras.Count, extras.Select(row => row.Name).ToArray());
        StoreWait.AllowCancel(stop.Cancel, "Stop after this app");
        StoreWait.BringIntoView();
        var problems = new List<string>();
        int removed = 0, index = 0;
        try
        {
            foreach (var row in extras)
            {
                if (stop.IsCancellationRequested) break;
                StoreWait.Now(index, "Windows removes the app and its data");
                string? problem = await StoreApps.UninstallAsync(row.App);
                if (problem == null) { removed++; StoreWait.Done(index, "Removed"); }
                else { problems.Add($"{row.Name}: {problem}"); StoreWait.Done(index, "Not removed"); }
                index++;
            }
        }
        finally { storeBusy = false; }
        bool stopped = stop.IsCancellationRequested && index < extras.Count;
        if (stopped) StoreWait.Cancel(); else await StoreWait.FinishAsync();
        StoreAppsStatus.Text = (stopped ? $"Stopped. {removed} of {extras.Count} apps were removed before the stop." : $"Removed {removed} of {extras.Count} apps.")
            + (problems.Count > 0 ? " " + string.Join(" ", problems) : "");
        StoreAppsStatus.Visibility = Visibility.Visible;
        await RefreshStoreAppsAsync();
    }

    // Remove and Reset are one Windows operation each: they show the shared steps and must finish (Phase 4A). Close is immediate and shows none.
    private async Task StoreAction(StoreAppRow row, string done, Func<Task<string?>> action, bool refresh, (string Title, string Step)? working = null)
    {
        storeBusy = true;
        if (working is var (title, step))
        {
            StoreAppsStatus.Visibility = Visibility.Collapsed;
            StoreWait.Begin(title, 10, step);
            StoreWait.MustFinish("Windows does this in one step, so it must finish once it has started.");
            StoreWait.BringIntoView();
        }
        string? problem;
        try { problem = await action(); } finally { storeBusy = false; }
        if (working != null) { if (problem == null) await StoreWait.FinishAsync(); else StoreWait.Cancel(); }
        StoreAppsStatus.Text = problem == null ? $"{done} {row.Name}." : $"{row.Name}: {problem}";
        StoreAppsStatus.Visibility = Visibility.Visible;
        if (problem == null && done == "Closed") row.Running = false;
        if (refresh && problem == null) await RefreshStoreAppsAsync();
    }

    // ----- Browser extensions -----

    internal IReadOnlyList<ExtensionRow> ExtensionRows { get; private set; } = [];
    private bool extensionsBusy;
    private List<TweaksTab> extensionTabs = [];
    private string openExtensionTab = "";
    internal IReadOnlyList<TweaksTab> ExtensionTabs => extensionTabs;
    internal string OpenExtensionTab => openExtensionTab;

    internal void ShowExtensionTab(string browser)
    {
        if (!extensionTabs.Any(tab => tab.Key == browser)) return;
        openExtensionTab = browser;
        ApplyExtensionView();
    }

    private void ExtensionTab_Select(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is TweaksTab tab && tab.Key != openExtensionTab) { ShowExtensionTab(tab.Key); Motion.Reveal(ExtensionsList); }
    }

    // The open browser's extensions; headings (its profiles, or a long list split by the shared rule) only when there is more than one.
    private void ApplyExtensionView()
    {
        if (ExtensionsList.ItemsSource is not ListCollectionView view) return;
        foreach (var tab in extensionTabs) tab.Open = tab.Key == openExtensionTab;
        bool Shown(ExtensionRow row) => extensionTabs.Count <= 1 || row.Extension.Browser == openExtensionTab;
        bool grouped = ExtensionRows.Where(Shown).Select(row => row.Topic).Where(topic => topic.Length > 0).Distinct().Count() > 1;
        using (view.DeferRefresh())
        {
            view.Filter = row => row is ExtensionRow extension && Shown(extension);
            view.GroupDescriptions.Clear();
            if (grouped) view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ToolRow.Topic)));
        }
    }
    private void Extensions_Expanded(object sender, RoutedEventArgs e) { if (ReferenceEquals(e.OriginalSource, sender) && ExtensionRows.Count == 0) _ = RefreshExtensionsAsync(); }
    private void RefreshExtensions_Click(object sender, RoutedEventArgs e) => _ = RefreshExtensionsAsync();

    internal async Task RefreshExtensionsAsync()
    {
        if (extensionsBusy) return;
        extensionsBusy = true;
        try
        {
            var roots = BrowserRootsFactory();
            ExtensionsWait.Begin("Reading your browser extensions", 4, "Every browser and profile on this PC");
            var found = await Task.Run(() => new BrowserExtensionFinder(roots).List());
            _ = ExtensionsWait.FinishAsync();
            var rows = found.Select(extension => new ExtensionRow(extension)).ToList();
            var names = ListGrouping.Names(rows, row => row.Extension.Browser + " extensions", row => row.Extension.Profile, flatLimit: 0, foldSingles: false);
            for (int i = 0; i < rows.Count; i++) rows[i].Topic = names[i];
            ExtensionRows = rows;
            // One icon tab per browser (owner, November 20, 2026: the Software Updates layout), in the order the browsers were found.
            extensionTabs = rows.Select(row => row.Extension.Browser).Distinct()
                .Select(browser => new TweaksTab(browser, browser) { IconGeometry = UpdateIcons.Of(ProgramKinds.Browsers), CountIsWaiting = false,
                    Count = rows.Count(row => row.Extension.Browser == browser).ToString(System.Globalization.CultureInfo.CurrentCulture) }).ToList();
            ExtensionBrowserTabs.ItemsSource = extensionTabs;
            ExtensionTabsBar.Visibility = extensionTabs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (!extensionTabs.Any(tab => tab.Key == openExtensionTab)) openExtensionTab = extensionTabs.FirstOrDefault()?.Key ?? "";
            ExtensionsList.ItemsSource = new ListCollectionView(rows);
            ExtensionsSummaryCard.Summary = rows.Count > 0 ? ExtensionSummaryOf(rows) : null;
            ApplyExtensionView();
            FillIcons(rows, row => ProgramIcons.Get(row.Extension.IconSpec), (row, icon) => row.Icon = icon);
            ExtensionsSummary.Text = rows.Count == 0 ? "No browser extensions were found" : $"{rows.Count} extension{(rows.Count == 1 ? "" : "s")} in {rows.Select(row => row.Extension.Browser).Distinct().Count()} browser{(rows.Select(row => row.Extension.Browser).Distinct().Count() == 1 ? "" : "s")}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ExtensionsWait.Cancel(); ExtensionsSummary.Text = "The browser extensions can't be read right now"; }
        finally { extensionsBusy = false; }
    }

    private async void RemoveExtension_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ExtensionRow row) return;
        var extension = row.Extension;
        if (extension.Chromium)
        {
            // The browser's own page removes it for good (its settings are signed, so files removed behind its back can come back).
            var root = BrowserRootsFactory().FirstOrDefault(r => r.Browser == extension.Browser);
            if (root?.Exe is not { } exe) { ShowExtensionsStatus($"Hush could not find {extension.Browser}'s program. Open its Extensions page and remove {row.Name} there."); return; }
            string scheme = extension.Browser switch { "Edge" => "edge", "Brave" => "brave", "Vivaldi" => "vivaldi", "Opera" => "opera", _ => "chrome" };
            string profile = Path.GetFileName(extension.ProfilePath);
            ProgramStarter(exe, (extension.ProfilePath == root.Folder ? "" : $"--profile-directory=\"{profile}\" ") + $"{scheme}://extensions/?id={extension.Id}");
            ShowExtensionsStatus($"{extension.Browser} opened at {row.Name}. Press Remove there, then Refresh here.");
            return;
        }
        if (!await AskConsent($"Remove {row.Name} from {extension.Browser}?", $"Hush keeps a copy of its file, then removes it. {extension.Browser} forgets it the next time it starts. {extension.Browser} must be closed.", "Remove", "Cancel")) return;
        string backups = Path.Combine(toolsDataFolder, "Extension backups");
        string? problem = await Task.Run(() => BrowserExtensionFinder.Remove(extension, backups, BrowserIsRunning));
        ShowExtensionsStatus(problem == null ? $"Removed {row.Name} from {extension.Browser} (a copy is kept in Hush's Extension backups folder)." : $"{row.Name}: {problem}");
        if (problem == null) await RefreshExtensionsAsync();
    }

    private void ShowExtensionsStatus(string text) { ExtensionsStatus.Text = text; ExtensionsStatus.Visibility = Visibility.Visible; }

    // ----- Shredder -----

    private void Shredder_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        ShredList.ItemsSource ??= shredItems;
        WipeDrivesList.ItemsSource ??= WipeDrivesFactory();
    }

    internal void AddToShredList(IEnumerable<string> paths)
    {
        foreach (string path in paths) if (!shredItems.Contains(path, StringComparer.OrdinalIgnoreCase)) shredItems.Add(path);
        ShredButton.IsEnabled = shredItems.Count > 0 && shredCancellation == null;
    }

    private void ShredAddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Choose files to shred" };
        if (dialog.ShowDialog(this) == true) AddToShredList(dialog.FileNames);
    }

    private void ShredAddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Multiselect = true, Title = "Choose folders to shred" };
        if (dialog.ShowDialog(this) == true) AddToShredList(dialog.FolderNames);
    }

    private void ShredRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string path) shredItems.Remove(path);
        ShredButton.IsEnabled = shredItems.Count > 0 && shredCancellation == null;
    }

    private async void Shred_Click(object sender, RoutedEventArgs e)
    {
        if (shredItems.Count == 0 || shredCancellation != null) return;
        var paths = shredItems.ToList();
        if (!await AskConsent($"Shred {paths.Count} item{(paths.Count == 1 ? "" : "s")}?", "Every file on the list (and in the folders on it) is overwritten and deleted. This cannot be undone: there is no backup and no Recycle Bin. On SSDs and USB sticks the drive may still keep old copies that no program can reach.", "Shred", "Cancel")) return;
        var never = ShredNeverFactory();
        await RunShredWork("Shredding", token => { var report = Shredder.Shred(paths, never, ShredProgress(), token); return $"Shredded {report.Files} file{(report.Files == 1 ? "" : "s")} ({InstalledProgram.FormatBytes(report.Bytes)})" + (report.Problems.Count > 0 ? $". {report.Problems.Count} left alone: " + string.Join("; ", report.Problems.Take(2)) : "."); });
        shredItems.Clear();
        ShredButton.IsEnabled = false;
    }

    private async void WipeDrive_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not WipeDrive drive || shredCancellation != null) return;
        if (!await AskConsent($"Wipe the free space of {drive.Root.TrimEnd('\\')}?", "Hush fills the drive's free space with zeros for a moment, then deletes that file again. Your files are not touched. It can take a long time, and while it runs the drive is full, so other programs may not be able to save. You can stop it at any time.", "Wipe free space", "Cancel")) return;
        string folder = WipeFolderFor(drive.Root);
        bool created = !Directory.Exists(folder);
        long? limit = WipeLimitForTests;
        await RunShredWork("Wiping free space", token =>
        {
            long written = Shredder.WipeFreeSpace(folder, ShredProgress(), token, limit);
            if (created) try { Directory.Delete(folder); } catch (IOException) { }
            return $"Overwrote {InstalledProgram.FormatBytes(written)} of free space on {drive.Root.TrimEnd('\\')}.";
        });
    }

    private IProgress<double> ShredProgress()
    {
        double last = -1;
        return new Progress<double>(value => { if (value - last < 0.01 && value < 1) return; last = value; ShredWait.Now(0, $"{value:P0} done"); });
    }

    private string shredWorkName = "";
    private async Task RunShredWork(string name, Func<CancellationToken, string> work)
    {
        using var change = TrackChange(name.ToLowerInvariant());
        shredWorkName = name;
        shredCancellation = new CancellationTokenSource();
        var token = shredCancellation.Token;
        ShredButton.IsEnabled = false;
        ShredStatus.Visibility = Visibility.Collapsed;
        // Safe to stop between files and between written blocks (Phase 4A): what was done stays done, the rest is left as it was.
        ShredWait.Begin(name, 20, name == "Shredding" ? "Overwriting and deleting each file" : "Filling the free space, then removing the fill");
        ShredWait.AllowCancel(() => shredCancellation?.Cancel());
        string result;
        try { result = await Task.Run(() => work(token)); if (token.IsCancellationRequested) result = "Stopped. " + result + " The rest was left as it was."; }
        catch (OperationCanceledException) { result = "Stopped. What was already done stays done; the rest was left as it was."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { result = ex.Message; }
        if (token.IsCancellationRequested) ShredWait.Cancel(); else await ShredWait.FinishAsync();
        shredCancellation = null;
        ShredStatus.Text = result; ShredStatus.Visibility = Visibility.Visible;
        ShredButton.IsEnabled = shredItems.Count > 0;
    }
}
