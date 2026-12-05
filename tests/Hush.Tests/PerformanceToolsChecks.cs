using System.IO;
using System.Windows;
using System.Windows.Controls;
using Hush;

// Performance > Memory (Phase 4F), GPU & Shaders, CPU & Power (Phase C): fakes and temp-folder fixtures only.
internal static class PerformanceToolsChecks
{
    internal sealed class FakeMemoryInspector : IMemoryInspectorSystem
    {
        public bool Admin = true;
        public List<string> Calls = [];
        // Phase 4F: two parts of one browser-like app (one with a window), a program holding many open items, a quiet helper and a locked one.
        public MemorySnapshot Snapshot = new(
            32L << 30,
            14L << 30,
            6L << 30,
            18L << 30,
            [
                new(4001, "LeakyApp", 1500L << 20, 24000, 420, 180, false, DateTime.UtcNow, @"C:\Apps\leaky.exe", true, "Leaky App"),
                new(4002, "NormalApp", 400L << 20, 6200, 45, 22, false, DateTime.UtcNow, @"C:\Apps\normal.exe", true, "Normal App"),
                new(4003, "NormalApp", 300L << 20, 900, 0, 0, false, DateTime.UtcNow, @"C:\Apps\normal.exe", false, "Normal App"),
                new(4004, "TrayHelper", 90L << 20, 300, 0, 0, false, DateTime.UtcNow, @"C:\Apps\tray.exe", false, "Tray Helper"),
                new(4, "System", 200L << 20, 1200, 0, 0, true, null, null, false, "System", "Part of Windows"),
            ]);
        public bool IsAdministrator => Admin;
        public Task<MemorySnapshot> SnapshotAsync(CancellationToken token) { Calls.Add("snapshot"); return Task.FromResult(Snapshot); }
        public Task<MemoryActionResult> EndProcessAsync(int processId, string name, DateTime? startTime, CancellationToken token)
        {
            Calls.Add($"end:{name}");
            return Task.FromResult(new MemoryActionResult(true, $"Closed {name}."));
        }
        public Task<MemoryActionResult> TrimStandbyCacheAsync(CancellationToken token)
        {
            Calls.Add("trim-standby");
            return Task.FromResult(new MemoryActionResult(true, "Cached memory freed. Windows fills it again as you use your PC."));
        }
        public Task<MemoryActionResult> FreeIdleMemoryAsync(string appName, IReadOnlyList<ProcessLeakInfo> parts, CancellationToken token)
        {
            Calls.Add($"free:{appName}:{parts.Count}");
            return Task.FromResult(new MemoryActionResult(true, $"Windows set 300 MB of {appName}'s idle memory aside."));
        }
        public Task<MemoryActionResult> CloseAppAsync(string appName, IReadOnlyList<ProcessLeakInfo> parts, bool reopen, CancellationToken token)
        {
            Calls.Add($"{(reopen ? "reopen" : "close")}:{appName}:{parts.Count}");
            return Task.FromResult(new MemoryActionResult(true, reopen ? $"Closed {appName} and started it again." : $"Closed {appName}."));
        }
    }

    internal sealed class FakeGpuTools : IGpuToolsSystem
    {
        public List<string> Calls = [];
        public List<ShaderCacheInfo> Caches =
        [
            new("nv-dx", "NVIDIA", "NVIDIA DirectX Cache", @"C:\Users\Demo\AppData\Local\NVIDIA\DXCache", 420L << 20, 184),
            new("dx-cache", "DirectX", "DirectX Shader Cache", @"C:\Users\Demo\AppData\Local\D3DSCache", 95L << 20, 42),
        ];
        public Task<IReadOnlyList<ShaderCacheInfo>> ScanCachesAsync(CancellationToken token) { Calls.Add("scan"); return Task.FromResult<IReadOnlyList<ShaderCacheInfo>>(Caches.ToList()); }
        public Task<ShaderClearResult> ClearCachesAsync(IReadOnlyList<ShaderCacheInfo> selected, CancellationToken token)
        {
            Calls.Add("clear:" + selected.Count);
            long freed = selected.Sum(c => c.Bytes);
            int files = selected.Sum(c => c.FileCount);
            Caches.RemoveAll(c => selected.Any(s => s.Id == c.Id));
            return Task.FromResult(new ShaderClearResult(files, 0, freed, $"Cleared {files:N0} shader cache files ({InstalledProgram.FormatBytes(freed)} freed)."));
        }
        public Task<bool> RestartGraphicsDriverAsync(CancellationToken token) { Calls.Add("restart-driver"); return Task.FromResult(true); }
    }

