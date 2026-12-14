using System.Collections.ObjectModel;
using System.IO;
using System.Windows;

namespace Hush;

// One file in the duplicate/large list. In a duplicate set it can never be ticked when every other copy already is (one copy always stays).
internal sealed class FoundFileRow(FoundFile file, List<FoundFileRow>? set) : ToolRow
{
    internal FoundFile File { get; } = file;
    internal List<FoundFileRow>? Set { get; } = set;
    public override string Name => File.Path;
    public override string Detail => InstalledProgram.FormatBytes(File.Bytes) + " · changed " + File.Modified.ToString("d MMM yyyy", System.Globalization.CultureInfo.CurrentCulture);
    private bool isChecked;
    public bool Checked
    {
        get => isChecked;
        set
        {
            if (isChecked == value) return;
            if (value && Set != null && Set.Count(row => row.isChecked) >= Set.Count - 1) { Changed(nameof(Checked)); return; } // the last copy stays
            isChecked = value; Changed(nameof(Checked));
        }
    }
}

internal sealed record DiskDrive(string Root, string Label, long TotalBytes = 0, long FreeBytes = 0)
{
    public string CheckName => "Check drive " + Root.TrimEnd('\\');
}

// One place to look in (Duplicate and large files): a usual folder or one the person added; ticked = searched.
internal sealed class PlaceChip(string name, string path) : System.ComponentModel.INotifyPropertyChanged
{
    public string Name { get; } = name;
    public string Path { get; } = path;
    private bool isChecked;
    public bool Checked { get => isChecked; set { if (isChecked == value) return; isChecked = value; PropertyChanged?.Invoke(this, new(nameof(Checked))); } }
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

// One fact in a drive's Details (round 2, owner's pick A): a label, its value and, where the word needs it, a "?" with the plain meaning.
internal sealed record DiskFact(string Label, string Value, string Help = "")
{
    public Visibility HelpVisible => Help.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
}

// One drive card of Disk check (round 2, owner's pick A, December 14, 2026: "per drive one ring, one badge, one line; everything else behind Details; each
// result said once"). The ring shows how full the drive is, in the colour of its health; the badge is what the drive reports about itself; the line is the
// one thing to do. Details holds the few numbers and the read-only file check of this drive.
internal sealed class DiskDriveRow(DiskDrive drive) : System.ComponentModel.INotifyPropertyChanged
{
    internal DiskDrive Drive { get; } = drive;
    public string Name => Drive.Label;
    public string CheckName => Drive.CheckName;
    public string DetailsName => "Details of " + Drive.Label;
    private double Used => Drive.TotalBytes > 0 ? 100.0 * (Drive.TotalBytes - Drive.FreeBytes) / Drive.TotalBytes : 0;
    public System.Windows.Media.Geometry UsedRing => ProgressRing.Create(Used);
    public string UsedText => Drive.TotalBytes > 0 ? $"{Used:0}%" : "—";
    public string RingName => Drive.TotalBytes > 0 ? $"{Used:0} percent used" : "Size not known";

    private DriveHealth? health;
    internal DriveHealth? Health { get => health; set { health = value; foreach (string name in new[] { nameof(Kind), nameof(Word), nameof(Tone), nameof(Line), nameof(Facts), nameof(FactsNote), nameof(FactsNoteVisible) }) Changed(name); } }
    private (string Word, BadgeTone Tone, string Advice) Said => DiskHealthWords.Of(health?.Health ?? "");
    public string Kind => string.Join(" · ", new[] { health?.Media is { Length: > 0 } media && !media.Equals("Unspecified", StringComparison.OrdinalIgnoreCase) ? media : "Drive",
        Drive.TotalBytes > 0 ? InstalledProgram.FormatBytes(Drive.TotalBytes) : "" }.Where(part => part.Length > 0));
    public string Word => Said.Word;
    public BadgeTone Tone => Said.Tone;
    // The one line: what the drive's own report asks for, unless its file check has something newer to say.
    public string Line => file switch
    {
        "errors" => "Its files need a repair. Open Details.",
        "booked" => "Windows repairs it at the next restart.",
        _ => Said.Advice,
    };

