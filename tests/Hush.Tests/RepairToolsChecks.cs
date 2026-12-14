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

        // Round 2 (the path picture and its fixes): a pretend connection; names can be made not to answer.
        public NetAdapter? Adapter = new("{11111111-2222-3333-4444-555555555555}", "Wi-Fi", true, System.Net.IPAddress.Parse("192.168.1.1"), 12, 13, true, "Test network");
        public bool NamesAnswer = true;
        public DnsSetting Dns = DnsSetting.Auto;
        public List<WifiNetwork> Wifi = [new("Test network", true, Guid.Empty), new("Cafe guest", false, Guid.Empty)];
        public NetAdapter? ActiveAdapter() => Adapter;
        public Task<int?> PingAsync(System.Net.IPAddress address, CancellationToken token) => Task.FromResult<int?>(address.ToString() == "192.168.1.1" ? 3 : 24);
        public Task<int?> ConnectAsync(System.Net.IPAddress address, int port, CancellationToken token) => Task.FromResult<int?>(30);
        public Task<int?> ResolveAsync(string host, CancellationToken token) => Task.FromResult(NamesAnswer ? (int?)18 : null);
        public Task<NetworkActionResult> RenewAddressAsync(NetAdapter adapter, CancellationToken token) { Calls.Add("renew"); return Task.FromResult(new NetworkActionResult(true, false, "Renewed. This PC's address is now 192.168.1.23.")); }
        public DnsSetting ReadDns(NetAdapter adapter) => Dns;
        public Task<NetworkActionResult> SetDnsAsync(NetAdapter adapter, DnsSetting target, CancellationToken token)
        {
            Calls.Add("dns " + (target.Automatic ? "auto" : target.V4[0]));
            Dns = target;
            return Task.FromResult(new NetworkActionResult(true, false, "Now using " + NetworkPath.Describe(target) + "."));
        }
        public IReadOnlyList<WifiNetwork> SavedWifi() => Wifi.ToList();
        public string? ForgetWifi(WifiNetwork network) { Calls.Add("forget " + network.Name); Wifi.RemoveAll(item => item.Name == network.Name); return null; }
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
            check(fakeHealth.Calls.SequenceEqual(["check"]) && Find<StatusBadge>("SystemHealthChip").Text == "Healthy"
                && Find<Button>("SystemHealthRepairButton").Visibility == Visibility.Collapsed,
                "Healthy check hides Repair and shows Healthy chip");

            fakeHealth.ReportIssues = true;
            Click("SystemHealthCheckButton");
            UiLayoutChecks.PumpUntil(() => Find<Button>("SystemHealthRepairButton").Visibility == Visibility.Visible);
            check(Find<StatusBadge>("SystemHealthChip").Text == "Issues found" && window.HealthSteps[1].State == "current",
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
            check(fakeHealth.Calls.Contains("repair") && Find<StatusBadge>("SystemHealthChip").Text == "Repair finished",
                "Confirming repair runs DISM/SFC repair and updates the chip");

            // Network (round 2, owner's pick B): the path picture, its fixes per part, and the new fixes, all through the fake.
            window.ShowTool("Network");
            UiLayoutChecks.PumpUntil(() => Find<TextBlock>("NetSubPc").Text == "Wi-Fi · Test network");
            check(fakeNet.Calls.Count == 0 && window.NetworkSelectedPart == "pc" && Find<FrameworkElement>("NetFixRenew").IsVisible && Find<FrameworkElement>("NetFixWifi").IsVisible
                && !Find<FrameworkElement>("NetFixDns").IsVisible && Find<TextBlock>("NetDnsLine").Text == "Now: Automatic (from your router).",
                "Network opens on the path picture with This PC's fixes; nothing is changed or sent when it opens");
            fakeNet.NamesAnswer = false;
            Click("NetPathButton");
            UiLayoutChecks.PumpUntil(() => window.NetworkParts.Count == 4 && Find<TextBlock>("NetPathSay").Text.StartsWith("Website names", StringComparison.Ordinal));
            check(window.NetworkParts["router"] is { State: PathState.Good, Milliseconds: 3 } && window.NetworkParts["names"].State == PathState.Bad && window.NetworkSelectedPart == "names"
                && Find<FrameworkElement>("NetFixDns").IsVisible && Find<FrameworkElement>("NetFixFlush").IsVisible && !Find<FrameworkElement>("NetFixRenew").IsVisible,
                "Check the path marks the part that does not answer and opens its fixes (Switch DNS, Clear the name cache)");
            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string netShots)
            {
                Find<FrameworkElement>("ToolFocusCard").BeginAnimation(UIElement.OpacityProperty, null);
                UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(netShots, "tools-network-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(netShots, "tools-network-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }
            // Switch DNS: asks, saves the setting in use first, then Undo puts it back (through the fake; the history lives in the fixture data folder).
            _ = window.SwitchDnsAsync("a");
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible); UiLayoutChecks.Wait(340);
            bool askedDns = Find<TextBlock>("ConsentTitle").Text == "Switch DNS to Public DNS 1.1.1.1?" && fakeNet.Calls.Count == 0;
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => Find<TextBlock>("NetDnsSay").Text.StartsWith("Now using", StringComparison.Ordinal));
            UiLayoutChecks.PumpUntil(() => Find<Button>("NetDnsUndoButton").Visibility == Visibility.Visible);
            check(askedDns && fakeNet.Calls.SequenceEqual(["dns 1.1.1.1"]) && Find<TextBlock>("NetDnsLine").Text == "Now: Public DNS 1.1.1.1.", "Switch DNS asks first, then reads the new one back and offers Undo");
            Click("NetDnsUndoButton");
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible); UiLayoutChecks.Wait(340);
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => Find<TextBlock>("NetDnsSay").Text.StartsWith("Back to", StringComparison.Ordinal));
            UiLayoutChecks.PumpUntil(() => Find<Button>("NetDnsUndoButton").Visibility == Visibility.Collapsed);
            check(fakeNet.Calls.Last() == "dns auto" && fakeNet.Dns.Automatic, "Undo puts the saved DNS back and the way back is then used up");
            // Forget a Wi-Fi network: the list, then a question that says the password is needed; read back.
            window.ShowNetPart("pc");
            Click("NetWifiButton");
            UiLayoutChecks.PumpUntil(() => Find<ItemsControl>("NetWifiList").Items.Count == 2);
            var forget = UiLayoutChecks.Descendants<Button>(Find<ItemsControl>("NetWifiList")).Last();
            forget.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible); UiLayoutChecks.Wait(340);
            bool askedWifi = Find<TextBlock>("ConsentTitle").Text == "Forget Cafe guest?";
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => Find<TextBlock>("NetWifiSay").Text.Length > 0);
            check(askedWifi && fakeNet.Calls.Last() == "forget Cafe guest" && Find<TextBlock>("NetWifiSay").Text.StartsWith("Cafe guest forgotten", StringComparison.Ordinal)
                && Find<ItemsControl>("NetWifiList").Items.Count == 1, "Forget a Wi-Fi network asks first, forgets only that one and reads the list back");
            // What is online now and the delay check: lists only.
            window.ShowNetPart("net");
            Click("NetOnlineButton");
            UiLayoutChecks.PumpUntil(() => window.NetworkRows.Count == 2);
            Click("NetDelayButton");
            UiLayoutChecks.PumpUntil(() => Find<ItemsControl>("NetDelayList").Items.Count == 3);
            check(fakeNet.Calls.Contains("list") && Find<TextBlock>("NetOnlineSay").Text.StartsWith("2 programs", StringComparison.Ordinal) && Find<TextBlock>("NetDelayNote").Text.Contains("Website names", StringComparison.Ordinal),
                "What is online right now lists programs; the delay check shows three parts and says which did not answer");
            Click("NetFlushButton");
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible);
            UiLayoutChecks.Wait(340);
            check(Find<TextBlock>("ConsentTitle").Text == "Clear the name cache?", "Clear the name cache asks first");
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => fakeNet.Calls.Contains("flushdns"));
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