    internal sealed class FakePowerTools : IPowerToolsSystem
    {
        public List<string> Calls = [];
        public PowerSnapshot Snapshot = new(
            [
                new("381b4222-f694-41f0-9685-ff5bb260df2e", "Balanced", true),
                new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", "High performance", false),
                new("a1841308-3541-4fab-bc81-f71556f20b4a", "Power saver", false),
            ],
            [
                new(@"Task Scheduler \Microsoft\Windows\UpdateOrchestrator\Schedule Scan", "PROCESS", "03:15:00 AM 11/27/2026", "Scheduled maintenance"),
            ]);
        public Task<PowerSnapshot> ReadAsync(CancellationToken token) { Calls.Add("read"); return Task.FromResult(Snapshot); }
        public Task<PowerActionResult> SetActivePlanAsync(string guid, CancellationToken token)
        {
            Calls.Add("set:" + guid);
            return Task.FromResult(new PowerActionResult(true, "Power plan switched.", guid));
        }
        public Task<PowerActionResult> CreateAndActivateHushUltimatePlanAsync(CancellationToken token)
        {
            Calls.Add("hush-ultimate");
            const string hushGuid = "11111111-2222-3333-4444-555555555555";
            var plans = Snapshot.Plans.Select(p => p with { IsActive = false }).ToList();
            if (!plans.Any(p => p.Guid == hushGuid))
                plans.Insert(0, new PowerPlanInfo(hushGuid, RealPowerToolsSystem.HushUltimatePlanName, true));
            Snapshot = Snapshot with { Plans = plans };
            return Task.FromResult(new PowerActionResult(true, $"{RealPowerToolsSystem.HushUltimatePlanName} is now active.", hushGuid));
        }
    }

    internal static void RunEngine(string fixture, Action<bool, string> check)
    {
        // Shader cache scanner + deleter on temp folder fixture
        string root = Path.Combine(fixture, "shader-fixture-" + Guid.NewGuid().ToString("N"));
        string nv = Path.Combine(root, "NVIDIA", "DXCache");
        Directory.CreateDirectory(nv);
        File.WriteAllBytes(Path.Combine(nv, "shader1.bin"), new byte[4096]);
        File.WriteAllBytes(Path.Combine(nv, "shader2.bin"), new byte[2048]);
        string other = Path.Combine(root, "Other");
        Directory.CreateDirectory(other);
        File.WriteAllBytes(Path.Combine(other, "keep.bin"), new byte[1024]);
        try
        {
            // The tool goes through the cleanup engine: only the shader categories are scanned, and cleaning is the engine's re-checked delete.
            var engine = new CleanupEngine(
            [
                new(nv, "NVIDIA shader cache", CleanupKind.Cache, TimeSpan.Zero, Category: "NvidiaShader"),
                new(other, "Some other cache", CleanupKind.Cache, TimeSpan.Zero, Category: "Cache"),
            ], dataDirectory: Path.Combine(root, "engine-data"));
            var found = RealGpuToolsSystem.Scan(engine, CancellationToken.None);
            check(found.Count == 1 && found[0].FileCount == 2 && found[0].Bytes == 6144 && found[0].Vendor == "NVIDIA",
                "GPU & Shaders scans only the engine's shader cache locations");
            var cleared = RealGpuToolsSystem.Clear(engine, found, CancellationToken.None);
            check(cleared.DeletedFiles == 2 && cleared.FreedBytes == 6144 && Directory.GetFiles(nv).Length == 0 && File.Exists(Path.Combine(other, "keep.bin"))
                && Directory.GetFiles(Path.Combine(root, "engine-data", "Logs"), "cleanup-*.jsonl").Length == 1,
                "GPU & Shaders cleans through the engine (audit log written) and touches nothing else");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }

        // PowerCfg parsers
        string sampleList = """
            Existing Power Schemes (* Active)
            -----------------------------------
            Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced) *
            Power Scheme GUID: 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c  (High performance)
            """;
        var plans = RealPowerToolsSystem.ParsePlans(sampleList);
        var translated = RealPowerToolsSystem.ParsePlans("GUID del esquema de energía: 381b4222-f694-41f0-9685-ff5bb260df2e  (Equilibrado (recomendado)) *");
        check(plans.Count == 2 && plans[0].IsActive && plans[0].Name == "Balanced" && !plans[1].IsActive && plans[1].Name == "High performance"
            && translated.Count == 1 && translated[0].IsActive && translated[0].Name == "Equilibrado (recomendado)",
            "PowerTools parses powercfg /list plans and the active marker, also on translated Windows");

        string sampleWake = """
            Timer set by [PROCESS] \Device\HarddiskVolume3\Windows\System32\MoUsoCoreWorker.exe expires at 04:00:00 AM on 11/27/2026.
              Reason: Windows Update
            """;
        var wakes = RealPowerToolsSystem.ParseWakeTimers(sampleWake);
        check(wakes.Count == 1 && wakes[0].Reason == "Windows Update" && wakes[0].Type == "PROCESS"
            && wakes[0].Owner.EndsWith("MoUsoCoreWorker.exe") && wakes[0].ExpiresAt == "04:00:00 AM 11/27/2026",
            "PowerTools splits each wake timer into who set it, when it fires and why");
        check(RealPowerToolsSystem.WakeAnswerIsEmpty("There are no active wake timers in the system.") && !RealPowerToolsSystem.WakeAnswerIsEmpty("Zeitgeber gesetzt von ..."),
            "An answer Hush cannot read is never shown as \"no wake timers\"");
        check(RealPowerToolsSystem.ParseDuplicatedGuid("Power Scheme GUID: aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee  (Ultimate Performance)") == "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
            "PowerTools parses duplicated scheme GUID from powercfg /duplicatescheme");
    }

