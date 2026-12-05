using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Hush;

// Performance > RAM & Leaks, GPU & Shaders, CPU & Power (Phase C, Pro only).
// All reads are on-demand (Refresh button or section expand) — zero background polling timers.

internal sealed class ProcessLeakRow(ProcessLeakInfo info)
{
    internal ProcessLeakInfo Info { get; } = info;
    public string Name => Info.Name;
    public string Detail => $"{InstalledProgram.FormatBytes(Info.WorkingSetBytes)} · {Info.HandleCount:N0} handles · {Info.GdiObjects:N0} GDI · {Info.UserObjects:N0} User";
    public bool UnusuallyHigh => Info.UnusuallyHigh;
    public Visibility HighVisibility => Info.UnusuallyHigh ? Visibility.Visible : Visibility.Collapsed;
    public bool CanEnd => !Info.IsProtected && Info.StartTime != null;
    public Visibility EndVisibility => CanEnd ? Visibility.Visible : Visibility.Collapsed;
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

    private List<ProcessLeakRow> ramRows = [];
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

    internal IReadOnlyList<ProcessLeakRow> RamProcessRows => ramRows;
    internal IReadOnlyList<ShaderCacheRow> GpuShaderRows => shaderRows;
    internal IReadOnlyList<PowerPlanRow> CpuPowerPlanRows => powerPlanRows;
    internal IReadOnlyList<WakeTimerInfo> CpuWakeTimers => wakeTimers;

    // ----- C1. RAM & Leaks -----

    private void RamLeaks_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        if (!ramLoaded && ramCancel == null) _ = RefreshRamLeaksAsync();
    }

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
            RamInUseValue.Text = InstalledProgram.FormatBytes(snap.InUseBytes);
            RamInUseNote.Text = $"of {InstalledProgram.FormatBytes(snap.TotalBytes)}";
            RamStandbyValue.Text = InstalledProgram.FormatBytes(snap.StandbyBytes);
            RamStandbyNote.Text = $"{InstalledProgram.FormatBytes(snap.AvailableBytes)} available";

            int leaks = snap.Processes.Count(p => p.UnusuallyHigh);
            RamLeaksValue.Text = $"{leaks:N0}";
            RamLeaksValue.SetResourceReference(TextBlock.ForegroundProperty, leaks > 0 ? "MeterWarnBrush" : "GoodBrush");
            RamLeaksNote.Text = leaks == 0 ? "No unusual counts" : $"{leaks:N0} process{(leaks == 1 ? "" : "es")} to inspect";

            ramRows = snap.Processes.Select(p => new ProcessLeakRow(p)).ToList();
            ApplyRamFilter();
            RamSummary.Text = $"{InstalledProgram.FormatBytes(snap.InUseBytes)} in use · {InstalledProgram.FormatBytes(snap.StandbyBytes)} standby";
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
        var filtered = q.Length == 0 ? ramRows : ramRows.Where(r => r.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        RamProcessesList.ItemsSource = filtered;
        RamEmpty.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RamTrimStandby_Click(object sender, RoutedEventArgs e)
    {
        if (toolActionBusy) return;
        toolActionBusy = true;
        try
        {
            if (!MemoryInspector.IsAdministrator)
            {
                if (!await AskConsent("Restart as administrator?",
                    "Clearing Windows' standby memory list needs administrator mode. Hush restarts with Windows' own permission prompt; open Performance → RAM & Leaks again after the restart.\n\nNothing has been changed.",
                    "Restart as administrator", "Cancel")) return;
                if (await Task.Run(() => ElevatedLauncher(""))) { ExitForRestart(); return; }
                return;
            }

            if (!await AskConsent("Trim standby cache?",
                "Clears Windows' cached file standby list. Useful if a game stutters from standby cache issues; Windows refills it naturally during normal use.",
                "Trim Standby Cache", "Cancel")) return;

            RamWait.Begin("Clearing the standby list", 2, "Asking Windows to clear it");
            RamWait.MustFinish("Windows does this in one step, so it can't be stopped halfway.");
            var result = await MemoryInspector.TrimStandbyCacheAsync(CancellationToken.None);
            if (result.Ok) await RamWait.FinishAsync(); else RamWait.Cancel();
            RamStatus.Text = result.Message;
            RamStatus.Visibility = Visibility.Visible;
            AppendToolLog("memory-inspector.log", new { at = DateTimeOffset.Now, action = "trim-standby", ok = result.Ok, message = result.Message });
            if (result.Ok) await RefreshRamLeaksAsync();
        }
        finally { toolActionBusy = false; }
    }

    private async void RamEndProcess_Click(object sender, RoutedEventArgs e)
    {
        if (toolActionBusy || (sender as FrameworkElement)?.Tag is not ProcessLeakRow row || !row.CanEnd) return;
        toolActionBusy = true;
        try
        {
            if (!await AskConsent($"End {row.Name}?",
                $"{row.Name} will be closed. Unsaved work in that app may be lost.",
                "End Process", "Cancel")) return;

            using var cts = new CancellationTokenSource();
            var result = await MemoryInspector.EndProcessAsync(row.Info.ProcessId, row.Name, row.Info.StartTime, cts.Token);
            RamStatus.Text = result.Message;
            RamStatus.Visibility = Visibility.Visible;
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