    public IReadOnlyList<DiskFact> Facts
    {
        get
        {
            var facts = new List<DiskFact>();
            if (health?.Temperature is int t and > 0) facts.Add(new("Temperature", $"{t} °C"));
            if (health?.Wear is int w) facts.Add(new("Wear used", $"{w} %", "How much of its writing life the drive has used. Most drives last many years."));
            if (health?.Hours is long h and > 0) facts.Add(new("Hours on", $"{h:N0}", "How long the drive has been running in total."));
            if (health?.ReadErrors is long e) facts.Add(new("Read errors", e == 0 ? "None" : $"{e:N0}", "Places the drive could not read back. A number that keeps growing is a warning."));
            facts.Add(new("Type", health?.Media is { Length: > 0 } media && !media.Equals("Unspecified", StringComparison.OrdinalIgnoreCase) ? media : "Not reported"));
            facts.Add(new("Free", Drive.TotalBytes > 0 ? InstalledProgram.FormatBytes(Drive.FreeBytes) : "Not known"));
            return facts;
        }
    }
    public string FactsNote => health is null ? "Windows does not report this drive's health." : health.HasNumbers ? "" : "Temperature, wear and errors show in administrator mode.";
    public Visibility FactsNoteVisible => FactsNote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    // The file check of this drive: "" (not run), checking, clean, errors, booked, failed (did not run; FileText says why), stopped.
    private string file = "", fileText = "File check: not run yet.";
    public string File { get => file; set { file = value; foreach (string name in new[] { nameof(File), nameof(Line), nameof(FileBadge), nameof(FileTone), nameof(FileBadgeVisible), nameof(FileTextVisible), nameof(CheckVisible), nameof(RepairVisible), nameof(CanCheck) }) Changed(name); } }
    public string FileText { get => fileText; set { fileText = value; Changed(nameof(FileText)); Changed(nameof(FileTextVisible)); } }
    public string FileBadge => file switch { "clean" => "No file errors", "errors" => "File errors found", _ => "" };
    public BadgeTone FileTone => file == "errors" ? BadgeTone.Check : BadgeTone.Good;
    public Visibility FileBadgeVisible => FileBadge.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FileTextVisible => file is "clean" or "checking" || file == "errors" && fileText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility CheckVisible => file is "" or "failed" or "stopped" or "clean" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RepairVisible => file == "errors" ? Visibility.Visible : Visibility.Collapsed;

    private bool selected, busy;
    public bool Selected { get => selected; set { selected = value; Changed(nameof(Selected)); } }
    internal bool Busy { get => busy; set { busy = value; Changed(nameof(CanCheck)); } }
    public bool CanCheck => !busy && file != "checking";
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string property) => PropertyChanged?.Invoke(this, new(property));
}
// Tools > Duplicate and large files, Disk check, Registry size (owner, November 19, 2026; Pro only). Software Updates lives in MainWindow.SoftwareUpdates.cs.
// Tools > Software updates, Duplicate and large files, Disk check, Registry size (owner, November 19, 2026; Pro only).
public partial class MainWindow
{
    internal static Func<IDiskCheck> DiskCheckFactory = () => new WindowsDiskCheck();
    internal static Func<string, IRegistryCompactor> RegistryCompactorFactory = folder => new RegistryCompactor(folder);
    internal static Func<string, bool>? RecycleForTests;
    internal static Func<IReadOnlyList<DiskDrive>> DiskDrivesFactory = () => DriveInfo.GetDrives().Where(drive => drive.IsReady && drive.DriveType == DriveType.Fixed)
        .Select(drive => new DiskDrive(drive.RootDirectory.FullName, $"{(drive.VolumeLabel.Length > 0 ? drive.VolumeLabel : "Local disk")} ({drive.RootDirectory.FullName.TrimEnd('\\')})", drive.TotalSize, drive.AvailableFreeSpace)).ToList();

    // ----- Duplicate and large files -----

