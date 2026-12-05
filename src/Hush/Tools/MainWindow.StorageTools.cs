using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace Hush;

// Storage > Space map & SSD TRIM (Phase B, Pro only).
// Space map is 100% read-only; SSD TRIM requires administrator mode and AskConsent, and never defrags an SSD.

internal sealed class SpaceMapDriveChip(DiskDrive drive) : INotifyPropertyChanged
{
    public string Root { get; } = drive.Root;
    public string Label { get; } = string.IsNullOrWhiteSpace(drive.Label) ? drive.Root.TrimEnd('\\') : $"{drive.Root.TrimEnd('\\')} ({drive.Label})";
    private bool selected;
    public bool Selected { get => selected; set { if (selected == value) return; selected = value; PropertyChanged?.Invoke(this, new(nameof(Selected))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

// One row of Space Map (Phase 4E): a folder (click goes one level deeper) or, in the Biggest files view, a file. Its badge says what it is and its one action
// what the person can do: Hush can clean this -> Clean… (opens Clean at that group); Your files -> Open; Windows or programs -> none; holds both -> open it.
internal sealed class SpaceMapFolderRow
{
    internal SpaceMapFolderRow(SpaceMapEntry entry, long totalBytes, (SpaceKind Kind, string? Category) kind)
    {
        Entry = entry; Name = entry.Name; FullPath = entry.FullPath; Bytes = entry.Bytes; Share = entry.Share; this.totalBytes = totalBytes;
        Kind = kind.Kind; Category = kind.Category; IsFolder = entry.Name != "Files in root";
        Detail = $"{entry.FileCount:N0} file{(entry.FileCount == 1 ? "" : "s")}";
    }
    internal SpaceMapFolderRow(SpaceMapFile file, long largest, (SpaceKind Kind, string? Category) kind)
    {
        Name = file.Name; FullPath = file.FullPath; Bytes = file.Bytes; Share = largest > 0 ? (double)file.Bytes / largest : 0; totalBytes = 0;
        Kind = kind.Kind; Category = kind.Category; IsFolder = false;
        Detail = Path.GetDirectoryName(file.FullPath) ?? "";
    }
    private readonly long totalBytes;
    internal SpaceMapEntry? Entry { get; }
    internal long Bytes { get; }
    internal double Share { get; }
    internal SpaceKind Kind { get; }
    internal string? Category { get; }
    internal bool IsFolder { get; }
    public string Name { get; }
    public string FullPath { get; }
    public string Detail { get; }
    public string Title => IsFolder ? Name + " ›" : Name;
    public string SizeLabel => InstalledProgram.FormatBytes(Bytes);
    public string PercentLabel => totalBytes > 0 ? $"{(double)Bytes * 100 / totalBytes:0.0}%" : "";
    public GridLength ShareStar => new(Math.Max(Share, 0.005), GridUnitType.Star);
    public GridLength RestStar => new(Math.Max(1.0 - Share, 0.005), GridUnitType.Star);
    public string BadgeText => Kind switch { SpaceKind.Clean => "Hush can clean this", SpaceKind.Yours => "Your files", SpaceKind.System => "Windows or programs", _ => "Open to see" };
    public BadgeTone BadgeTone => Kind switch { SpaceKind.Clean => BadgeTone.Good, SpaceKind.Yours => BadgeTone.Check, _ => BadgeTone.Neutral };
    public string ActionLabel => Kind switch { SpaceKind.Clean => "Clean…", SpaceKind.Yours => "Open", _ => "" };
    public Visibility ActionVisibility => ActionLabel.Length > 0 && (Kind == SpaceKind.Clean || Directory.Exists(FullPath) || File.Exists(FullPath)) ? Visibility.Visible : Visibility.Collapsed;
    public string ActionName => Kind == SpaceKind.Clean ? "Open Clean at " + Name : "Open " + Name + " in File Explorer";
    public string RowName => IsFolder ? "Show what is inside " + Name : Name;
}

// One part of the path line above the list (Phase 4E): the drive, then each folder; a click goes back there.
internal sealed record SpaceMapCrumb(string Name, string Path, bool Last)
{
    public string Text => Last ? Name : Name + "  ›";
}

internal sealed class DriveOptimizeRow(DriveOptimizeInfo info) : INotifyPropertyChanged
{
    internal DriveOptimizeInfo Info { get; } = info;
    public string Name => string.IsNullOrWhiteSpace(Info.Label) ? $"Drive {Info.Letter}:" : $"{Info.Letter}: · {Info.Label}";
    public string FreeText => Info.TotalBytes > 0
        ? $"{InstalledProgram.FormatBytes(Info.FreeBytes)} free of {InstalledProgram.FormatBytes(Info.TotalBytes)}"
        : Info.Root;
    public string MediaBadge => Info.Media switch
    {
        DriveMediaKind.NvmeSsd => "NVMe SSD",
        DriveMediaKind.Ssd => "SSD",
        DriveMediaKind.Hdd => "HDD",
        _ => "Drive"
    };
    public bool IsHdd => Info.Media == DriveMediaKind.Hdd;
    public string TrimTooltip => IsHdd ? "TRIM applies to SSDs only" : "Run TRIM on this SSD (nothing is deleted)";

    private string status = LastTrimNote(info);
    // Phase 4E: before running, say when Windows last did it; if that was recent, running it again changes little.
    internal static string LastTrimNote(DriveOptimizeInfo info)
    {
        if (info.Media == DriveMediaKind.Hdd) return "Hard disk drive: TRIM is for SSDs only.";
        if (info.LastTrim is not { } when) return "Windows trims SSDs by itself about once a week. Worth running after deleting a lot.";
        int days = Math.Max(0, (int)(DateTime.Now - when).TotalDays);
        string ago = days == 0 ? "today" : days == 1 ? "yesterday" : $"{days} days ago";
        return $"Windows last did this {ago}." + (days < 7 ? " Running it again now changes little." : " Worth running after deleting a lot.");
    }
    private string state = "idle"; // idle, working, done, failed, stopped
    public string Status { get => status; set { if (status == value) return; status = value; Changed(nameof(Status)); } }
    public string State
    {
        get => state;
        set { if (state == value) return; state = value; foreach (var name in new[] { nameof(State), nameof(CanTrim), nameof(ChipText), nameof(ChipTone), nameof(ChipVisible), nameof(ButtonText), nameof(FillState) }) Changed(name); }
    }
    // Phase 4A (owner's pick, mockup section 4): while a trim runs the row shows its own easing bar and its button turns into Cancel (stopping a trim is safe).
    public bool CanTrim => !IsHdd;
    public string ButtonText => state == "working" ? "Cancel" : "Trim now";
    public string FillState => state switch { "working" => "working", "done" => "done", "failed" or "stopped" => "failed", _ => "idle" };
    public string ChipText => state switch { "done" => "Trimmed", "failed" => "Failed", "stopped" => "Stopped", _ => "" };
    public BadgeTone ChipTone => state switch { "done" => BadgeTone.Good, "failed" => BadgeTone.Check, _ => BadgeTone.Neutral };
    public Visibility ChipVisible => ChipText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string name) => PropertyChanged?.Invoke(this, new(name));
}

public partial class MainWindow
{
    internal static Func<ISpaceMapSystem> SpaceMapFactory = () => new RealSpaceMapSystem();
    internal static Func<IDriveOptimizeSystem> DriveOptimizeFactory = () => new RealDriveOptimizeSystem();

    private ISpaceMapSystem? spaceMapSystem;
    private IDriveOptimizeSystem? driveOptimizeSystem;
    private ISpaceMapSystem SpaceMap => spaceMapSystem ??= SpaceMapFactory();
    private IDriveOptimizeSystem DriveOptimize => driveOptimizeSystem ??= DriveOptimizeFactory();

    private List<SpaceMapDriveChip> spaceMapDrives = [];
    private CancellationTokenSource? spaceMapCancel;
    private bool spaceMapInitialized;

    private List<DriveOptimizeRow> trimRows = [];
    private CancellationTokenSource? trimCancel;
    private bool trimLoaded;
    // Prevents overlapping/double-clicked tool actions (consent + async work) across Storage, Repair, Performance and Registry tools.
    private bool toolActionBusy;
    internal bool ToolActionBusy => toolActionBusy;   // test seam: a tool action (with its shared steps) is still running

    internal IReadOnlyList<SpaceMapFolderRow> SpaceMapRows => SpaceMapList.ItemsSource as IReadOnlyList<SpaceMapFolderRow> ?? [];
    internal IReadOnlyList<DriveOptimizeRow> TrimDriveRows => trimRows;

    private void SpaceMap_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        if (!spaceMapInitialized)
        {
            spaceMapInitialized = true;
            var drives = SpaceMap.FixedDrives();
            spaceMapDrives = drives.Select((d, i) => new SpaceMapDriveChip(d) { Selected = i == 0 }).ToList();
            SpaceMapDrivesList.ItemsSource = spaceMapDrives;
        }
    }

    private void SpaceMapDrive_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SpaceMapDriveChip chosen) return;
        foreach (var d in spaceMapDrives) d.Selected = ReferenceEquals(d, chosen);
    }

