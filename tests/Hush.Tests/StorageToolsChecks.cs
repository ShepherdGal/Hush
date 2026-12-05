using System.IO;
using System.Windows;
using System.Windows.Controls;
using Hush;

// Storage > Space map & SSD TRIM (Phase B): temp-folder fixtures and fakes only.
internal static class StorageToolsChecks
{
    internal sealed class FakeSpaceMap : ISpaceMapSystem
    {
        public List<DiskDrive> Drives = [new(@"C:\", "Windows", 500L << 30, 200L << 30), new(@"D:\", "Data", 1000L << 30, 600L << 30)];
        public List<string> Calls = [];
        public IReadOnlyList<DiskDrive> FixedDrives() => Drives.ToList();
        public Task<SpaceMapResult> ScanDriveAsync(string root, IProgress<string>? progress, CancellationToken token)
        {
            Calls.Add(root);
            return Task.FromResult(new SpaceMapResult(root, 100L << 30, 1200,
            [
                new("Users", Path.Combine(root, "Users"), 60L << 30, 800, 1.0),
                new("Games", Path.Combine(root, "Games"), 30L << 30, 300, 0.5),
                new("Temp", Path.Combine(root, "Temp"), 10L << 30, 100, 1.0 / 6.0),
            ], false));
        }
    }

    internal sealed class FakeDriveOptimize : IDriveOptimizeSystem
    {
        public bool Admin = true;
        public List<DriveOptimizeInfo> Drives =
        [
            new(@"C:\", "C", "Windows", DriveMediaKind.NvmeSsd, 500L << 30, 200L << 30, "SSDs use TRIM to keep write speed steady — defragmentation is never run."),
            new(@"D:\", "D", "Archive", DriveMediaKind.Hdd, 2000L << 30, 900L << 30, "Hard disk drive — TRIM applies to SSDs only."),
        ];
        public List<string> Trimmed = [];
        public TaskCompletionSource? Hold;   // set to keep a trim running until it is cancelled (Phase 4A: the row's own Cancel)
        public bool IsAdministrator => Admin;
        public Task<IReadOnlyList<DriveOptimizeInfo>> ListDrivesAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<DriveOptimizeInfo>>(Drives.ToList());
        public async Task<DriveOptimizeResult> TrimDriveAsync(string letter, CancellationToken token)
        {
            if (Hold != null)
            {
                try { await Hold.Task.WaitAsync(token); }
                catch (OperationCanceledException) { return new DriveOptimizeResult(false, "TRIM was canceled."); }
            }
            Trimmed.Add(letter);
            return new DriveOptimizeResult(true, $"TRIM completed on drive {letter}:.");
        }
    }

    internal static void RunEngine(string fixture, Action<bool, string> check)
    {
        string root = Path.Combine(fixture, "spacemap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string alpha = Path.Combine(root, "Alpha");
            string beta = Path.Combine(root, "Beta");
            Directory.CreateDirectory(alpha);
            Directory.CreateDirectory(Path.Combine(beta, "Nested"));
            File.WriteAllBytes(Path.Combine(alpha, "small.bin"), new byte[1024]);
            File.WriteAllBytes(Path.Combine(beta, "Nested", "big.bin"), new byte[8192]);
            File.WriteAllBytes(Path.Combine(root, "root.bin"), new byte[512]);

            var result = SpaceMapScanner.ScanDirectory(root, null, CancellationToken.None);
            check(!result.Stopped && result.TotalFiles == 3 && result.TotalBytes == 1024 + 8192 + 512,
                $"SpaceMapScanner measures all files across top-level folders ({result.TotalFiles} files, {result.TotalBytes} bytes)");
            check(result.Folders.Count == 3 && result.Folders[0].Name == "Beta" && result.Folders[0].Bytes == 8192 && result.Folders[0].Share == 1.0
                && result.Folders[1].Name == "Alpha" && result.Folders[2].Name == "Files in root",
                "SpaceMapScanner sorts largest-first with proportional share");

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var canceled = SpaceMapScanner.ScanDirectory(root, null, cts.Token);
            check(canceled.Stopped, "SpaceMapScanner respects CancellationToken");

            var parsed = RealDriveOptimizeSystem.ParseMediaJson("[{\"Letter\":\"C\",\"Media\":\"SSD\",\"Bus\":\"NVMe\"},{\"Letter\":\"D\",\"Media\":\"HDD\",\"Bus\":\"SATA\"}]");
            check(parsed["C"] == DriveMediaKind.NvmeSsd && parsed["D"] == DriveMediaKind.Hdd,
                "DriveOptimize parses NVMe SSD and HDD media types from CIM JSON");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    internal static void RunUi(CleanupEngine engine, string fixture, Action<bool, string> check)
    {
        string folder = Path.Combine(fixture, "storage-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var fakeSpace = new FakeSpaceMap();
        var fakeTrim = new FakeDriveOptimize();
        var oldSpace = MainWindow.SpaceMapFactory;
        var oldTrim = MainWindow.DriveOptimizeFactory;
        MainWindow.SpaceMapFactory = () => fakeSpace;
        MainWindow.DriveOptimizeFactory = () => fakeTrim;
        var window = new MainWindow(engine, preferencesPath: Path.Combine(folder, "preferences.json")) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var root = (FrameworkElement)window.Content;
            T Find<T>(string name) where T : class => (T)window.FindName(name);
            void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

            Click("ToolsButton");
            UiLayoutChecks.PumpUntil(() => !window.IsPageTransitioning);

            // Space Map
            window.ShowTool("SpaceMap");
            UiLayoutChecks.PumpUntil(() => window.OpenTool == "SpaceMap");
            check(window.OpenToolCategory == "Storage" && fakeSpace.Calls.Count == 0, "Opening Space map selects Storage category and stays read-only until Scan drive is clicked");
            Click("SpaceMapScanButton");
            UiLayoutChecks.PumpUntil(() => window.SpaceMapRows.Count == 3);
            check(fakeSpace.Calls.SequenceEqual([@"C:\"]) && window.SpaceMapRows[0].Name == "Users" && window.SpaceMapRows[0].PercentLabel == "60.0%",
                "Space map scans the chosen drive and displays folders sorted largest-first");

            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string spaceShots)
            {
                Find<FrameworkElement>("ToolFocusCard").BeginAnimation(UIElement.OpacityProperty, null);
                UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(spaceShots, "tools-spacemap-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(spaceShots, "tools-spacemap-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }

            // SSD TRIM
            window.ShowTool("Trim");
            UiLayoutChecks.PumpUntil(() => window.TrimDriveRows.Count == 2);
            check(window.TrimDriveRows[0].MediaBadge == "NVMe SSD" && window.TrimDriveRows[0].CanTrim
                && window.TrimDriveRows[1].MediaBadge == "HDD" && !window.TrimDriveRows[1].CanTrim,
                "SSD TRIM shows NVMe SSD as trimmable and disables TRIM on HDD");

            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string trimShots)
            {
                Find<FrameworkElement>("ToolFocusCard").BeginAnimation(UIElement.OpacityProperty, null);
                UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(trimShots, "tools-trim-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(trimShots, "tools-trim-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }

            var trimButtons = UiLayoutChecks.Descendants<Button>(Find<ItemsControl>("TrimDrivesList")).Where(b => b.Content as string == "Trim now").ToList();
            trimButtons[0].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible);
            UiLayoutChecks.Wait(340);
            check(Find<TextBlock>("ConsentTitle").Text == "Trim drive C:?" && fakeTrim.Trimmed.Count == 0,
                "Trim now asks for consent before running Optimize-Volume");
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => window.TrimDriveRows[0].State == "done");
            check(fakeTrim.Trimmed.SequenceEqual(["C"]) && window.TrimDriveRows[0].ChipText == "Trimmed",
                "Confirming TRIM runs Optimize-Volume on the SSD and marks it Trimmed");

            // Phase 4A (owner's pick, mockup section 4): while a trim runs the row shows its own bar and its button is the Cancel; stopping says so plainly.
            fakeTrim.Hold = new TaskCompletionSource();
            var row = window.TrimDriveRows[0];
            trimButtons[0].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible);
            UiLayoutChecks.Wait(340);
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => row.State == "working");
            UiLayoutChecks.Wait(300);
            var trimBar = UiLayoutChecks.Descendants<Border>(Find<ItemsControl>("TrimDrivesList")).First(border => border.DataContext == row && EasedProgress.GetState(border) == "working");
            check(row.ButtonText == "Cancel" && row.FillState == "working" && trimButtons[0].IsEnabled && EasedProgress.Shown(trimBar) is > 0 and < 0.2,
                $"A running trim shows its row's own bar, starting from empty even after an earlier trim ({EasedProgress.Shown(trimBar):P0} after 0.3 s), and the row's button turns into Cancel");
            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string runningShots)
            {
                UiLayoutChecks.Wait(600); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(runningShots, "tools-trim-running-dark.png"));
            }
            trimButtons[0].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            UiLayoutChecks.PumpUntil(() => row.State != "working");
            check(row.State == "stopped" && row.ChipText == "Stopped" && row.Status.StartsWith("Trim stopped", StringComparison.Ordinal) && row.ButtonText == "Trim now" && fakeTrim.Trimmed.Count == 1,
                "Cancel stops the trim at once and the row says plainly that it stopped");
            fakeTrim.Hold = null;

            // The shared wait piece (Phase 4A): Cancel sits on the wait and answers at once; a must-finish wait has no Cancel and says why.
            var wait = new WaitSteps();
            bool stopped = false;
            wait.Begin("Reading", 1, "One step");
            wait.AllowCancel(() => stopped = true);
            bool offered = wait.CancelShown && wait.MustFinishNote.Length == 0;
            wait.PressCancel();
            bool answered = stopped && !wait.CancelShown;
            wait.Begin("Changing", 1, "One step");
            wait.MustFinish("This must finish.");
            bool mustFinish = !wait.CancelShown && wait.MustFinishNote == "This must finish.";
            wait.Cancel();
            check(offered && answered && mustFinish && wait.MustFinishNote.Length == 0 && wait.Visibility != Visibility.Visible,
                "WaitSteps: Cancel sits on the wait and answers at once; a must-finish wait shows no Cancel and one line saying why; both leave when the wait ends");
        }
        finally
        {
            window.Close();
            MainWindow.SpaceMapFactory = oldSpace;
            MainWindow.DriveOptimizeFactory = oldTrim;
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }
}
