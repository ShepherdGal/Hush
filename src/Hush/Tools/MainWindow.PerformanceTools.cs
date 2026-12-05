using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Hush;

// Performance > Memory (rebuilt in Phase 4F), GPU & Shaders, CPU & Power (Phase C, Pro only).
// All reads are on-demand (Refresh button or section expand) — zero background polling timers.

// Phase 4F: one app in the Memory list: every part (process) of the same program in one row that opens to its parts and its actions.
internal sealed class MemoryAppRow(string key, string name, IReadOnlyList<ProcessLeakInfo> parts, long? grewBy) : INotifyPropertyChanged
{
    internal string Key { get; } = key;
    internal IReadOnlyList<ProcessLeakInfo> Parts { get; } = parts;
    public string Name { get; } = name;
    public long Bytes { get; } = parts.Sum(part => part.WorkingSetBytes);
    public long? GrewBy { get; } = grewBy;
    public bool Locked => Parts.Any(part => part.IsProtected || part.StartTime == null);
    public bool HasWindow => Parts.Any(part => part.HasWindow);
    public bool ManyItems => Parts.Any(part => part.UnusuallyHigh);
    public bool WorthALook => !Locked && (ManyItems || GrewBy != null);
    public string LockReason => Parts.Select(part => part.LockReason).FirstOrDefault(reason => reason != null) ?? "Protected by Windows";
    public string SizeText => InstalledProgram.FormatBytes(Bytes);
    public string Detail => $"{Parts.Count:N0} part{(Parts.Count == 1 ? "" : "s")}" + (Locked ? " · " + LockReason : HasWindow ? " · has a window" : " · no window");
    public string BadgeText => GrewBy is long grew ? "Grew " + InstalledProgram.FormatBytes(grew) : ManyItems ? "Many open items" : Locked ? "Leave it" : "";
    public BadgeTone BadgeTone => GrewBy != null || ManyItems ? BadgeTone.Check : BadgeTone.Neutral;
    public Visibility BadgeVisibility => BadgeText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LockVisibility => Locked ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ActionsVisibility => Locked ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ReopenVisibility => !Locked && HasWindow ? Visibility.Visible : Visibility.Collapsed;
    // Plain words, never "handles" or "GDI" (owner's plan, Phase 4F).
    public string Note
    {
        get
        {
            var lines = new List<string>();
            if (Locked) lines.Add($"Hush leaves it alone ({LockReason}).");
            if (GrewBy is long grew) lines.Add($"It grew by {InstalledProgram.FormatBytes(grew)} since your last look. If it keeps growing, close and reopen it.");
            if (ManyItems) lines.Add("It is holding an unusual number of open items; closing and reopening it usually clears this.");
            if (!Locked && lines.Count == 0) lines.Add(HasWindow ? "Nothing unusual. Free its idle memory if you need room now; close it if you are not using it." : "Nothing unusual. It runs without a window.");
            return string.Join("\n", lines);
        }
    }
    public string PartsText
    {
        get
        {
            var top = Parts.OrderByDescending(part => part.WorkingSetBytes).Take(6).Select(part => $"{part.Name} · {InstalledProgram.FormatBytes(part.WorkingSetBytes)}");
            return string.Join("   ", top) + (Parts.Count > 6 ? $"   and {Parts.Count - 6:N0} more" : "");
        }
    }
    public string OpenName => $"Show the parts and actions of {Name}";
    public string FreeName => $"Free the idle memory of {Name}";
    public string CloseName => $"Close {Name}";
    public string ReopenName => $"Close and reopen {Name}";
    private bool isOpen;
    public bool IsOpen { get => isOpen; set { if (isOpen == value) return; isOpen = value; PropertyChanged?.Invoke(this, new(nameof(IsOpen))); } }
    // Phase 4G: the program file's own icon (ProgramIcons, read after the list shows); a letter tile until then, or when it has none.
    internal string? IconFile => Parts.Select(part => part.Path).FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));
    public string Initial { get { char first = Name.FirstOrDefault(char.IsLetterOrDigit); return first == default ? "?" : char.ToUpperInvariant(first).ToString(); } }
    public System.Windows.Media.Brush TileBrush => ProgramIcons.TileFor(Name);
    private System.Windows.Media.ImageSource? icon;
    public System.Windows.Media.ImageSource? Icon { get => icon; internal set { icon = value; PropertyChanged?.Invoke(this, new(nameof(Icon))); PropertyChanged?.Invoke(this, new(nameof(HasIcon))); } }
    public bool HasIcon => icon != null;
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed class ShaderCacheRow(ShaderCacheInfo info, Action onChanged) : INotifyPropertyChanged
{
    internal ShaderCacheInfo Info { get; } = info;
    public string Name => Info.Name;
    public string Detail => $"{Info.Vendor} · {Info.FileCount:N0} file{(Info.FileCount == 1 ? "" : "s")} · {Info.FolderPath}";
    public string SizeLabel => InstalledProgram.FormatBytes(Info.Bytes);
    private bool isChecked = true;
    public bool Checked
    {
        get => isChecked;
        set { if (isChecked == value) return; isChecked = value; PropertyChanged?.Invoke(this, new(nameof(Checked))); onChanged(); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed class PowerPlanRow(PowerPlanInfo info) : INotifyPropertyChanged
{
    internal PowerPlanInfo Info { get; } = info;
    public string Guid => Info.Guid;
    public string Name => Info.Name;
    private bool active = info.IsActive;
    public bool IsActive { get => active; set { if (active == value) return; active = value; PropertyChanged?.Invoke(this, new(nameof(IsActive))); PropertyChanged?.Invoke(this, new(nameof(CanSwitch))); } }
    public bool CanSwitch => !active;
    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class MainWindow
{
    internal static Func<IMemoryInspectorSystem> MemoryInspectorFactory = () => new RealMemoryInspectorSystem();
    // Tests install a fake; the real tool scans and cleans through this window's cleanup engine.
    internal static Func<IGpuToolsSystem>? GpuToolsFactory;
    internal static Func<IPowerToolsSystem> PowerToolsFactory = () => new RealPowerToolsSystem();

    private IMemoryInspectorSystem? memoryInspectorSystem;
    private IGpuToolsSystem? gpuToolsSystem;
    private IPowerToolsSystem? powerToolsSystem;
    private IMemoryInspectorSystem MemoryInspector => memoryInspectorSystem ??= MemoryInspectorFactory();
    private IGpuToolsSystem GpuTools => gpuToolsSystem ??= GpuToolsFactory?.Invoke() ?? new RealGpuToolsSystem(engine);
    private IPowerToolsSystem PowerTools => powerToolsSystem ??= PowerToolsFactory();

    private List<MemoryAppRow> ramApps = [];
    private Dictionary<string, long>? ramLastLook;
    private DateTime ramLastLookAt;
    private CancellationTokenSource? ramCancel;
    private bool ramLoaded;

    private List<ShaderCacheRow> shaderRows = [];
    private CancellationTokenSource? gpuCancel;
    private bool gpuLoaded;

    private List<PowerPlanRow> powerPlanRows = [];
    private List<WakeTimerInfo> wakeTimers = [];
    private CancellationTokenSource? powerCancel;
    private string? previousPowerPlanGuid;
    private bool powerLoaded;

    internal IReadOnlyList<MemoryAppRow> RamAppRows => ramApps;
    internal IReadOnlyList<ShaderCacheRow> GpuShaderRows => shaderRows;
    internal IReadOnlyList<PowerPlanRow> CpuPowerPlanRows => powerPlanRows;
    internal IReadOnlyList<WakeTimerInfo> CpuWakeTimers => wakeTimers;

    // ----- C1. Memory (Phase 4F) -----

    private void RamLeaks_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        if (!ramLoaded && ramCancel == null) _ = RefreshRamLeaksAsync();
    }

    // The list shows the apps that use the most; a search finds any other. Apps worth a look are always shown.
    internal const int RamShownCount = 25;

    // One app = the same program file (and the same protection, so a copy run by another account is its own row); unreadable ones by name.
    private static string RamGroupKey(ProcessLeakInfo part) => (part.Path ?? part.Name) + (part.IsProtected ? "|" + part.LockReason : "");

    private void RamRefresh_Click(object sender, RoutedEventArgs e) => _ = RefreshRamLeaksAsync();
    internal async Task RefreshRamLeaksAsync()
    {
        if (ramCancel != null) return;
        ramCancel = new CancellationTokenSource();
        RamRefreshButton.IsEnabled = false;
        RamWait.Begin("Measuring memory", 4, "Windows memory and each program");
        RamWait.AllowCancel(() => ramCancel?.Cancel());
        try
        {
            var snap = await MemoryInspector.SnapshotAsync(ramCancel.Token);
            ramLoaded = true;
            // "Check again" compares with the last look (no timer: only when the person asks) and marks what grew by the written rule.
            var previous = ramLastLook;
            ramApps = snap.Processes.GroupBy(RamGroupKey, StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    var parts = group.ToList();
                    long bytes = parts.Sum(part => part.WorkingSetBytes);
                    long? grew = previous != null && previous.TryGetValue(group.Key, out long before) && MemoryRules.Grew(before, bytes) ? bytes - before : null;
                    string name = parts.Select(part => part.AppName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? parts[0].Name;
                    return new MemoryAppRow(group.Key, name, parts, grew);
                })
                .OrderByDescending(row => row.Bytes).ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            string compared = previous != null ? $" · compared with {ramLastLookAt:HH:mm:ss}" : "";
            ramLastLook = ramApps.ToDictionary(row => row.Key, row => row.Bytes, StringComparer.OrdinalIgnoreCase);
            ramLastLookAt = DateTime.Now;

            int used = MemoryRules.UsedPercent(snap);
            bool tight = used >= MemoryRules.TightPercent;
            RamVerdict.Text = MemoryRules.Verdict(snap, ramApps.Select(row => row.Bytes).ToList());
            RamVerdict.SetResourceReference(TextBlock.ForegroundProperty, tight ? "MeterWarnBrush" : "HeadingBrush");
            RamInUseValue.Text = InstalledProgram.FormatBytes(snap.InUseBytes);
            RamInUseNote.Text = $"of {InstalledProgram.FormatBytes(snap.TotalBytes)} · {used} %";
            RamStandbyValue.Text = InstalledProgram.FormatBytes(snap.StandbyBytes);
            RamStandbyNote.Text = "Windows gives it back when needed";
            int look = ramApps.Count(row => row.WorthALook);
            RamLeaksValue.Text = $"{look:N0}";
            RamLeaksValue.SetResourceReference(TextBlock.ForegroundProperty, look > 0 ? "MeterWarnBrush" : "HeadingBrush");
            RamLeaksNote.Text = look == 0 ? "Nothing unusual" : "Growing, or holding a lot";
            // Owner's plan: "Free cached memory" only in administrator mode.
            RamTrimStandbyButton.Visibility = MemoryInspector.IsAdministrator ? Visibility.Visible : Visibility.Collapsed;
            RamTrimStandbyHelp.Visibility = RamTrimStandbyButton.Visibility;
            RamSummaryCard.Summary = MemorySummaryOf(ramApps, tight);
            ApplyRamFilter();
            RamSummary.Text = $"Looked at {DateTime.Now:HH:mm:ss}{compared} · {ramApps.Count:N0} programs";
            await RamWait.FinishAsync();
        }
        catch (OperationCanceledException) { RamWait.Cancel(); RamSummary.Text = "Stopped before it finished. Nothing was changed."; }
        finally
        {
            ramCancel?.Dispose();
            ramCancel = null;
            RamRefreshButton.IsEnabled = true;
        }
    }

    private void RamSearch_Changed(object sender, TextChangedEventArgs e) => ApplyRamFilter();

    private void ApplyRamFilter()
    {
        string q = (RamSearch.Text ?? "").Trim();
        List<MemoryAppRow> shown = q.Length > 0
            ? ramApps.Where(r => r.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) || r.Parts.Any(p => p.Name.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList()
            : ramApps.Where((row, index) => index < RamShownCount || row.WorthALook).ToList();
        RamProcessesList.ItemsSource = shown;
        FillIcons(shown.Where(row => row.Icon == null).ToList(), row => ProgramIcons.ForFile(row.IconFile), (row, icon) => row.Icon = icon);
        RamEmpty.Visibility = ramLoaded && shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RamMore.Text = $"Showing the {shown.Count:N0} that use the most, of {ramApps.Count:N0} programs. Type a name to find another.";
        RamMore.Visibility = q.Length == 0 && shown.Count < ramApps.Count ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowRamStatus(string message)
    {
        RamStatus.Text = message;
        RamStatus.Visibility = Visibility.Visible;
    }

    private async void RamTrimStandby_Click(object sender, RoutedEventArgs e)
    {
        if (toolActionBusy || !MemoryInspector.IsAdministrator) return;   // the button only shows in administrator mode
        toolActionBusy = true;
        try
        {
            if (!await AskConsent("Free cached memory?",
                "Asks Windows to empty the memory it keeps for files it may open again. Nothing is closed, and Windows fills it again as you use your PC. It rarely helps, because Windows gives cached memory back by itself.",
                "Free cached memory", "Cancel")) return;

            RamWait.Begin("Freeing cached memory", 2, "Asking Windows to empty it");
            RamWait.MustFinish("Windows does this in one step, so it can't be stopped halfway.");
            var result = await MemoryInspector.TrimStandbyCacheAsync(CancellationToken.None);
            if (result.Ok) await RamWait.FinishAsync(); else RamWait.Cancel();
            ShowRamStatus(result.Message);
            AppendToolLog("memory-inspector.log", new { at = DateTimeOffset.Now, action = "free-cached", ok = result.Ok, message = result.Message });
            if (result.Ok) await RefreshRamLeaksAsync();
        }
        finally { toolActionBusy = false; }
    }

    private void RamFree_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is MemoryAppRow row) _ = FreeRamAppAsync(row); }
    private void RamClose_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is MemoryAppRow row) _ = CloseRamAppAsync(row, reopen: false); }
    private void RamReopen_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is MemoryAppRow row) _ = CloseRamAppAsync(row, reopen: true); }

    // Free its idle memory: the same safe request Boost makes, for this one app. Nothing closes, so it does not ask first; the line says what happened.
    internal async Task FreeRamAppAsync(MemoryAppRow row)
    {
        if (toolActionBusy || row.Locked) return;
        toolActionBusy = true;
        try
        {
            var result = await MemoryInspector.FreeIdleMemoryAsync(row.Name, row.Parts, CancellationToken.None);
            ShowRamStatus(result.Message);
            AppendToolLog("memory-inspector.log", new { at = DateTimeOffset.Now, action = "free-idle", app = row.Name, ok = result.Ok });
        }
        finally { toolActionBusy = false; }
    }

    // Close, or Close and reopen (apps with a window only): always asks first and says that unsaved work is lost. Hush never closes anything by itself.
    internal async Task CloseRamAppAsync(MemoryAppRow row, bool reopen)
    {
        if (toolActionBusy || row.Locked || reopen && !row.HasWindow) return;
        toolActionBusy = true;
        try
        {
            if (!await AskConsent(reopen ? $"Close and reopen {row.Name}?" : $"Close {row.Name}?",
                reopen
                    ? $"Hush asks {row.Name} to close, ends what is left after a moment, then starts it again. Unsaved work in it is lost. This usually clears a program that holds too much."
                    : $"Hush asks {row.Name} to close and ends what is left after a moment. Closing frees what it uses. Unsaved work in it is lost.",
                reopen ? "Close and reopen" : "Close", "Cancel")) return;
            var result = await MemoryInspector.CloseAppAsync(row.Name, row.Parts, reopen, CancellationToken.None);
            ShowRamStatus(result.Message);
            if (result.Ok) await RefreshRamLeaksAsync();
        }
        finally { toolActionBusy = false; }
    }

    // ----- C2. GPU & Shaders -----

    private void GpuShaders_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        if (!gpuLoaded && gpuCancel == null) _ = ScanGpuShadersAsync();
    }

    private void GpuRefresh_Click(object sender, RoutedEventArgs e) => _ = ScanGpuShadersAsync();
    internal async Task ScanGpuShadersAsync()
    {
        if (gpuCancel != null) return;
        gpuCancel = new CancellationTokenSource();
        GpuRefreshButton.IsEnabled = false;
        GpuWait.Begin("Looking for shader caches", 5, "Graphics and game shader caches");
        GpuWait.AllowCancel(() => gpuCancel?.Cancel());
        try
        {
            var caches = await GpuTools.ScanCachesAsync(gpuCancel.Token);
            gpuLoaded = true;
            shaderRows = caches.Select(c => new ShaderCacheRow(c, UpdateGpuButton)).ToList();
            GpuCachesList.ItemsSource = shaderRows;
            GpuEmpty.Visibility = shaderRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            long total = shaderRows.Sum(r => r.Info.Bytes);
            GpuSummary.Text = shaderRows.Count == 0
                ? "No GPU shader caches found"
                : $"{InstalledProgram.FormatBytes(total)} across {shaderRows.Count:N0} cache location{(shaderRows.Count == 1 ? "" : "s")}";
            UpdateGpuButton();
            await GpuWait.FinishAsync();
        }
        catch (OperationCanceledException) { GpuWait.Cancel(); GpuSummary.Text = "Stopped before it finished. Nothing was changed."; }
        finally
        {
            gpuCancel?.Dispose();
            gpuCancel = null;
            GpuRefreshButton.IsEnabled = true;
        }
    }

    private void UpdateGpuButton()
    {
        long selectedBytes = shaderRows.Where(r => r.Checked).Sum(r => r.Info.Bytes);
        GpuClearButton.IsEnabled = shaderRows.Any(r => r.Checked);
        GpuClearButton.Content = selectedBytes > 0
            ? $"Clear Selected Caches ({InstalledProgram.FormatBytes(selectedBytes)})"
            : "Clear Selected Caches";
    }

    private async void GpuClear_Click(object sender, RoutedEventArgs e)
    {
        if (toolActionBusy) return;
        var chosen = shaderRows.Where(r => r.Checked).Select(r => r.Info).ToList();
        if (chosen.Count == 0) return;
        toolActionBusy = true;
        try
        {
            if (!await AskConsent($"Clear {chosen.Count} shader cache{(chosen.Count == 1 ? "" : "s")}?",
                "Clearing shader caches can fix game stutter after a driver update. Games will briefly rebuild shaders on next launch. Close games before clearing.",
                "Clear Selected Caches", "Cancel")) return;

            using var cts = new CancellationTokenSource();
            GpuWait.Begin($"Clearing {chosen.Count} shader cache{(chosen.Count == 1 ? "" : "s")}", 6, chosen.Select(cache => cache.Name).ToArray());
            GpuWait.AllowCancel(cts.Cancel);
            ShaderClearResult result;
            try { result = await GpuTools.ClearCachesAsync(chosen, cts.Token); }
            catch (OperationCanceledException) { result = new(0, 0, 0, "Stopped before anything was cleared."); }
            if (cts.IsCancellationRequested) GpuWait.Cancel(); else await GpuWait.FinishAsync();
            GpuStatus.Text = cts.IsCancellationRequested && result.DeletedFiles > 0 ? "Stopped. " + result.Message + " The rest was left as it was." : result.Message;
            GpuStatus.Visibility = Visibility.Visible;
            AppendToolLog("gpu-shaders.log", new { at = DateTimeOffset.Now, deleted = result.DeletedFiles, skipped = result.SkippedFiles, freed = result.FreedBytes });
            await ScanGpuShadersAsync();
        }
        finally { toolActionBusy = false; }
    }

    private async void GpuRestartDriver_Click(object sender, RoutedEventArgs e)
    {
        if (toolActionBusy) return;
        toolActionBusy = true;
        try
        {
            if (!await AskConsent("Restart graphics driver?",
                "Sends Windows' graphics driver reset shortcut (Win+Ctrl+Shift+B). Your screen will flicker black for 1–2 seconds and nothing is closed.",
                "Restart Graphics Driver", "Cancel")) return;

            using var cts = new CancellationTokenSource();
            bool ok = await GpuTools.RestartGraphicsDriverAsync(cts.Token);
            GpuStatus.Text = ok
                ? "Graphics driver reset signal sent."
                : "Could not send the graphics driver reset signal.";
            GpuStatus.Visibility = Visibility.Visible;
            AppendToolLog("gpu-shaders.log", new { at = DateTimeOffset.Now, action = "restart-driver", ok });
        }
        finally { toolActionBusy = false; }
    }

    // ----- C3. CPU & Power -----

    private void CpuPower_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        if (!powerLoaded && powerCancel == null) _ = RefreshCpuPowerAsync();
    }

    private void PowerRefresh_Click(object sender, RoutedEventArgs e) => _ = RefreshCpuPowerAsync();
    internal async Task RefreshCpuPowerAsync()
    {
        if (powerCancel != null) return;
        powerCancel = new CancellationTokenSource();
        PowerRefreshButton.IsEnabled = false;
        PowerWait.Begin("Reading power settings", 3, "Power plans and wake timers");
        PowerWait.AllowCancel(() => powerCancel?.Cancel());
        try
        {
            var snap = await PowerTools.ReadAsync(powerCancel.Token);
            powerLoaded = true;
            powerPlanRows = snap.Plans.Select(p => new PowerPlanRow(p)).ToList();
            PowerPlansList.ItemsSource = powerPlanRows;
            wakeTimers = snap.WakeTimers.ToList();
            PowerWakeList.ItemsSource = wakeTimers;
            PowerWakeEmpty.Text = snap.WakeNote ?? "No active wake timers found.";
            PowerWakeEmpty.Visibility = wakeTimers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            var active = powerPlanRows.FirstOrDefault(p => p.IsActive);
            var hushPlan = powerPlanRows.FirstOrDefault(p => p.Name.Equals(RealPowerToolsSystem.HushUltimatePlanName, StringComparison.OrdinalIgnoreCase));
            HushPowerPlanButton.Content = hushPlan == null ? "Create & Activate" : (hushPlan.IsActive ? "Active" : "Activate");
            HushPowerPlanButton.IsEnabled = hushPlan?.IsActive != true;
            CpuPowerSummary.Text = active != null
                ? $"Active plan: {active.Name} · {wakeTimers.Count:N0} wake timer{(wakeTimers.Count == 1 ? "" : "s")}"
                : $"{wakeTimers.Count:N0} wake timer{(wakeTimers.Count == 1 ? "" : "s")}";
            await PowerWait.FinishAsync();
        }
        catch (OperationCanceledException) { PowerWait.Cancel(); CpuPowerSummary.Text = "Stopped before it finished. Nothing was changed."; }
        finally
        {
            powerCancel?.Dispose();
            powerCancel = null;
            PowerRefreshButton.IsEnabled = true;
        }
    }

    private async void PowerPlanSelect_Click(object sender, RoutedEventArgs e)
    {
        if (toolActionBusy || (sender as FrameworkElement)?.Tag is not PowerPlanRow chosen || chosen.IsActive) return;
        toolActionBusy = true;
        try
        {
            if (!await AskConsent($"Switch to {chosen.Name}?",
                $"Changes your active Windows power plan to {chosen.Name}. You can switch back with Undo at any time.",
                "Switch Plan", "Cancel")) return;

            string? currentGuid = powerPlanRows.FirstOrDefault(p => p.IsActive)?.Guid;
            using var cts = new CancellationTokenSource();
            var result = await PowerTools.SetActivePlanAsync(chosen.Guid, cts.Token);
            if (result.Ok)
            {
                previousPowerPlanGuid ??= currentGuid;
                foreach (var plan in powerPlanRows) plan.IsActive = plan.Guid == chosen.Guid;
                PowerUndoButton.Visibility = previousPowerPlanGuid != null && previousPowerPlanGuid != chosen.Guid ? Visibility.Visible : Visibility.Collapsed;
                CpuPowerSummary.Text = $"Active plan: {chosen.Name} · {wakeTimers.Count:N0} wake timer{(wakeTimers.Count == 1 ? "" : "s")}";
                AppendToolLog("power-tools.log", new { at = DateTimeOffset.Now, plan = chosen.Name, guid = chosen.Guid });
            }
            PowerStatus.Text = result.Message;
            PowerStatus.Visibility = Visibility.Visible;
        }
        finally { toolActionBusy = false; }
    }

    private async void HushPowerPlan_Click(object sender, RoutedEventArgs e)
    {
        if (toolActionBusy) return;
        toolActionBusy = true;
        try
        {
            if (!await AskConsent("Activate Hush Ultimate Performance Plan?",
                "Creates (if needed) and activates the Hush Ultimate Performance Plan: 100% min/max CPU, zero core parking, aggressive boost, and no USB/PCIe/disk sleep throttling. You can switch back with Undo Switch at any time.",
                "Activate Hush Plan", "Cancel")) return;

            string? currentGuid = powerPlanRows.FirstOrDefault(p => p.IsActive)?.Guid;
            PowerWait.Begin("Setting up the Hush power plan", 4, "Creating the plan and its settings", "Switching to it");
            PowerWait.MustFinish("Setting up a power plan must finish once it has started, so the plan is complete.");
            var result = await PowerTools.CreateAndActivateHushUltimatePlanAsync(CancellationToken.None);
            if (result.Ok) await PowerWait.FinishAsync(); else PowerWait.Cancel();
            if (result.Ok)
            {
                previousPowerPlanGuid ??= currentGuid;
                powerLoaded = false;
                await RefreshCpuPowerAsync();
                PowerUndoButton.Visibility = previousPowerPlanGuid != null && previousPowerPlanGuid != result.ActiveGuid ? Visibility.Visible : Visibility.Collapsed;
                AppendToolLog("power-tools.log", new { at = DateTimeOffset.Now, plan = RealPowerToolsSystem.HushUltimatePlanName, guid = result.ActiveGuid });
            }
            PowerStatus.Text = result.Message;
            PowerStatus.Visibility = Visibility.Visible;
        }
        finally { toolActionBusy = false; }
    }

    private async void PowerUndo_Click(object sender, RoutedEventArgs e)
    {
        if (toolActionBusy || previousPowerPlanGuid is not string prev) return;
        toolActionBusy = true;
        try
        {
            using var cts = new CancellationTokenSource();
            var result = await PowerTools.SetActivePlanAsync(prev, cts.Token);
            if (result.Ok)
            {
                foreach (var plan in powerPlanRows) plan.IsActive = plan.Guid == prev;
                var hushPlan = powerPlanRows.FirstOrDefault(p => p.Name.Equals(RealPowerToolsSystem.HushUltimatePlanName, StringComparison.OrdinalIgnoreCase));
                HushPowerPlanButton.Content = hushPlan == null ? "Create & Activate" : "Activate";
                HushPowerPlanButton.IsEnabled = true;
                var restored = powerPlanRows.FirstOrDefault(p => p.IsActive);
                if (restored != null)
                    CpuPowerSummary.Text = $"Active plan: {restored.Name} · {wakeTimers.Count:N0} wake timer{(wakeTimers.Count == 1 ? "" : "s")}";
                previousPowerPlanGuid = null;
                PowerUndoButton.Visibility = Visibility.Collapsed;
            }
            PowerStatus.Text = result.Ok ? "Restored previous power plan." : result.Message;
            PowerStatus.Visibility = Visibility.Visible;
        }
        finally { toolActionBusy = false; }
    }
}
