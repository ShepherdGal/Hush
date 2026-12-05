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

internal sealed class SpaceMapFolderRow(SpaceMapEntry entry, long totalBytes)
{
    internal SpaceMapEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public string FullPath => Entry.FullPath;
    public string Detail => $"{Entry.FileCount:N0} file{(Entry.FileCount == 1 ? "" : "s")}";
    public string SizeLabel => InstalledProgram.FormatBytes(Entry.Bytes);
    public string PercentLabel => totalBytes > 0 ? $"{(double)Entry.Bytes * 100 / totalBytes:0.0}%" : "0.0%";
    public GridLength ShareStar => new(Math.Max(Entry.Share, 0.005), GridUnitType.Star);
    public GridLength RestStar => new(Math.Max(1.0 - Entry.Share, 0.005), GridUnitType.Star);
    public Visibility OpenVisibility => Directory.Exists(Entry.FullPath) ? Visibility.Visible : Visibility.Collapsed;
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

    private string status = info.StatusNote;
    private string state = "idle"; // idle, working, done, failed, stopped
    public string Status { get => status; set { if (status == value) return; status = value; Changed(nameof(Status)); } }
    public string State
    {
        get => state;
        set { if (state == value) return; state = value; foreach (var name in new[] { nameof(State), nameof(CanTrim), nameof(ChipText), nameof(ChipVisible), nameof(ButtonText), nameof(FillState) }) Changed(name); }
    }
    // Phase 4A (owner's pick, mockup section 4): while a trim runs the row shows its own easing bar and its button turns into Cancel (stopping a trim is safe).
    public bool CanTrim => !IsHdd;
    public string ButtonText => state == "working" ? "Cancel" : "Trim now";
    public string FillState => state switch { "working" => "working", "done" => "done", "failed" or "stopped" => "failed", _ => "idle" };
    public string ChipText => state switch { "done" => "Trimmed", "failed" => "Failed", "stopped" => "Stopped", _ => "" };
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

    private async void SpaceMapScan_Click(object sender, RoutedEventArgs e)
    {
        if (spaceMapCancel != null) return;
        var chosen = spaceMapDrives.FirstOrDefault(d => d.Selected) ?? spaceMapDrives.FirstOrDefault();
        if (chosen == null) return;

        spaceMapCancel = new CancellationTokenSource();
        SpaceMapScanButton.IsEnabled = false;
        SpaceMapCancelButton.Visibility = Visibility.Visible;
        SpaceMapSummaryText.Visibility = Visibility.Collapsed;
        SpaceMapEmpty.Visibility = Visibility.Collapsed;
        SpaceMapWait.Begin("Scanning the drive", 12, "Reading top-level folders", "Measuring folder sizes");
        var progress = new Progress<string>(text => SpaceMapWait.Now(0, text));

        try
        {
            var result = await SpaceMap.ScanDriveAsync(chosen.Root, progress, spaceMapCancel.Token);
            if (result.Stopped) SpaceMapWait.Cancel();
            else await SpaceMapWait.FinishAsync();
            var rows = result.Folders.Select(f => new SpaceMapFolderRow(f, result.TotalBytes)).ToList();
            SpaceMapList.ItemsSource = rows;
            SpaceMapSummaryText.Text = result.Stopped
                ? $"Stopped early · {InstalledProgram.FormatBytes(result.TotalBytes)} measured across {result.TotalFiles:N0} files"
                : $"{InstalledProgram.FormatBytes(result.TotalBytes)} across {result.TotalFiles:N0} files in {rows.Count:N0} folders";
            SpaceMapSummaryText.Visibility = Visibility.Visible;
            SpaceMapEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SpaceMapSummary.Text = $"{chosen.Label}: {InstalledProgram.FormatBytes(result.TotalBytes)}";
        }
        catch (OperationCanceledException)
        {
            SpaceMapWait.Cancel();
        }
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

    private void SpaceMapCancel_Click(object sender, RoutedEventArgs e) => spaceMapCancel?.Cancel();

    private void SpaceMapOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not SpaceMapFolderRow row || !Directory.Exists(row.FullPath)) return;
        try { using var _ = Process.Start(new ProcessStartInfo(WindowsTool.Explorer, $"\"{row.FullPath}\"") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception) { }
    }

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
