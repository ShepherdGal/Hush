internal static class TestRunner
{
    internal static int Run(string[] args, Action checks)
    {
        // Most layout checks inspect every category card at once, so test windows show the whole list; ReviewGroupChecks switches the groups back on.
        Hush.MainWindow.ReviewShowsAllByDefault = true;
        // Page changes are made at once and only fade in (the checks were written for that); MotionTimingChecks checks the full fade-out + fade-in.
        Hush.Motion.SkipPageFadeOutForTests = true;
        // No test may ever make a real restore point: every window uses the fake unless a check swaps in its own.
        Hush.MainWindow.RestorePoints = new FakeRestorePoints();
        // Likewise no test window may read the real service list (a background sc.exe still running at exit crashed the runtime once).
        Hush.MainWindow.ServiceSystemFactory = () => new ServiceChecks.FakeServices();
        // And no test window may read or change the real scheduled tasks.
        Hush.MainWindow.TaskSystemFactory = () => new TaskChecks.FakeTasks();
        // ... and its history and log go to a throw-away folder, never into the person's real Hush data folder.
        string taskHistory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Hush.Tests.Tasks." + Guid.NewGuid().ToString("N"), "Windows settings");
        Hush.MainWindow.TaskHistoryDirectory = taskHistory;
        Hush.MainWindow.CloseActionsOnDeactivate = false;
        // The product starts everyone in Simple mode; the layout suites exercise every Settings card and the full scan, so test windows start in Pro mode (ProModeChecks switches it).
        Hush.MainWindow.TestProMode = true;
        // No test window may put an icon next to the clock or write the real "Start with Windows" entry.
        Hush.MainWindow.TrayFactory = (_, _, _) => new TrayChecks.FakeTray();
        Hush.MainWindow.StartupRegistration = new TrayChecks.FakeStartup();
        // Phase 5: nor register the real scheduled clean task.
        Hush.MainWindow.ScheduledCleanTask = new ScheduledCleanChecks.FakeTask();
        // Tools: no test window may list or uninstall a real program, read real Store apps or browser profiles, start a browser or fill a real drive.
        Hush.MainWindow.ProgramSystemFactory = () => new ToolsChecks.FakePrograms();
        Hush.MainWindow.StoreAppSystemFactory = () => new ToolsChecks.FakeStoreApps();
        // Phase 4G: nothing reads a real icon in a test (programs, Store logos, extensions, Startup, Usage Now, Memory, Open apps).
        Hush.ProgramIcons.Loader = ToolsChecks.FakeIconLoader;
        Hush.ProgramIcons.Places = new ToolsChecks.FakeIconPlaces();
        Hush.MainWindow.BrowserRootsFactory = () => [];
        Hush.MainWindow.BrowserIsRunning = _ => false;
        Hush.MainWindow.ProgramStarter = (_, _) => { };
        Hush.MainWindow.WipeDrivesFactory = () => [];
        Hush.MainWindow.DuplicatePlacesFactory = () => [];   // never search the person's real folders in a test
        string toolsPlaces = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Hush.Tests.Tools." + Guid.NewGuid().ToString("N"));
        Hush.MainWindow.LeftoverPlacesFactory = () => new Hush.LeftoverPlaces([toolsPlaces], [], [], [], [toolsPlaces]);
        // Phase 4C: the hunt for removed programs' leftovers looks only at that throw-away place, with nothing alive; never a real task is touched.
        Hush.MainWindow.LeftoverHuntFactory = _ => new Hush.LeftoverHunt(new Hush.LeftoverPlaces([toolsPlaces], [], [], [], [toolsPlaces]), new Hush.HuntWorld([], [], []), [], DateTime.UtcNow);
        Hush.LeftoverRemover.TaskTool = _ => 1;
        // Registry tools: a full backup exports one small key; tweaks and search use a throw-away fixture key, never the real registry.
        Hush.MainWindow.RegistryBackupPartsFactory = _ => [new Hush.RegistryBackupPart("Test", @"HKCU\Console")];
        string tweakFixture = @"Software\Hush.TestFixtures\tweaks-" + Guid.NewGuid().ToString("N");
        Hush.MainWindow.WindowsTweaksFactory = (history, log) => new Hush.WindowsTweaks(Microsoft.Win32.Registry.CurrentUser, tweakFixture + @"\User\", Microsoft.Win32.Registry.CurrentUser, tweakFixture + @"\Machine\", history, log, false);
        Hush.MainWindow.RegistrySearchRoots = [@"HKCU\" + tweakFixture];
        // System care: no test window may ask winget, run chkdsk, save the registry or use the real Recycle Bin.
        Hush.MainWindow.SoftwareUpdaterFactory = () => new SystemCareChecks.FakeUpdater();
        Hush.MainWindow.DriverUpdatesFactory = () => new SystemCareChecks.FakeDrivers();   // never a real Windows Update search or driver install
        Hush.MainWindow.MakerReleasesFactory = () => new SystemCareChecks.FakeMakerReleases();   // never a real request to a maker's page
        Hush.MainWindow.DeviceSystemFactory = () => new DeviceRepairChecks.FakeDevices();   // never a real device restart, removal or unpairing
        Hush.MainWindow.DiskCheckFactory = () => new SystemCareChecks.FakeDisk();
        Hush.MainWindow.RegistryCompactorFactory = _ => new SystemCareChecks.FakeCompactor();
        Hush.MainWindow.DiskDrivesFactory = () => [];
        Hush.MainWindow.RecycleForTests = _ => false;
        Hush.MainWindow.SpaceMapFactory = () => new StorageToolsChecks.FakeSpaceMap();
        // Phase 4E: Space Map's badges follow fixture rules, never the real cleanup locations of this PC.
        Hush.MainWindow.SpaceMapRulesFactory = () => new Hush.SpaceMapRules([(@"C:\Temp", "Temp")], [@"C:\Windows"]);
        Hush.MainWindow.DriveOptimizeFactory = () => new StorageToolsChecks.FakeDriveOptimize();
        Hush.MainWindow.SystemHealthFactory = () => new RepairToolsChecks.FakeSystemHealth();
        Hush.MainWindow.NetworkToolsFactory = () => new RepairToolsChecks.FakeNetworkTools();
        Hush.MainWindow.MemoryInspectorFactory = () => new PerformanceToolsChecks.FakeMemoryInspector();
        Hush.MainWindow.GpuToolsFactory = () => new PerformanceToolsChecks.FakeGpuTools();
        Hush.MainWindow.PowerToolsFactory = () => new PerformanceToolsChecks.FakePowerTools();
        Hush.MainWindow.ContextMenuFactory = () => new PhaseDChecks.FakeContextMenu();
        Hush.MainWindow.StartupImpactFactory = () => new PhaseDChecks.FakeStartupImpact();
        Hush.MainWindow.UsageSystemFactory = () => new CareToolsChecks.FakeUsage();   // never measures this PC's processes
        Hush.MainWindow.UsageTotalMemory = () => 32L << 30;   // Phase 4F: the red limits use a fixed PC memory in tests
        Hush.ProgramUsage.UserAssist = () => []; Hush.ProgramUsage.Prefetch = () => [];   // Last used reads no real history in tests
        Hush.SlowStarts.Reader = () => ([], null);
        try
        {
            if (args.Length == 0) checks();
            else if (args is ["--only", var areas]) { TestAreas.Choose(areas); checks(); }
            else if (args is ["--list-areas"]) TestAreas.Print();
            else if (args is ["--verify-failure-path"]) UiLayoutChecks.Run(forceFailure: true);
            else if (args is ["--verify-buttons"]) UiLayoutChecks.Run(buttonsOnly: true);
            else if (args is ["--verify-navigation"]) UiLayoutChecks.Run(navigationOnly: true);
            else if (args is ["--verify-theme-motion"]) UiLayoutChecks.Run(themeMotionOnly: true);
            else if (args is ["--verify-clean-selection"]) UiLayoutChecks.Run(cleanSelectionOnly: true);
            else if (args is ["--verify-updates"]) UiLayoutChecks.Run(updatesOnly: true);
            else if (args is ["--verify-windows-settings"]) UiLayoutChecks.Run(windowsSettingsOnly: true);
            else if (args is ["--verify-setup"]) UiLayoutChecks.Run(setupOnly: true);
            else if (args is ["--verify-smart-boost"]) UiLayoutChecks.Run(smartBoostOnly: true);
            else if (args is ["--benchmark"]) return PerformanceChecks.Run();
            else if (args is ["--stress-scan"]) return ScaleChecks.Stress(250000);
            else if (args is ["--stress-scan", var count]) return ScaleChecks.Stress(int.Parse(count));
            else if (args is ["--scan-report", .. var reportFlags]) return PerformanceChecks.ScanReport(reportFlags);
            else if (args is ["--windows-report"]) return PerformanceChecks.WindowsReport();
            else if (args is ["--target-report"]) return PerformanceChecks.TargetReport();
            else if (args is ["--process-report"]) return PerformanceChecks.ProcessReport();
            else if (args is ["--meter-report"]) return PerformanceChecks.MeterReport();
            else if (args is ["--service-report"]) return PerformanceChecks.ServiceReport();
            else if (args is ["--background-report"]) return PerformanceChecks.BackgroundProcessReport();
            else if (args is ["--startup-report"]) return PerformanceChecks.StartupReport();
            else if (args is ["--task-report"]) return PerformanceChecks.TaskReport();
            else if (args is ["--hunt-report"]) return PerformanceChecks.HuntReport();   // Phase 4C: what removed programs left on this PC (read-only)
            else if (args is ["--ui-perf"]) { Hush.Motion.SkipPageFadeOutForTests = false; return UiPerf.Run(); }   // Perf measures the real page change (fade-out + fade-in)
            else if (args is ["--ui-perf", "--weak"]) return UiPerf.RunWeak();   // the number that counts: 2 cores, software rendering, the product's run-time settings
            else if (args is ["--preview-cleaning", var folder]) return UiPerf.PreviewCleaning(folder);
            else if (args is ["--cue-bench"]) return UiPerf.CueBench();
            else if (args is ["--preview-more", var moreFolder]) return UiPerf.PreviewMore(moreFolder);
            else if (args is ["--preview-update-check", var checkFolder]) return WaitPreview.UpdateCheck(checkFolder);   // the real, read-only update check
            else if (args is ["--preview-waits", var waitsFolder]) return WaitPreview.Run(waitsFolder);   // Phase 4A: every new wait in place, both themes, 920/800 wide, 75/100/120 %
            else throw new ArgumentException("Unknown test arguments.");
            return 0;
        }
        catch (Exception error)
        {
            // Test failures must remain failures, without escaping to Windows Error Reporting.
            Console.Error.WriteLine("FAIL: Hush verification did not pass.");
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            try { string? top = System.IO.Path.GetDirectoryName(taskHistory); if (top != null && System.IO.Directory.Exists(top)) System.IO.Directory.Delete(top, recursive: true); } catch (System.IO.IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