    internal static void RunUi(CleanupEngine engine, string fixture, Action<bool, string> check)
    {
        string folder = Path.Combine(fixture, "perf-tools-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var fakeMem = new FakeMemoryInspector();
        var fakeGpu = new FakeGpuTools();
        var fakePower = new FakePowerTools();
        var oldMem = MainWindow.MemoryInspectorFactory;
        var oldGpu = MainWindow.GpuToolsFactory;
        var oldPower = MainWindow.PowerToolsFactory;
        MainWindow.MemoryInspectorFactory = () => fakeMem;
        MainWindow.GpuToolsFactory = () => fakeGpu;
        MainWindow.PowerToolsFactory = () => fakePower;
        var window = new MainWindow(engine, preferencesPath: Path.Combine(folder, "preferences.json")) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var root = (FrameworkElement)window.Content;
            T Find<T>(string name) where T : class => (T)window.FindName(name);
            void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

            Click("ToolsButton");
            UiLayoutChecks.PumpUntil(() => !window.IsPageTransitioning);

            // C1. Memory (Phase 4F): one row per app, a verdict on top, plain words, Check again marks what grew, actions per app.
            window.ShowTool("RamLeaks");
            UiLayoutChecks.PumpUntil(() => window.RamAppRows.Count == 4);
            var normal = window.RamAppRows.Single(r => r.Name == "Normal App");
            var leaky = window.RamAppRows.Single(r => r.Name == "Leaky App");
            var system = window.RamAppRows.Single(r => r.Name == "System");
            var tray = window.RamAppRows.Single(r => r.Name == "Tray Helper");
            check(window.OpenToolCategory == "Performance" && normal.Parts.Count == 2 && normal.Bytes == 700L << 20 && leaky.ManyItems && leaky.WorthALook && !normal.ManyItems
                && system.Locked && system.LockVisibility == Visibility.Visible && system.ActionsVisibility == Visibility.Collapsed && system.BadgeText == "Leave it",
                "Memory groups the parts of one app into one row, marks only unusually many open items (6,200 is normal), and locks Windows' own");
            check(Find<TextBlock>("RamVerdict").Text == "Memory is fine: 44 % used"
                && leaky.Note.Contains("unusual number of open items", StringComparison.Ordinal) && !leaky.Note.Contains("handle", StringComparison.OrdinalIgnoreCase)
                && !leaky.Note.Contains("GDI", StringComparison.Ordinal) && !leaky.Detail.Contains("handle", StringComparison.OrdinalIgnoreCase),
                "Memory gives one verdict line on top and plain words instead of handles and GDI" + $" (verdict \"{Find<TextBlock>("RamVerdict").Text}\")");
            check(normal.ReopenVisibility == Visibility.Visible && tray.ReopenVisibility == Visibility.Collapsed && tray.ActionsVisibility == Visibility.Visible
                && Find<Button>("RamTrimStandbyButton").Visibility == Visibility.Visible && Find<SummaryCard>("RamSummaryCard").Summary is { CanTick: false, Leave.Count: 1, First.Count: 1, Safe.Count: 2 },
                "Close and reopen is offered only for an app with a window; Free cached memory shows in administrator mode; the summary groups by the written rule");
            check(MemoryRules.Verdict(fakeMem.Snapshot with { InUseBytes = 28L << 30 }, [10L << 30, 6L << 30, 4L << 30, 1L << 30]) == "Memory is tight: 88 % used, and 3 programs hold 71 % of it"
                && MemoryRules.Grew(1000L << 20, 1100L << 20) && !MemoryRules.Grew(1000L << 20, 1040L << 20) && !MemoryRules.Grew(4000L << 20, 4300L << 20),
                "Memory is tight from 80 %, naming the share of the three biggest; growth needs 50 MB and a tenth");
            UiLayoutChecks.Wait(600);
            check(Find<Button>("RamRefreshButton").IsEnabled && Find<Button>("RamRefreshButton").Opacity > 0.99,
                "A button disabled and enabled again within a moment (a fast refresh) is drawn fully, never left dim");

            // Check again: what grew since the last look is marked; nothing polls in between.
            var grown = fakeMem.Snapshot.Processes.Select(p => p.ProcessId == 4004 ? p with { WorkingSetBytes = 400L << 20 } : p).ToList();
            fakeMem.Snapshot = fakeMem.Snapshot with { Processes = grown };
            int snapshots = fakeMem.Calls.Count(c => c == "snapshot");
            Click("RamRefreshButton");
            UiLayoutChecks.PumpUntil(() => fakeMem.Calls.Count(c => c == "snapshot") == snapshots + 1 && window.RamAppRows.Any(r => r.Name == "Tray Helper" && r.GrewBy != null));
            var trayAgain = window.RamAppRows.Single(r => r.Name == "Tray Helper");
            check(trayAgain.GrewBy == 310L << 20 && trayAgain.BadgeText == "Grew 310 MB" && window.RamAppRows.Single(r => r.Name == "Normal App").GrewBy == null
                && Find<TextBlock>("RamSummary").Text.Contains("compared with", StringComparison.Ordinal),
                "Check again compares with the last look and marks only what grew");

            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string ramShots)
            {
                window.RamAppRows.Single(r => r.Name == "Leaky App").IsOpen = true;
                UiLayoutChecks.Wait(800);
                Find<FrameworkElement>("ToolFocusCard").BeginAnimation(UIElement.OpacityProperty, null);
                UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(ramShots, "tools-ram-dark.png"));
                var toolsScroll = Find<ScrollViewer>("ToolsScroll");
                toolsScroll.ScrollToVerticalOffset(520); UiLayoutChecks.Wait(300); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(ramShots, "tools-ram-rows-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(ramShots, "tools-ram-rows-light.png"));
                toolsScroll.ScrollToVerticalOffset(0); UiLayoutChecks.Wait(300); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(ramShots, "tools-ram-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }

            // The actions go through the fake only: free asks nothing (nothing closes); close and reopen ask first.
            _ = window.FreeRamAppAsync(window.RamAppRows.Single(r => r.Name == "Normal App"));
            UiLayoutChecks.PumpUntil(() => fakeMem.Calls.Contains("free:Normal App:2") && !window.ToolActionBusy);
            _ = window.CloseRamAppAsync(window.RamAppRows.Single(r => r.Name == "Tray Helper"), reopen: true);   // no window: refused, nothing asked
            UiLayoutChecks.Wait(200);
            bool trayRefused = !fakeMem.Calls.Any(c => c.StartsWith("reopen:Tray", StringComparison.Ordinal)) && Find<FrameworkElement>("ConsentOverlay").Visibility != Visibility.Visible;
            _ = window.CloseRamAppAsync(window.RamAppRows.Single(r => r.Name == "Normal App"), reopen: true);
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible);
            UiLayoutChecks.Wait(340);
            bool askedReopen = Find<TextBlock>("ConsentTitle").Text == "Close and reopen Normal App?";
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => fakeMem.Calls.Contains("reopen:Normal App:2") && !window.ToolActionBusy);
            check(trayRefused && askedReopen && Find<TextBlock>("RamStatus").Text == "Closed Normal App and started it again." && !fakeMem.Calls.Any(c => c.Contains("System", StringComparison.Ordinal)),
                "Free its idle memory acts on all parts of one app; Close and reopen asks first, only for an app with a window, and never touches a locked one");

            Click("RamTrimStandbyButton");
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible);
            UiLayoutChecks.Wait(340);
            check(Find<TextBlock>("ConsentTitle").Text == "Free cached memory?", "Free cached memory asks for consent");
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => fakeMem.Calls.Contains("trim-standby"));
            UiLayoutChecks.PumpUntil(() => !window.ToolActionBusy);   // the steps finish and the list is read again before the next action (Phase 4A)

            // C2. GPU & Shaders
            window.ShowTool("GpuShaders");
            UiLayoutChecks.PumpUntil(() => window.GpuShaderRows.Count == 2);
            check(Find<Button>("GpuClearButton").IsEnabled, "GPU & Shaders lists detected caches and enables Clear Selected Caches");

            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string gpuShots)
            {
                Find<FrameworkElement>("ToolFocusCard").BeginAnimation(UIElement.OpacityProperty, null);
                UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(gpuShots, "tools-gpu-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(gpuShots, "tools-gpu-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }

            Click("GpuClearButton");
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible);
            UiLayoutChecks.Wait(340);
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => fakeGpu.Calls.Contains("clear:2"));
            UiLayoutChecks.PumpUntil(() => !window.ToolActionBusy);

            // C3. CPU & Power
            window.ShowTool("CpuPower");
            UiLayoutChecks.PumpUntil(() => window.CpuPowerPlanRows.Count == 3);
            check(window.CpuWakeTimers.Count == 1 && window.CpuPowerPlanRows[0].IsActive,
                "CPU & Power displays active power plan and wake timers");

            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string cpuShots)
            {
                Find<FrameworkElement>("ToolFocusCard").BeginAnimation(UIElement.OpacityProperty, null);
                UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(cpuShots, "tools-cpu-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(cpuShots, "tools-cpu-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }

            var switchButtons = UiLayoutChecks.Descendants<Button>(Find<ItemsControl>("PowerPlansList")).Where(b => b.Content as string == "Switch" && b.IsVisible).ToList();
            switchButtons[0].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible);
            UiLayoutChecks.Wait(340);
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => window.CpuPowerPlanRows[1].IsActive && Find<Button>("PowerUndoButton").Visibility == Visibility.Visible);
            check(fakePower.Calls.Contains("set:8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"), "Switching power plan updates active card and reveals Undo Switch");

            Click("HushPowerPlanButton");
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible);
            UiLayoutChecks.Wait(340);
            check(Find<TextBlock>("ConsentTitle").Text == "Activate Hush Ultimate Performance Plan?", "Hush Ultimate Performance Plan asks consent before creating and activating");
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => fakePower.Calls.Contains("hush-ultimate") && window.CpuPowerPlanRows.Any(p => p.Name == RealPowerToolsSystem.HushUltimatePlanName && p.IsActive));
            check(Find<Button>("HushPowerPlanButton").Content as string == "Active", "Hush Ultimate Performance Plan is created and marked Active");
        }
        finally
        {
            window.Close();
            MainWindow.MemoryInspectorFactory = oldMem;
            MainWindow.GpuToolsFactory = oldGpu;
            MainWindow.PowerToolsFactory = oldPower;
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }
}
