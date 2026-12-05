using System.IO;
using System.Windows;
using System.Windows.Controls;
using Hush;

// Repair > System health & Network (Phase B): fakes only. Never runs DISM, SFC, netsh, or ipconfig.
internal static class RepairToolsChecks
{
    internal sealed class FakeSystemHealth : ISystemHealthSystem
    {
        public bool Admin = true;
        public bool ReportIssues;
        public List<string> Calls = [];
        public bool IsAdministrator => Admin;
        public Task<HealthCheckResult> CheckAsync(IProgress<string>? progress, CancellationToken token)
        {
            Calls.Add("check");
            return Task.FromResult(ReportIssues
                ? new HealthCheckResult(false, true, false, "Issues found", "System file integrity violations were detected.")
                : new HealthCheckResult(true, false, false, "Healthy", "No component store corruption or system file integrity issues were found."));
        }
        public Task<HealthRepairResult> RepairAsync(IProgress<string>? progress, CancellationToken token)
        {
            Calls.Add("repair");
            return Task.FromResult(new HealthRepairResult(true, true, "Repair finished", "Windows repaired system files. Restart your PC to finish applying changes."));
        }
    }

    internal sealed class FakeNetworkTools : INetworkToolsSystem
    {
        public bool Admin = true;
        public List<string> Calls = [];
        public List<NetworkConnectionRow> Connections =
        [
            new("Browser", 4120, 6, "93.184.216.34:443, 151.101.1.69:443"),
            new("ChatApp", 8840, 2, "52.114.128.10:443"),
        ];
        public bool IsAdministrator => Admin;
        public Task<IReadOnlyList<NetworkConnectionRow>> ListConnectionsAsync(CancellationToken token)
        {
            Calls.Add("list");
            return Task.FromResult<IReadOnlyList<NetworkConnectionRow>>(Connections.ToList());
        }
        public Task<NetworkActionResult> FlushDnsAsync(CancellationToken token)
        {
            Calls.Add("flushdns");
            return Task.FromResult(new NetworkActionResult(true, false, "DNS resolver cache flushed."));
        }
        public Task<NetworkActionResult> ResetStackAsync(CancellationToken token)
        {
            Calls.Add("reset");
            return Task.FromResult(new NetworkActionResult(true, true, "Winsock and TCP/IP stack reset. Restart your PC to apply the changes."));
        }
    }

