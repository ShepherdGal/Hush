using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Hush;

// One line of the delay check: a part, a bar (moved by a scale transform only) and its time.
internal sealed record NetDelayRow(string Name, double Share, string Text);

// One saved Wi-Fi network with its Forget button.
internal sealed record WifiRow(WifiNetwork Network)
{
    public string Name => Network.Name;
    public string Note => Network.Connected ? "Connected now" : "";
    public string ForgetName => "Forget " + Network.Name;
}

internal sealed record NetworkAppRow(NetworkConnectionRow Row)
{
    public string AppName => Row.AppName;
    public string RemoteSummary => Row.RemoteSummary;
    public string CountText => $"{Row.ConnectionCount} connection{(Row.ConnectionCount == 1 ? "" : "s")}";
}

// Repair > Network, round 2 (owner's pick B, December 14, 2026): the path picture (This PC, router, internet,
// website names) with the broken link marked; a click on a part shows its fixes, each with a "?" and its own result line. Nothing reads the network when the
// card opens except which connection is in use (a quick local read); the check runs when the person presses Check the path.
public partial class MainWindow
{
    private static readonly Dictionary<string, string[]> NetFixesOf = new()
    {
        ["pc"] = ["renew", "wifi", "reset"],
        ["router"] = ["renew", "delay"],
        ["net"] = ["online", "delay"],
        ["names"] = ["dns", "flush"],
    };
    private static readonly Dictionary<string, string> NetPartTitles = new() { ["pc"] = "This PC", ["router"] = "Router", ["net"] = "Internet", ["names"] = "Website names" };

    private List<NetworkConnectionRow> networkRows = [];
    private CancellationTokenSource? networkCancel, netPathCancel, netDelayCancel;
    private NetAdapter? netAdapter;
    private string netSelected = "pc";
    private readonly Dictionary<string, PathPart> netParts = [];
    internal IReadOnlyList<NetworkConnectionRow> NetworkRows => networkRows;
    internal IReadOnlyDictionary<string, PathPart> NetworkParts => netParts;
    internal string NetworkSelectedPart => netSelected;
    private NetworkDnsHistory NetDnsHistory => new(gameSessionFolder ?? System.IO.Path.Combine(CleanupEngine.DataDirectory, "Windows settings"));

    private FrameworkElement NetFix(string key) => key switch
    {
        "renew" => NetFixRenew, "wifi" => NetFixWifi, "reset" => NetFixReset, "delay" => NetFixDelay,
        "online" => NetFixOnline, "dns" => NetFixDns, _ => NetFixFlush,
    };
    private (Button Node, Ellipse Ring, TextBlock Sub, Border Selected) NetNode(string key) => key switch
    {
        "pc" => (NetNodePc, NetRingPc, NetSubPc, NetSelPc), "router" => (NetNodeRouter, NetRingRouter, NetSubRouter, NetSelRouter),
        "net" => (NetNodeNet, NetRingNet, NetSubNet, NetSelNet), _ => (NetNodeNames, NetRingNames, NetSubNames, NetSelNames),
    };
    private Border NetLink(string key) => key switch { "router" => NetLinkRouter, "net" => NetLinkNet, _ => NetLinkNames };