    private readonly ObservableCollection<string> duplicateFolders = [];
    private List<FoundFileRow> foundRows = [];
    private CancellationTokenSource? duplicateCancellation;
    internal IReadOnlyList<FoundFileRow> FoundFileRows => foundRows;
    internal static long DuplicateMinimumBytes = FileFinder.DefaultMinimumDuplicate, LargeFileBytes = FileFinder.DefaultLargeFile;

    // Owner, November 20, 2026 (mockup 5A, "pages look empty and not understood"): a friendly start: what it does in one line, the usual places as one-click
    // chips (Downloads and Desktop ticked to begin with: searching only reads), any other folder as its own chip, and "Find in N places".
    internal static Func<IReadOnlyList<(string Name, string Path, bool Ticked)>> DuplicatePlacesFactory = () =>
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var places = new List<(string, string, bool)>
        {
            ("Downloads", Path.Combine(home, "Downloads"), true), ("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), true),
            ("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), false), ("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), false),
            ("Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), false), ("Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), false),
        };
        return places.Where(place => place.Item2.Length > 0 && Directory.Exists(place.Item2)).ToList();
    };
    private readonly ObservableCollection<PlaceChip> placeChips = [];
    internal IReadOnlyList<PlaceChip> PlaceChips => placeChips;

    private void Duplicates_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender) || placeChips.Count > 0) return;
        DuplicateFoldersList.ItemsSource = placeChips;
        foreach (var (name, path, ticked) in DuplicatePlacesFactory()) AddPlaceChip(name, path, ticked);
        RefreshDuplicateStart();
    }

    private void AddPlaceChip(string name, string path, bool ticked)
    {
        var existing = placeChips.FirstOrDefault(chip => chip.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (existing != null) { existing.Checked = existing.Checked || ticked; return; }
        var chip = new PlaceChip(name, path) { Checked = ticked };
        chip.PropertyChanged += (_, _) => { SyncDuplicateFolders(); RefreshDuplicateStart(); };
        placeChips.Add(chip);
        SyncDuplicateFolders();
    }

    private void SyncDuplicateFolders()
    {
        var wanted = placeChips.Where(chip => chip.Checked).Select(chip => chip.Path).ToList();
        foreach (string gone in duplicateFolders.Where(folder => !wanted.Contains(folder, StringComparer.OrdinalIgnoreCase)).ToList()) duplicateFolders.Remove(gone);
        foreach (string add in wanted) if (!duplicateFolders.Contains(add, StringComparer.OrdinalIgnoreCase)) duplicateFolders.Add(add);
    }

    private void RefreshDuplicateStart()
    {
        int count = duplicateFolders.Count;
        DuplicateSearchButton.IsEnabled = count > 0 && duplicateCancellation == null;
        DuplicateSearchButton.Content = count == 0 ? "Choose a place first" : $"Find in {count} place{(count == 1 ? "" : "s")}";
    }

    internal void AddDuplicateFolders(IEnumerable<string> folders)
    {
        DuplicateFoldersList.ItemsSource ??= placeChips;
        foreach (string folder in folders) AddPlaceChip(Path.GetFileName(folder.TrimEnd('\\')) is { Length: > 0 } name ? name : folder, folder, true);
        RefreshDuplicateStart();
    }

    private void DuplicateAddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Multiselect = true, Title = "Choose folders or drives to look in" };
        if (dialog.ShowDialog(this) == true) AddDuplicateFolders(dialog.FolderNames);
    }


    private void DuplicateStop_Click(object sender, RoutedEventArgs e) => duplicateCancellation?.Cancel();
    private void DuplicateSearch_Click(object sender, RoutedEventArgs e) => _ = FindDuplicatesAsync();

    internal async Task FindDuplicatesAsync()
    {
        if (duplicateCancellation != null || duplicateFolders.Count == 0) return;
        duplicateCancellation = new CancellationTokenSource();
        var token = duplicateCancellation.Token;
        DuplicateSearchButton.IsEnabled = false; DuplicateStopButton.Visibility = Visibility.Visible;
        var folders = duplicateFolders.ToList();
        // Never blank while it works (owner, November 20, 2026): the steps tick off with what the search reports.
        DuplicatesWait.Begin("Looking for copies and big files", 30, "Listing the files", "Comparing files of the same size", "Done");
        DuplicateSummaryCard.Summary = null;
        var progress = new Progress<string>(text =>
        {
            DuplicatesSummary.Text = text;
            if (text.StartsWith("Comparing", StringComparison.Ordinal)) DuplicatesWait.Now(1, text); else DuplicatesWait.Now(0, text);
        });
        long minimum = DuplicateMinimumBytes, large = LargeFileBytes;
        FileSearchResult result;
        try { result = await Task.Run(() => FileFinder.Search(folders, minimum, large, progress, token)); }
        finally { duplicateCancellation = null; DuplicateStopButton.Visibility = Visibility.Collapsed; RefreshDuplicateStart(); }
        _ = DuplicatesWait.FinishAsync();
        foreach (var old in foundRows) old.PropertyChanged -= FoundRowChanged;
        var rows = new List<FoundFileRow>();
        foreach (var set in result.Duplicates.Take(300))
        {
            var members = new List<FoundFileRow>();
            foreach (var file in set.Files) members.Add(new FoundFileRow(file, members) { Topic = $"Copies of {Path.GetFileName(set.Files[0].Path)} · {set.Files.Count} × {InstalledProgram.FormatBytes(set.Bytes)}" });
            rows.AddRange(members);
        }
        rows.AddRange(result.Large.Select(file => new FoundFileRow(file, null) { Topic = $"Largest files (over {InstalledProgram.FormatBytes(large)})" }));
        foundRows = rows;
        foreach (var row in foundRows) row.PropertyChanged += FoundRowChanged;
        var view = new System.Windows.Data.ListCollectionView(foundRows);
        view.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(ToolRow.Topic)));
        DuplicateResultsList.ItemsSource = view;
        long wasted = result.Duplicates.Sum(set => set.Wasted);
        DuplicatesSummary.Text = $"{result.FilesSeen:N0} files looked at · {result.Duplicates.Count:N0} set{(result.Duplicates.Count == 1 ? "" : "s")} of copies" + (wasted > 0 ? $" ({InstalledProgram.FormatBytes(wasted)} in extra copies)" : "") + $" · {result.Large.Count} large files" + (result.Stopped ? " · stopped early" : "");
        DuplicateRecycleButton.Visibility = foundRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // The shared summary card (Phase 4B, replacing the three tiles of mockup 5A): extra copies and big files to check, the last copies left alone.
        DuplicateSummaryCard.Summary = foundRows.Count > 0 ? DuplicateSummaryOf(foundRows) : null;
        DuplicatesEmptyResult.Visibility = foundRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateRecycleButton();
    }

    private void FoundRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => UpdateRecycleButton();
    private void UpdateRecycleButton()
    {
        var chosen = foundRows.Where(row => row.Checked).ToList();
        DuplicateRecycleButton.IsEnabled = chosen.Count > 0;
        DuplicateRecycleButton.Content = chosen.Count > 0 ? $"Move {chosen.Count} to Recycle Bin ({InstalledProgram.FormatBytes(chosen.Sum(row => row.File.Bytes))})" : "Move to Recycle Bin";
    }

    private async void DuplicateRecycle_Click(object sender, RoutedEventArgs e)
    {
        var chosen = foundRows.Where(row => row.Checked).ToList();
        if (chosen.Count == 0) return;
        if (!await AskConsent($"Move {chosen.Count} file{(chosen.Count == 1 ? "" : "s")} to the Recycle Bin?", "They go to the Recycle Bin, so you can restore them from there. One copy of every duplicate always stays where it is.", "Move to Recycle Bin", "Cancel")) return;
        var paths = chosen.Select(row => row.File.Path).ToList();
        var recycle = RecycleForTests;
        using var stop = new CancellationTokenSource();
        var token = stop.Token;
        DuplicatesStatus.Visibility = Visibility.Collapsed;
        DuplicatesWait.Begin($"Moving {paths.Count} file{(paths.Count == 1 ? "" : "s")} to the Recycle Bin", Math.Clamp(paths.Count * 0.1, 2, 60), "One file at a time");
        DuplicatesWait.AllowCancel(stop.Cancel);
        var (moved, problems) = await Task.Run(() => FileFinder.Recycle(paths, recycle, token));
        if (token.IsCancellationRequested) DuplicatesWait.Cancel(); else await DuplicatesWait.FinishAsync();
        foreach (var row in chosen) row.PropertyChanged -= FoundRowChanged;
        foundRows = foundRows.Except(chosen.Where(row => !File.Exists(row.File.Path))).ToList();
        // A set with only one copy left is no longer a set of copies.
        foundRows = foundRows.Where(row => row.Set == null || row.Set.Count(member => foundRows.Contains(member)) > 1).ToList();
        foreach (var row in foundRows.Where(row => row.Set != null)) row.Set!.RemoveAll(member => !foundRows.Contains(member));
        foreach (var row in foundRows) row.Checked = false;
        var view = new System.Windows.Data.ListCollectionView(foundRows);
        view.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(ToolRow.Topic)));
        DuplicateResultsList.ItemsSource = view;
        DuplicateSummaryCard.Summary = foundRows.Count > 0 ? DuplicateSummaryOf(foundRows) : null;
        DuplicatesStatus.Text = (token.IsCancellationRequested ? "Stopped. " : "") + $"Moved {moved} file{(moved == 1 ? "" : "s")} to the Recycle Bin." + (token.IsCancellationRequested ? " The rest stayed where they were." : "") + (problems.Count > 0 ? " Not moved: " + string.Join("; ", problems.Take(3)) : "");
        DuplicatesStatus.Visibility = Visibility.Visible;
        UpdateRecycleButton();
    }

    // ----- Disk check -----
    // Round 2 (owner's pick A, December 14, 2026): one line at the top says the one thing that matters, with
    // Check again; one card per drive (ring, badge, line, Details); one Details panel under the cards for the open drive: its numbers and its file check.
    // Each result is said once: no status line under the cards and no summary in the card header.

    private IDiskCheck? diskCheck;
    private IDiskCheck Disks => diskCheck ??= DiskCheckFactory();
    private bool diskBusy, diskHealthRead;
    private CancellationTokenSource? diskHealthCancellation, diskCancellation;

    private List<DiskDriveRow> diskRows = [];
    internal IReadOnlyList<DiskDriveRow> DiskRows => diskRows;
    internal DiskDriveRow? DiskOpenRow => DiskDetails.DataContext as DiskDriveRow;

    private async void Disk_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        if (diskRows.Count == 0) { diskRows = DiskDrivesFactory().Select(drive => new DiskDriveRow(drive)).ToList(); DiskDrivesList.ItemsSource = diskRows; }
        if (diskHealthRead) return;
        await ReadDiskHealthAsync();
    }

    private async void DiskAgain_Click(object sender, RoutedEventArgs e) => await ReadDiskHealthAsync();

    // Reads what each drive reports about itself (a quick read that changes nothing), with the waiting steps and a Cancel; a stop keeps the last results.
    private async Task ReadDiskHealthAsync()
    {
        if (diskHealthCancellation != null) return;
        diskHealthCancellation = new CancellationTokenSource();
        DiskTop.Visibility = Visibility.Collapsed;
        DiskWait.Begin("Checking your drives", 5, "Asking Windows how your drives are doing", "Putting the results together");
        DiskWait.AllowCancel(() => diskHealthCancellation?.Cancel());
        IReadOnlyList<DriveHealth>? health = null;
        try { health = await Disks.HealthAsync(diskHealthCancellation.Token); }
        catch (OperationCanceledException) { }
        finally { diskHealthCancellation.Dispose(); diskHealthCancellation = null; }
        if (health == null)
        {
            DiskWait.Cancel();
            DiskTop.Visibility = Visibility.Visible;
            if (!diskHealthRead) { DiskSay.Text = "Stopped before the drives answered."; DiskSayMore.Text = "Check again to read their health."; }
            else DiskSayMore.Text = "Stopped. The last results are still shown.";
            DiskSayMore.Visibility = Visibility.Visible;
            return;
        }
        await DiskWait.FinishAsync();
        diskHealthRead = true;
        bool noLetters = health.All(drive => drive.Letters.Length == 0);
        foreach (var row in diskRows)
            row.Health = health.FirstOrDefault(drive => drive.Holds(row.Drive.Root)) ?? (noLetters && health.Count == 1 ? health[0] : null);
        (DiskSay.Text, DiskSayMore.Text) = DiskSummaryWords(diskRows);
        DiskSayMore.Visibility = DiskSayMore.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DiskTop.Visibility = DiskDrivesList.Visibility = Visibility.Visible;
        if (health.Count > 0) RecordDiskHealth(health);   // Home's Disk health tile
    }

    // The one top line (round 2): how many drives look fine, and which one needs a look.
    internal static (string Say, string More) DiskSummaryWords(IReadOnlyList<DiskDriveRow> rows)
    {
        if (rows.Count == 0) return ("No drives were found.", "");
        var bad = rows.Where(row => row.Tone is BadgeTone.Check or BadgeTone.Risk).ToList();
        var unknown = rows.Where(row => row.Tone == BadgeTone.Neutral).ToList();
        int good = rows.Count - bad.Count - unknown.Count;
        string say = good == rows.Count ? (rows.Count == 1 ? "Your drive looks fine." : "All drives look fine.") : $"{good} of {rows.Count} drives look fine.";
        string more = bad.Count > 0 ? string.Join(", ", bad.Select(row => row.Name)) + (bad.Count == 1 ? " needs a look." : " need a look.")
            : unknown.Count > 0 ? "Windows does not report on " + string.Join(", ", unknown.Select(row => row.Name)) + "." : "";
        return (say, more);
    }

    // Details opens one panel under the cards for that drive; the same button closes it. One drive is open at a time.
    private void DiskDetails_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DiskDriveRow row) return;
        bool same = ReferenceEquals(DiskOpenRow, row) && DiskDetails.Visibility == Visibility.Visible;
        foreach (var other in diskRows) other.Selected = false;
        if (same) { DiskDetails.Visibility = Visibility.Collapsed; DiskDetails.DataContext = null; return; }
        row.Selected = true;
        DiskDetails.DataContext = row;
        DiskDetails.Visibility = Visibility.Visible;
        Motion.Reveal(DiskDetails);
    }

    // The read-only file check of the open drive (chkdsk without switches), with the waiting steps and Cancel inside Details.
    private async void DiskCheck_Click(object sender, RoutedEventArgs e)
    {
        if (DiskOpenRow is not { } row || diskBusy) return;
        var drive = row.Drive;
        diskBusy = true;
        diskCancellation?.Dispose();
        diskCancellation = new CancellationTokenSource();
        foreach (var other in diskRows) other.Busy = true;
        row.File = "checking";
        DiskFileWait.Begin($"Checking files on {drive.Label}", 120, "Reading the file system; nothing on the drive is changed");
        DiskFileWait.AllowCancel(() => diskCancellation?.Cancel());
        DiskCheckResult? result = null;
        try { result = await Disks.CheckAsync(drive.Root, diskCancellation.Token); }
        catch (OperationCanceledException) { }
        finally
        {
            diskBusy = false;
            diskCancellation?.Dispose(); diskCancellation = null;
            foreach (var other in diskRows) other.Busy = false;
        }
        if (result == null)
        {
            DiskFileWait.Cancel();
            row.FileText = "File check stopped. Nothing was changed.";
            row.File = "stopped";
            return;
        }
        if (result.Ran) await DiskFileWait.FinishAsync(); else DiskFileWait.Cancel();
        row.FileText = result.Ran ? "" : result.Summary;
        row.File = !result.Ran ? "failed" : result.Problems ? "errors" : "clean";
    }

    private async void DiskRepair_Click(object sender, RoutedEventArgs e)
    {
        if (DiskOpenRow is not { File: "errors" } row) return;
        string letter = row.Drive.Root.TrimEnd('\\');
        if (!await AskConsent($"Repair {letter} at the next restart?", "Windows fixes the file errors while the PC starts, before anything uses the drive. The next start takes longer; do not turn the PC off while it runs. Back up first if you can.", "Repair at next restart", "Not now")) return;
        string? problem = await Disks.ScheduleRepairAsync(row.Drive.Root);
        row.FileText = problem ?? $"Windows repairs {letter} the next time the PC starts.";
        row.File = problem == null ? "booked" : "errors";   // a refusal keeps the repair offered and says why
    }

    // ----- Registry size -----

    private CancellationTokenSource? registryMeasureCancellation;
    private void RegistryMeasureCancel_Click(object sender, RoutedEventArgs e) => registryMeasureCancellation?.Cancel();

    private async void RegistryMeasure_Click(object sender, RoutedEventArgs e)
    {
        if (!ToolsElevated) { RegistrySizeText.Text = "Measuring needs administrator mode (Windows only lets administrators save a copy of the registry)."; RegistrySizeText.Visibility = Visibility.Visible; return; }
        RegistryMeasureButton.IsEnabled = false;
        RegistryMeasureCancelButton.Visibility = Visibility.Visible;
        RegistrySizeStrip.Visibility = Visibility.Collapsed;
        RegistrySizeText.Visibility = Visibility.Collapsed;   // the steps below say what is happening (Phase 4A)
        registryMeasureCancellation?.Dispose();
        registryMeasureCancellation = new CancellationTokenSource();
        RegistryWait.Begin("Measuring Windows settings files", 15, "Comparing active files with a compacted copy (read-only)");
        try
        {
            var sizes = await RegistryCompactorFactory(Path.Combine(toolsDataFolder, "Registry measure")).MeasureAsync(registryMeasureCancellation.Token);
            if (sizes.Count > 0) await RegistryWait.FinishAsync(); else RegistryWait.Cancel();
            long current = sizes.Sum(size => size.Current), compact = sizes.Sum(size => size.Compact), saving = sizes.Sum(size => size.Saving);
            if (sizes.Count > 0)
            {
                RegCurrentValue.Text = InstalledProgram.FormatBytes(current);
                RegCompactValue.Text = InstalledProgram.FormatBytes(compact);
                RegGapValue.Text = InstalledProgram.FormatBytes(saving);
                int pct = current > 0 ? (int)Math.Round(100.0 * saving / current) : 0;
                RegGapNote.Text = pct <= 10 ? $"Healthy ({pct}%) — no action needed" : $"{pct}% empty gaps";
                RegistrySizeStrip.Visibility = Visibility.Visible;
            }
            RegistrySizeText.Text = sizes.Count == 0 ? "Windows did not let Hush measure the registry."
                : string.Join("\n", sizes.Select(size => $"{size.Name}: {InstalledProgram.FormatBytes(size.Current)} now → {InstalledProgram.FormatBytes(size.Compact)} compacted"))
                + $"\n\nEmpty gaps total about {InstalledProgram.FormatBytes(saving)}. Swapping live registry files is risky for a small gain, so Hush leaves them untouched.";
            RegistrySizeSummary.Text = sizes.Count == 0 ? RegistrySizeSummary.Text : $"About {InstalledProgram.FormatBytes(saving)} of empty space";
        }
        catch (OperationCanceledException) { RegistryWait.Cancel(); RegistrySizeText.Text = "Measurement cancelled."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { RegistryWait.Cancel(); RegistrySizeText.Text = "Measuring failed: " + ex.Message; }
        finally
        {
            RegistryMeasureButton.IsEnabled = true;
            RegistryMeasureCancelButton.Visibility = Visibility.Collapsed;
            registryMeasureCancellation?.Dispose(); registryMeasureCancellation = null;
            RegistrySizeText.Visibility = Visibility.Visible;
        }
    }
}