    // Test seam (Phase 4E): what counts as "Hush can clean this", "Windows or programs" or "Your files"; fixtures in tests.
    internal static Func<SpaceMapRules> SpaceMapRulesFactory = SpaceMapRules.Default;
    private SpaceMapRules? spaceMapRules;
    private SpaceMapResult? spaceMapResult;
    private SpaceMapDriveChip? spaceMapDrive;
    private string spaceMapPath = "", spaceMapView = "folders";
    internal string SpaceMapView => spaceMapView;
    internal IReadOnlyList<SpaceMapCrumb> SpaceMapCrumbs => SpaceMapCrumbList.ItemsSource as IReadOnlyList<SpaceMapCrumb> ?? [];

    private void SpaceMapScan_Click(object sender, RoutedEventArgs e)
    {
        var chosen = spaceMapDrives.FirstOrDefault(d => d.Selected) ?? spaceMapDrives.FirstOrDefault();
        if (chosen == null) return;
        spaceMapDrive = chosen;
        _ = ScanSpaceMapAsync(chosen.Root);
    }

    // A folder row goes one level deeper; a file row does nothing (its action opens it).
    private void SpaceMapRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is SpaceMapFolderRow { IsFolder: true } row && Directory.Exists(row.FullPath)) _ = ScanSpaceMapAsync(row.FullPath);
    }

    private void SpaceMapCrumb_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is SpaceMapCrumb { Last: false } crumb) _ = ScanSpaceMapAsync(crumb.Path);
    }

    private void SpaceMapView_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string view || view == spaceMapView) return;
        spaceMapView = view;
        ShowSpaceMapView();
    }

    // Reads one folder (or a whole drive) on a worker thread with the shared waiting steps and Cancel; Space Map only reads, it never deletes anything.
    internal async Task ScanSpaceMapAsync(string folder)
    {
        if (spaceMapCancel != null) return;
        spaceMapCancel = new CancellationTokenSource();
        var token = spaceMapCancel.Token;
        SpaceMapScanButton.IsEnabled = false;
        SpaceMapCancelButton.Visibility = Visibility.Visible;
        SpaceMapSummaryText.Visibility = Visibility.Collapsed;
        SpaceMapEmpty.Visibility = Visibility.Collapsed;
        bool drive = Path.GetPathRoot(folder) is { } root && root.TrimEnd('\\').Equals(folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        SpaceMapWait.Begin(drive ? "Scanning the drive" : "Looking inside " + Path.GetFileName(folder.TrimEnd('\\')), drive ? 12 : 4, "Reading folders", "Measuring folder sizes");
        var progress = new Progress<string>(text => SpaceMapWait.Now(0, text));
        try
        {
            var result = await SpaceMap.ScanDriveAsync(folder, progress, token);
            spaceMapRules ??= await Task.Run(SpaceMapRulesFactory);
            if (result.Stopped) SpaceMapWait.Cancel();
            else await SpaceMapWait.FinishAsync();
            spaceMapResult = result;
            spaceMapPath = result.Root;
            ShowSpaceMapView();
            if (result.Stopped) { SpaceMapSummaryText.Text = $"Stopped early: {InstalledProgram.FormatBytes(result.TotalBytes)} measured across {result.TotalFiles:N0} files. Nothing was changed."; SpaceMapSummaryText.Visibility = Visibility.Visible; }
        }
        catch (OperationCanceledException) { SpaceMapWait.Cancel(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SpaceMapWait.Cancel();
            SpaceMapSummaryText.Text = ex.Message;
            SpaceMapSummaryText.Visibility = Visibility.Visible;
        }
        finally
        {
            spaceMapCancel?.Dispose();
            spaceMapCancel = null;
            SpaceMapScanButton.IsEnabled = true;
            SpaceMapCancelButton.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowSpaceMapView()
    {
        if (spaceMapResult is not { } result || spaceMapRules is not { } rules) return;
        long largest = result.BiggestFiles.Count > 0 ? result.BiggestFiles[0].Bytes : 0;
        var rows = spaceMapView == "files"
            ? result.BiggestFiles.Select(file => new SpaceMapFolderRow(file, largest, rules.Classify(file.FullPath, isFile: true))).ToList()
            : result.Folders.Select(entry => new SpaceMapFolderRow(entry, result.TotalBytes, entry.Name == "Files in root" ? (SpaceKind.Mixed, null) : rules.Classify(entry.FullPath))).ToList();
        SpaceMapList.ItemsSource = rows;
        SpaceMapViewBar.Visibility = Visibility.Visible;
        foreach (var button in new[] { SpaceMapFoldersButton, SpaceMapFilesButton })
        {
            bool on = (string)button.Tag == spaceMapView;
            button.SetResourceReference(ForegroundProperty, on ? "TealTextBrush" : "MutedBrush");
            SegmentPanel.SetIsSelected(button, on);
        }
        // The path line: the drive, then every folder down to this one.
        var parts = result.Root.TrimEnd('\\').Split('\\');
        var crumbs = new List<SpaceMapCrumb>();
        for (int i = 0; i < parts.Length; i++)
            crumbs.Add(new(i == 0 ? parts[0] : parts[i], i == 0 ? parts[0] + "\\" : string.Join("\\", parts.Take(i + 1)), i == parts.Length - 1 || spaceMapView == "files"));
        SpaceMapCrumbList.ItemsSource = spaceMapView == "files" ? [new SpaceMapCrumb("Largest single files in " + (parts.Length == 1 ? parts[0] : parts[^1]), result.Root, true)] : crumbs;
        SpaceMapEmpty.Text = spaceMapView == "files" ? "No files were found here." : "No folders were found here.";
        SpaceMapEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // The summary (Phase 4B card, read-only: nothing is ticked) and the drive line: how full, the three biggest folders.
        SpaceMapSummaryCard.Summary = rows.Count > 0 ? SpaceMapSummaryOf(rows) : null;
        var driveInfo = spaceMapDrive is { } chip ? SpaceMap.FixedDrives().FirstOrDefault(d => d.Root.Equals(chip.Root, StringComparison.OrdinalIgnoreCase)) : null;
        string full = driveInfo is { TotalBytes: > 0 } d
            ? $"{spaceMapDrive!.Label}: {InstalledProgram.FormatBytes(d.TotalBytes - d.FreeBytes)} of {InstalledProgram.FormatBytes(d.TotalBytes)} used ({(d.TotalBytes - d.FreeBytes) * 100 / d.TotalBytes} %) · {InstalledProgram.FormatBytes(d.FreeBytes)} free"
            : $"{InstalledProgram.FormatBytes(result.TotalBytes)} in {result.TotalFiles:N0} files";
        string biggest = string.Join(", ", result.Folders.Where(entry => entry.Name != "Files in root").Take(3).Select(entry => $"{entry.Name} {InstalledProgram.FormatBytes(entry.Bytes)}"));
        SpaceMapSummaryText.Text = full + (biggest.Length > 0 ? " · biggest here: " + biggest : "");
        SpaceMapSummaryText.Visibility = Visibility.Visible;
        SpaceMapSummary.Text = spaceMapDrive != null ? $"{spaceMapDrive.Label}: {InstalledProgram.FormatBytes(result.TotalBytes)} looked at" : "";
    }

    // Space Map's summary (Phase 4B rule, written): Safe = places Hush's scan cleans; Check first = your own files (and folders holding both);
    // Leave alone = Windows and programs. Space Map deletes nothing, so nothing is ticked and the card has no button.
    internal static SearchSummary SpaceMapSummaryOf(IReadOnlyList<SpaceMapFolderRow> rows) => new(
        $"{rows.Count:N0} {(rows.All(row => !row.IsFolder) ? "files" : "folders")} here",
        Group(rows.Where(row => row.Kind == SpaceKind.Clean), row => row.Bytes, "Places Hush's scan cleans: Clean… opens them"),
        Group(rows.Where(row => row.Kind is SpaceKind.Yours or SpaceKind.Mixed), row => row.Bytes, "Your own files: only you can decide"),
        Group(rows.Where(row => row.Kind == SpaceKind.System), row => row.Bytes, "Windows and programs need them"),
        "Space Map only shows; it deletes nothing. Clean… opens Hush's scan at that group; your files open in File Explorer.",
        CanTick: false, SafeName: "Hush can clean this");

    // The row's one action: Clean… opens the Clean page at that group (scanning first when there is no result yet); Open shows it in File Explorer.
    private async void SpaceMapAction_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;   // a Click bubbles: the row's own button (go deeper) must not also run
        if ((sender as FrameworkElement)?.Tag is not SpaceMapFolderRow row) return;
        if (row.Kind == SpaceKind.Clean && row.Category is { } category) { await OpenCleanAtAsync(category); return; }
        string target = row.FullPath;
        if (!Directory.Exists(target) && !File.Exists(target)) return;
        try { using var _ = Process.Start(new ProcessStartInfo(WindowsTool.Explorer, File.Exists(target) ? $"/select,\"{target}\"" : $"\"{target}\"") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception) { }
    }

    // Opens Clean at the group that holds this category; with no scan result yet, the gauge scans first (on Home), then Clean opens there.
    internal async Task OpenCleanAtAsync(string category)
    {
        if (busy) return;
        if (items.Count == 0)
        {
            HomeTab_Click(HomeTabButton, new RoutedEventArgs());
            await ActivateGaugeAsync();
            if (items.Count == 0) return;
        }
        LeaveSettings();
        ShowReviewPage(true);
        OpenReviewGroup(ReviewCategory.SafetyOf(category));
    }

    private void SpaceMapCancel_Click(object sender, RoutedEventArgs e) => spaceMapCancel?.Cancel();

    // ----- SSD TRIM & Drive Optimization -----

    private void Trim_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        if (!trimLoaded && trimCancel == null) _ = LoadTrimDrivesAsync();
    }

    internal async Task LoadTrimDrivesAsync()
    {
        if (trimCancel != null) return;
        trimCancel = new CancellationTokenSource();
        TrimCancelButton.Visibility = Visibility.Visible;
        TrimWait.Begin("Checking your drives", 4, "Reading fixed drives and media types");
        try
        {
            var drives = await DriveOptimize.ListDrivesAsync(trimCancel.Token);
            trimCancel.Dispose();
            trimCancel = null;
            TrimCancelButton.Visibility = Visibility.Collapsed;
            trimLoaded = true;
            trimRows = drives.Select(d => new DriveOptimizeRow(d)).ToList();
            TrimDrivesList.ItemsSource = trimRows;
            TrimSummary.Text = trimRows.Count == 0 ? "No fixed drives detected" : $"{trimRows.Count:N0} fixed drive{(trimRows.Count == 1 ? "" : "s")}";
            await TrimWait.FinishAsync();
        }
        catch (OperationCanceledException)
        {
            TrimWait.Cancel();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            TrimWait.Cancel();
            TrimSummary.Text = ex.Message;
        }
        finally
        {
            trimCancel?.Dispose();
            trimCancel = null;
            TrimCancelButton.Visibility = Visibility.Collapsed;
        }
    }

    private void TrimCancel_Click(object sender, RoutedEventArgs e) => trimCancel?.Cancel();

    private async void TrimDrive_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DriveOptimizeRow row || !row.CanTrim) return;
        if (row.State == "working") { trimCancel?.Cancel(); return; }   // the row's own Cancel
        if (trimCancel != null || toolActionBusy) return;
        toolActionBusy = true;
        try
        {
            if (!DriveOptimize.IsAdministrator)
            {
                if (!await AskConsent("Restart as administrator?",
                    "Running SSD TRIM needs administrator mode. Hush restarts with Windows' own permission prompt; open Storage → SSD TRIM again after the restart.\n\nNothing has been changed.",
                    "Restart as administrator", "Cancel")) return;
                if (await Task.Run(() => ElevatedLauncher(""))) { ExitForRestart(); return; }
                return;
            }

            if (!await AskConsent($"Trim drive {row.Info.Letter}:?",
                "Windows will send TRIM hints to your SSD so unused blocks are ready for fast writes. Nothing is deleted and your files stay untouched.",
                "Trim now", "Cancel")) return;

            using var change = TrackChange($"TRIM on drive {row.Info.Letter}:");
            trimCancel = new CancellationTokenSource();
            var token = trimCancel.Token;
            row.State = "working";
            row.Status = "Trimming this drive. Stopping is safe.";

            try
            {
                var result = await DriveOptimize.TrimDriveAsync(row.Info.Letter, token);
                row.State = result.Ok ? "done" : token.IsCancellationRequested ? "stopped" : "failed";
                row.Status = row.State == "stopped" ? "Trim stopped. Nothing is lost; Windows trims again by itself." : result.Message;
                AppendToolLog("drive-optimize.log", new { at = DateTimeOffset.Now, drive = row.Info.Letter, ok = result.Ok, message = result.Message });
            }
            finally
            {
                trimCancel?.Dispose();
                trimCancel = null;
            }
        }
        finally { toolActionBusy = false; }
    }

    private void AppendToolLog(string fileName, object entry)
    {
        string path = Path.Combine(toolsDataFolder, "Logs", fileName);
        CrashLog.AppendBounded(path, JsonSerializer.Serialize(entry) + Environment.NewLine);
    }
}