    private async void Network_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        ShowNetPart(netSelected, animate: false);
        await ReadNetAdapterAsync();
    }

    // Which connection is in use now and its DNS (local reads only: no packet leaves the PC).
    private async Task ReadNetAdapterAsync()
    {
        var (adapter, dns) = await Task.Run(() => { var found = NetworkTools.ActiveAdapter(); return (found, found == null ? null : NetworkTools.ReadDns(found)); });
        netAdapter = adapter;
        if (!netParts.ContainsKey("pc")) NetSubPc.Text = adapter?.Shown ?? "Not connected";
        NetDnsLine.Text = dns == null ? "Not connected now." : "Now: " + NetworkPath.Describe(dns) + ".";
        NetDnsUndoButton.Visibility = adapter != null && NetDnsHistory.Load(adapter.Id) != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NetNode_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string key) ShowNetPart(key, animate: true);
    }

    // A part's fixes: only the rows that belong to it, under "<part> · fixes".
    internal void ShowNetPart(string key, bool animate = true)
    {
        netSelected = key;
        foreach (string part in NetworkPath.Parts)
        {
            var node = NetNode(part);
            double to = part == key ? 1 : 0;
            if (animate) node.Selected.BeginAnimation(OpacityProperty, Motion.Tween(node.Selected.Opacity, to));
            else { node.Selected.BeginAnimation(OpacityProperty, null); node.Selected.Opacity = to; }
            System.Windows.Automation.AutomationProperties.SetHelpText(node.Node, part == key ? "Its fixes are shown below" : "");
        }
        NetFixesHead.Text = NetPartTitles[key] + " · fixes";
        var shown = NetFixesOf[key];
        foreach (string fix in new[] { "renew", "wifi", "reset", "delay", "online", "dns", "flush" })
            NetFix(fix).Visibility = shown.Contains(fix) ? Visibility.Visible : Visibility.Collapsed;
        if (animate) Motion.Reveal(NetFixesPanel);
    }

    // ----- The path check (reads only; Cancel) -----

    private void NetPath_Click(object sender, RoutedEventArgs e) => _ = CheckNetworkPathAsync();

    internal async Task CheckNetworkPathAsync()
    {
        if (netPathCancel != null) return;
        netPathCancel = new CancellationTokenSource();
        var token = netPathCancel.Token;
        NetPathButton.IsEnabled = false;
        netParts.Clear();
        foreach (string part in NetworkPath.Parts)
        {
            var node = NetNode(part);
            node.Ring.SetResourceReference(Shape.StrokeProperty, "GlassEdgeBrush");
            node.Node.BeginAnimation(OpacityProperty, Motion.Tween(node.Node.Opacity, 0.5));
            if (part != "pc") SetNetLink(part, null);
        }
        NetPathWait.Begin("Checking the path", 6, "This PC's network adapter", "Your router", "The internet", "Website names");
        NetPathWait.AllowCancel(() => netPathCancel?.Cancel());
        IReadOnlyList<PathPart>? parts = null;
        try
        {
            parts = await NetworkPath.CheckAsync(NetworkTools, part => Dispatcher.Invoke(() => PaintNetPart(part)), token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            netPathCancel?.Dispose(); netPathCancel = null;
            NetPathButton.IsEnabled = true;
        }
        if (parts == null)
        {
            NetPathWait.Cancel();
            foreach (string part in NetworkPath.Parts.Where(part => !netParts.ContainsKey(part))) NetNode(part).Node.BeginAnimation(OpacityProperty, Motion.Tween(0.5, 1));
            NetPathSay.Text = "Stopped. Nothing was changed.";
            return;
        }
        await NetPathWait.FinishAsync();
        NetPathSay.Text = NetworkPath.Verdict(parts);
        AppendToolLog("network-repair.log", new { at = DateTimeOffset.Now, action = "check-path", result = string.Join(",", parts.Select(part => part.Key + "=" + part.State)) });
        if (parts.FirstOrDefault(part => part.State == PathState.Bad) is { } bad) ShowNetPart(bad.Key);
    }

    private void PaintNetPart(PathPart part)
    {
        netParts[part.Key] = part;
        var node = NetNode(part.Key);
        node.Ring.SetResourceReference(Shape.StrokeProperty, part.State switch { PathState.Good => "GoodBrush", PathState.Bad => "MeterWarnBrush", _ => "FaintBrush" });
        node.Sub.Text = part.Detail;
        node.Node.BeginAnimation(OpacityProperty, Motion.Tween(node.Node.Opacity, 1));
        if (part.Key != "pc") SetNetLink(part.Key, part.State);
        int index = Array.IndexOf(NetworkPath.Parts, part.Key);
        NetPathWait.Done(index, part.Detail);
        if (index + 1 < NetworkPath.Parts.Length) NetPathWait.Now(index + 1);
    }

    // The line before a part fills from the left when its answer comes (a scale transform only); amber when that part does not answer.
    private void SetNetLink(string key, PathState? state)
    {
        var link = NetLink(key);
        if (link.RenderTransform is not ScaleTransform { IsFrozen: false } scale) link.RenderTransform = scale = new ScaleTransform(0, 1);
        if (state == null) { scale.BeginAnimation(ScaleTransform.ScaleXProperty, null); scale.ScaleX = 0; return; }
        link.SetResourceReference(Border.BackgroundProperty, state == PathState.Bad ? "MeterWarnBrush" : state == PathState.Good ? "GoodBrush" : "FaintBrush");
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0, 1, Motion.Span(Motion.PillMoveMilliseconds)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    // ----- Fixes -----

    // Administrator mode for a fix that needs it: asks to restart (Windows' own prompt); returns false when this fix cannot run now.
    private async Task<bool> NetworkAdminAsync(string what)
    {
        if (NetworkTools.IsAdministrator) return true;
        if (await AskConsent("Restart as administrator?", $"{what} needs administrator mode. Hush restarts with Windows' own permission prompt; open Repair → Network again after the restart.\n\nNothing has been changed.",
            "Restart as administrator", "Cancel") && await Task.Run(() => ElevatedLauncher(""))) ExitForRestart();
        return false;
    }

    private static void Say(TextBlock line, string text) { line.Text = text; line.Visibility = Visibility.Visible; }

    private async void NetFlush_Click(object sender, RoutedEventArgs e)
    {
        if (toolActionBusy) return;
        toolActionBusy = true;
        try
        {
            if (!await AskConsent("Clear the name cache?", "Windows forgets the website addresses it remembered and asks for them fresh. Open connections stay.", "Clear", "Not now")) return;
            using var cts = new CancellationTokenSource();
            var result = await NetworkTools.FlushDnsAsync(cts.Token);
            Say(NetFlushSay, result.Message);
            AppendToolLog("network-repair.log", new { at = DateTimeOffset.Now, action = "flush-dns", ok = result.Ok });
        }
        finally { toolActionBusy = false; }
    }

    private async void NetRenew_Click(object sender, RoutedEventArgs e)
    {
        if (toolActionBusy) return;
        toolActionBusy = true;
        try
        {
            await ReadNetAdapterAsync();
            if (netAdapter is not { } adapter) { Say(NetRenewSay, "This PC is not connected, so there is no address to renew."); return; }
            if (!adapter.Dhcp) { Say(NetRenewSay, "This connection has a fixed address, so there is nothing to renew."); return; }
            if (!await AskConsent("Renew the address?", "Your connection drops for a few seconds while the router gives this PC a fresh address.", "Renew", "Not now")) return;
            if (!await NetworkAdminAsync("Renewing the address")) return;
            using var change = TrackChange("renewing the address");
            NetRenewSay.Visibility = Visibility.Collapsed;
            NetRenewWait.Begin("Renewing the address", 8, "Letting go of the old address", "Asking the router for a new one");
            NetRenewWait.MustFinish("This step must finish; stopping halfway could leave you offline.");
            var result = await NetworkTools.RenewAddressAsync(adapter, CancellationToken.None);
            if (result.Ok) await NetRenewWait.FinishAsync(); else NetRenewWait.Cancel();
            Say(NetRenewSay, result.Message);
            AppendToolLog("network-repair.log", new { at = DateTimeOffset.Now, action = "renew-address", ok = result.Ok });
        }
        finally { toolActionBusy = false; }
    }

    // Switch DNS: Choose opens the choices (the one in use is picked); Switch saves the one in use FIRST, then sets the new one and reads it back.
    private async void NetDnsChoose_Click(object sender, RoutedEventArgs e)
    {
        if (NetDnsBody.Visibility == Visibility.Visible) { NetDnsBody.Visibility = Visibility.Collapsed; return; }
        await ReadNetAdapterAsync();
        var current = netAdapter == null ? DnsSetting.Auto : NetworkTools.ReadDns(netAdapter);
        PickNetDns(NetworkPath.DnsChoices.FirstOrDefault(choice => choice.Setting.Same(current))?.Key ?? "auto");
        NetDnsBody.Visibility = Visibility.Visible;
        Motion.Reveal(NetDnsBody);
    }

    private void NetDnsChoice_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is string key) PickNetDns(key); }

    internal void PickNetDns(string key)
    {
        foreach (var item in NetDnsMenu.Items.OfType<Button>()) SegmentPanel.SetIsSelected(item, (string)item.Tag == key);
        NetDnsMenu.Refresh();
    }

    private string PickedNetDns => NetDnsMenu.Items.OfType<Button>().FirstOrDefault(SegmentPanel.GetIsSelected)?.Tag as string ?? "auto";

    private void NetDnsSwitch_Click(object sender, RoutedEventArgs e) => _ = SwitchDnsAsync(PickedNetDns);

    internal async Task SwitchDnsAsync(string key)
    {
        if (toolActionBusy || NetworkPath.DnsChoices.FirstOrDefault(choice => choice.Key == key) is not { } choice) return;
        toolActionBusy = true;
        try
        {
            await ReadNetAdapterAsync();
            if (netAdapter is not { } adapter) { Say(NetDnsSay, "This PC is not connected now, so nothing was changed."); return; }
            var current = NetworkTools.ReadDns(adapter);
            if (current.Same(choice.Setting)) { Say(NetDnsSay, "That one is in use already."); return; }
            if (!await AskConsent($"Switch DNS to {choice.Title}?", $"Website names on {adapter.Shown} are looked up through {choice.Title} from now on. Hush saves the one in use now ({NetworkPath.Describe(current)}) first, so Undo can put it back.",
                "Switch", "Not now")) return;
            if (!await NetworkAdminAsync("Switching DNS")) return;
            using var change = TrackChange("switching DNS");
            NetDnsHistory.SaveFirst(adapter, current);
            NetDnsSay.Visibility = Visibility.Collapsed;
            NetDnsWait.Begin("Switching DNS", 4, "Saving the setting in use", "Setting the new one");
            NetDnsWait.MustFinish("This step must finish, so the connection is never left without DNS.");
            NetDnsWait.Done(0);
            NetDnsWait.Now(1);
            var result = await NetworkTools.SetDnsAsync(adapter, choice.Setting, CancellationToken.None);
            if (result.Ok) await NetDnsWait.FinishAsync(); else NetDnsWait.Cancel();
            Say(NetDnsSay, result.Message);
            AppendToolLog("network-repair.log", new { at = DateTimeOffset.Now, action = "switch-dns", to = choice.Key, ok = result.Ok });
        }
        finally { toolActionBusy = false; await ReadNetAdapterAsync(); }
    }

    private void NetDnsUndo_Click(object sender, RoutedEventArgs e) { if (netAdapter != null) _ = UndoDnsAsync(netAdapter.Id); }

    // Puts back the DNS setting saved before Hush's first switch on that connection (also used by Tools > History).
    internal async Task UndoDnsAsync(string adapterId)
    {
        if (toolActionBusy || NetDnsHistory.Load(adapterId) is not { } saved) return;
        toolActionBusy = true;
        try
        {
            await ReadNetAdapterAsync();
            var original = new DnsSetting(saved.Automatic, saved.V4, saved.V6);
            if (netAdapter is not { } adapter || !adapter.Id.Equals(saved.AdapterId, StringComparison.OrdinalIgnoreCase))
            { Say(NetDnsSay, $"{saved.AdapterName} is not the connection in use now. Connect it first, then Undo."); return; }
            if (!await AskConsent("Put DNS back?", $"{adapter.Shown} goes back to {NetworkPath.Describe(original)}, the setting it had before Hush switched it.", "Put it back", "Not now")) return;
            if (!await NetworkAdminAsync("Putting DNS back")) return;
            using var change = TrackChange("putting DNS back");
            NetDnsSay.Visibility = Visibility.Collapsed;
            NetDnsWait.Begin("Putting DNS back", 4, "Restoring the saved setting");
            NetDnsWait.MustFinish("This step must finish, so the connection is never left without DNS.");
            var result = await NetworkTools.SetDnsAsync(adapter, original, CancellationToken.None);
            if (result.Ok) { NetDnsHistory.Clear(adapter.Id); await NetDnsWait.FinishAsync(); } else NetDnsWait.Cancel();
            Say(NetDnsSay, result.Ok ? "Back to " + NetworkPath.Describe(original) + "." : result.Message);
            AppendToolLog("network-repair.log", new { at = DateTimeOffset.Now, action = "undo-dns", ok = result.Ok });
        }
        finally { toolActionBusy = false; await ReadNetAdapterAsync(); }
    }

    // Forget a Wi-Fi network: the saved networks are read when the list is opened; Forget asks first and reads the list back. No Undo: Hush never keeps
    // a copy of a network's password, so joining again needs it (the question says so).
    private async void NetWifi_Click(object sender, RoutedEventArgs e)
    {
        if (NetWifiBody.Visibility == Visibility.Visible) { NetWifiBody.Visibility = Visibility.Collapsed; return; }
        await ShowWifiAsync();
        NetWifiBody.Visibility = Visibility.Visible;
        Motion.Reveal(NetWifiBody);
    }

    private async Task ShowWifiAsync()
    {
        var saved = await Task.Run(() => NetworkTools.SavedWifi());
        NetWifiList.ItemsSource = saved.Select(network => new WifiRow(network)).ToList();
        NetWifiEmpty.Visibility = saved.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void NetWifiForget_Click(object sender, RoutedEventArgs e)
    {
        if (toolActionBusy || (sender as FrameworkElement)?.Tag is not WifiRow row) return;
        toolActionBusy = true;
        try
        {
            var network = row.Network;
            if (!await AskConsent($"Forget {network.Name}?", (network.Connected ? "You are connected to it now, so this PC goes offline. " : "") + "Windows forgets its saved settings. To join it again you need its password.",
                "Forget", "Keep it")) return;
            string? problem = await Task.Run(() => NetworkTools.ForgetWifi(network));
            await ShowWifiAsync();
            bool gone = NetWifiList.ItemsSource is IEnumerable<WifiRow> rows && !rows.Any(item => item.Network.Name == network.Name && item.Network.Interface == network.Interface);
            Say(NetWifiSay, problem ?? (gone ? $"{network.Name} forgotten. Join it again with its password." : $"Windows still lists {network.Name}."));
            AppendToolLog("network-repair.log", new { at = DateTimeOffset.Now, action = "forget-wifi", ok = problem == null && gone });
        }
        finally { toolActionBusy = false; }
    }

    private async void NetworkReset_Click(object sender, RoutedEventArgs e)
    {
        if (toolActionBusy) return;
        toolActionBusy = true;
        try
        {
            if (!await NetworkAdminAsync("Resetting the network settings")) return;
            if (!await AskConsent("Reset network settings?", "Windows' network sockets and internet settings go back to how they came. Saved Wi-Fi networks stay; VPN and proxy settings may need setting again. You need to restart the PC afterwards.",
                "Reset network", "Not now")) return;
            using var change = TrackChange("a network reset");
            NetResetSay.Visibility = Visibility.Collapsed;
            NetworkResetWait.Begin("Resetting the network settings", 8, "Network sockets", "Internet settings");
            NetworkResetWait.MustFinish("A network reset must finish once it has started, or the connection settings could be left half-reset.");
            var result = await NetworkTools.ResetStackAsync(CancellationToken.None);
            if (result.Ok) await NetworkResetWait.FinishAsync(); else NetworkResetWait.Cancel();
            Say(NetResetSay, result.Ok ? "Done. Restart your PC to finish." : result.Message);
            AppendToolLog("network-repair.log", new { at = DateTimeOffset.Now, action = "reset-stack", ok = result.Ok, reboot = result.RebootRecommended });
        }
        finally { toolActionBusy = false; }
    }

    // What is online right now: the programs with an open connection (a list only; nothing is changed).
    private void NetOnline_Click(object sender, RoutedEventArgs e) => _ = RefreshNetworkConnectionsAsync();

    internal async Task RefreshNetworkConnectionsAsync()
    {
        if (networkCancel != null) return;
        networkCancel = new CancellationTokenSource();
        NetOnlineButton.IsEnabled = false;
        NetOnlineSay.Visibility = Visibility.Collapsed;
        NetworkWait.Begin("Reading connections", 3, "Programs with open connections");
        NetworkWait.AllowCancel(() => networkCancel?.Cancel());
        try
        {
            var rows = await NetworkTools.ListConnectionsAsync(networkCancel.Token);
            networkRows = rows.ToList();
            NetworkConnectionsList.ItemsSource = networkRows.Select(row => new NetworkAppRow(row)).ToList();
            await NetworkWait.FinishAsync();
            Say(NetOnlineSay, networkRows.Count == 0 ? "No program has a connection open right now."
                : $"{networkRows.Count:N0} program{(networkRows.Count == 1 ? " has" : "s have")} {networkRows.Sum(row => row.ConnectionCount):N0} connections open right now.");
        }
        catch (OperationCanceledException) { NetworkWait.Cancel(); Say(NetOnlineSay, "Stopped before it finished. Nothing was changed."); }
        finally
        {
            networkCancel?.Dispose(); networkCancel = null;
            NetOnlineButton.IsEnabled = true;
        }
    }

    // Delay check: how quickly the router, the internet and website names answer (median of three tries); Cancel.
    private void NetDelay_Click(object sender, RoutedEventArgs e) => _ = MeasureNetworkDelayAsync();

    internal async Task MeasureNetworkDelayAsync()
    {
        if (netDelayCancel != null) return;
        netDelayCancel = new CancellationTokenSource();
        NetDelayButton.IsEnabled = false;
        NetDelayList.ItemsSource = null; NetDelayNote.Visibility = Visibility.Collapsed;
        NetDelayWait.Begin("Measuring the delay", 8, "Your router, the internet and website names");
        NetDelayWait.AllowCancel(() => netDelayCancel?.Cancel());
        try
        {
            var delays = await NetworkPath.MeasureAsync(NetworkTools, netDelayCancel.Token);
            await NetDelayWait.FinishAsync();
            static NetDelayRow Row(string name, int? ms) => new(name, ms is int value ? Math.Clamp(value / 100.0, 0.02, 1) : 0, ms is int shown ? $"{shown} ms" : "No answer");
            NetDelayList.ItemsSource = new[] { Row("Your router", delays.Router), Row("The internet", delays.Internet), Row("Website names", delays.Names) };
            Say(NetDelayNote, NetworkPath.DelayNote(delays));
        }
        catch (OperationCanceledException) { NetDelayWait.Cancel(); Say(NetDelayNote, "Stopped. Nothing was measured."); }
        finally
        {
            netDelayCancel?.Dispose(); netDelayCancel = null;
            NetDelayButton.IsEnabled = true;
        }
    }
}