    internal static void RunUi(CleanupEngine engine, string fixture, Action<bool, string> check)
    {
        // SFC answers in UTF-16 when redirected: decoded first, a healthy PC reads Healthy; an answer that cannot be read is never "Healthy".
        string sfcHealthy = RealSystemHealthSystem.Decode(System.Text.Encoding.Unicode.GetBytes("\r\nWindows Resource Protection did not find any integrity violations.\r\n"));
        var healthy = RealSystemHealthSystem.Interpret(0, "The operation completed successfully. No component store corruption detected.", sfcHealthy);
        var unreadable = RealSystemHealthSystem.Interpret(0, "No component store corruption detected.", "La protección de recursos de Windows no encontró ninguna infracción de integridad.");
        var damaged = RealSystemHealthSystem.Interpret(0, "The component store is repairable.", "Windows Resource Protection found integrity violations.");
        check(healthy.Healthy && !unreadable.Healthy && unreadable.Summary == "Could not read the result" && damaged.Repairable && damaged.Summary == "Issues found",
            "System health decodes SFC's UTF-16 answer, reads a healthy PC as Healthy and never calls an unreadable answer healthy");

        string folder = Path.Combine(fixture, "repair-tools-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var fakeHealth = new FakeSystemHealth();
        var fakeNet = new FakeNetworkTools();
        var oldHealth = MainWindow.SystemHealthFactory;
        var oldNet = MainWindow.NetworkToolsFactory;
        MainWindow.SystemHealthFactory = () => fakeHealth;
        MainWindow.NetworkToolsFactory = () => fakeNet;
        var window = new MainWindow(engine, preferencesPath: Path.Combine(folder, "preferences.json")) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var root = (FrameworkElement)window.Content;
            T Find<T>(string name) where T : class => (T)window.FindName(name);
            void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

            Click("ToolsButton");
            UiLayoutChecks.PumpUntil(() => !window.IsPageTransitioning);

            // System health: healthy path hides Repair; issues path shows Repair and asks consent.
            window.ShowTool("SystemHealth");
            UiLayoutChecks.PumpUntil(() => window.OpenTool == "SystemHealth");
            check(window.OpenToolCategory == "Repair" && fakeHealth.Calls.Count == 0,
                "Opening System health selects Repair category and runs nothing until Check Windows files is clicked");
            Click("SystemHealthCheckButton");
            UiLayoutChecks.PumpUntil(() => window.HealthSteps[0].State == "done");
            check(fakeHealth.Calls.SequenceEqual(["check"]) && Find<TextBlock>("SystemHealthChipText").Text == "Healthy"
                && Find<Button>("SystemHealthRepairButton").Visibility == Visibility.Collapsed,
                "Healthy check hides Repair and shows Healthy chip");

            fakeHealth.ReportIssues = true;
            Click("SystemHealthCheckButton");
            UiLayoutChecks.PumpUntil(() => Find<Button>("SystemHealthRepairButton").Visibility == Visibility.Visible);
            check(Find<TextBlock>("SystemHealthChipText").Text == "Issues found" && window.HealthSteps[1].State == "current",
                "Issues found reveals the Repair button and activates step 2");

            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string healthShots)
            {
                Find<FrameworkElement>("ToolFocusCard").BeginAnimation(UIElement.OpacityProperty, null);
                UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(healthShots, "tools-systemhealth-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(healthShots, "tools-systemhealth-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }

            Click("SystemHealthRepairButton");
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible);
            UiLayoutChecks.Wait(340);
            check(Find<TextBlock>("ConsentTitle").Text == "Repair Windows system files?",
                "Repair asks consent before running DISM RestoreHealth and SFC /scannow");
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => window.HealthSteps[1].State == "done");
            check(fakeHealth.Calls.Contains("repair") && Find<TextBlock>("SystemHealthChipText").Text == "Repair finished",
                "Confirming repair runs DISM/SFC repair and updates the chip");

            // Network
            window.ShowTool("Network");
            UiLayoutChecks.PumpUntil(() => window.NetworkRows.Count == 2);
            check(fakeNet.Calls.SequenceEqual(["list"]) && window.NetworkRows[0].AppName == "Browser",
                "Network loads active TCP connections on demand when opened");

            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string netShots)
            {
                Find<FrameworkElement>("ToolFocusCard").BeginAnimation(UIElement.OpacityProperty, null);
                UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(netShots, "tools-network-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(netShots, "tools-network-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }

            Find<TextBox>("NetworkSearch").Text = "Chat";
            var filtered = Find<ItemsControl>("NetworkConnectionsList").ItemsSource as IReadOnlyList<NetworkConnectionRow>;
            check(filtered is { Count: 1 } && filtered[0].AppName == "ChatApp", "Network search filters active connections");

            Click("NetworkFlushDnsButton");
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible);
            UiLayoutChecks.Wait(340);
            check(Find<TextBlock>("ConsentTitle").Text == "Flush DNS cache?", "Flush DNS asks for consent first");
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => fakeNet.Calls.Contains("flushdns"));
            check(Find<TextBlock>("NetworkStatus").Text == "DNS resolver cache flushed.", "Flush DNS reports completion");
            UiLayoutChecks.Wait(400);

            // Closing while a job changes something asks first; "Keep it running" keeps Hush open, and once the job is done Hush closes without asking.
            var job = window.TrackChange("a network reset");
            window.Close();
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible);
            UiLayoutChecks.Wait(340);
            bool asked = Find<TextBlock>("ConsentTitle").Text == "Stop and close Hush?" && ((string)Find<Button>("ConsentCancelButton").Content) == "Keep it running";
            Click("ConsentCancelButton");
            UiLayoutChecks.Wait(400);
            check(asked && window.IsLoaded && window.RunningChanges.Count == 1,
                "Closing Hush during a network reset asks first, and Keep it running leaves it open");
            job.Dispose();
        }
        finally
        {
            window.Close();
            MainWindow.SystemHealthFactory = oldHealth;
            MainWindow.NetworkToolsFactory = oldNet;
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }
}
