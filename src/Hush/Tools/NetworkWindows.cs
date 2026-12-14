using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Hush;

// The real Windows side of Repair > Network round 2 (owner's pick B). Reads use .NET's network information, a ping, a name lookup and the registry
// (one key per adapter, read-only); changes use ipconfig and netsh through ToolRunner (full System32 paths) and Windows' WLAN service for Wi-Fi.
// Tests never reach this class: every test window gets RepairToolsChecks.FakeNetworkTools.
internal sealed partial class RealNetworkToolsSystem
{
    private static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(2), NameLimit = TimeSpan.FromSeconds(3);

    public NetAdapter? ActiveAdapter()
    {
        try
        {
            var wifi = WifiNow();
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var properties = adapter.GetIPProperties();
                var gateway = properties.GatewayAddresses.Select(entry => entry.Address)
                    .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !address.Equals(IPAddress.Any))
                    ?? properties.GatewayAddresses.Select(entry => entry.Address).FirstOrDefault(address => !address.Equals(IPAddress.IPv6Any));
                if (gateway == null) continue;
                IPv4InterfaceProperties? v4 = null; IPv6InterfaceProperties? v6 = null;
                try { v4 = properties.GetIPv4Properties(); } catch (NetworkInformationException) { }
                try { v6 = properties.GetIPv6Properties(); } catch (NetworkInformationException) { }
                bool wireless = adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                string ssid = wireless && Guid.TryParse(adapter.Id, out var id) && wifi.TryGetValue(id, out var name) ? name : "";
                return new(adapter.Id, adapter.Name, wireless, gateway, v4?.Index, v6?.Index, v4?.IsDhcpEnabled ?? false, ssid);
            }
        }
        catch (NetworkInformationException) { }
        return null;
    }

    public async Task<int?> PingAsync(IPAddress address, CancellationToken token)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(address, ProbeLimit, null, null, token);
            return reply.Status == IPStatus.Success ? (int)Math.Max(1, reply.RoundtripTime) : null;
        }
        catch (PingException) { return null; }
    }

    public async Task<int?> ConnectAsync(IPAddress address, int port, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(ProbeLimit);
        using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        var clock = Stopwatch.StartNew();
        try { await socket.ConnectAsync(address, port, limit.Token); return (int)Math.Max(1, clock.ElapsedMilliseconds); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (SocketException) { return null; }
    }

    public async Task<int?> ResolveAsync(string host, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(NameLimit);
        var clock = Stopwatch.StartNew();
        try { return (await Dns.GetHostAddressesAsync(host, limit.Token)).Length > 0 ? (int)Math.Max(1, clock.ElapsedMilliseconds) : null; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (SocketException) { return null; }
    }

    // Lets go of the address and asks the router for a fresh one, for this one connection only; then reads the new address back.
    public async Task<NetworkActionResult> RenewAddressAsync(NetAdapter adapter, CancellationToken token)
    {
        if (!adapter.Dhcp) return new(false, false, "This connection has a fixed address, so there is nothing to renew.");
        if (adapter.Name.IndexOfAny(['*', '"', '?']) >= 0) return new(false, false, "Hush cannot name this connection safely to Windows, so nothing was changed.");
        var release = await RunCommandAsync("ipconfig.exe", ["/release", adapter.Name], CancellationToken.None);
        var renew = await RunCommandAsync("ipconfig.exe", ["/renew", adapter.Name], CancellationToken.None);
        if (renew.ExitCode != 0) renew = await RunCommandAsync("ipconfig.exe", ["/renew", adapter.Name], CancellationToken.None);
        string? now = AddressOf(adapter.Id);
        if (renew.ExitCode == 0 && now != null) return new(true, false, $"Renewed. This PC's address is now {now}.");
        if (release.ExitCode != 0 && release.Output.Contains("elevation", StringComparison.OrdinalIgnoreCase)) return new(false, false, "Renewing the address needs administrator mode. Nothing was changed.");
        return new(false, false, now == null ? "The router did not give a new address yet. Wait a moment, or restart the router." : $"Windows could not renew the address. This PC's address is {now}.");
    }

    private static string? AddressOf(string id)
    {
        try
        {
            var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(item => item.Id == id);
            return adapter?.GetIPProperties().UnicastAddresses.Select(entry => entry.Address).FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork)?.ToString();
        }
        catch (NetworkInformationException) { return null; }
    }

    public DnsSetting ReadDns(NetAdapter adapter)
    {
        static string[] Read(string stack, string id)
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{stack}\Parameters\Interfaces\{id}");
            return (key?.GetValue("NameServer") as string ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(address => IPAddress.TryParse(address, out _)).ToArray();
        }
        try
        {
            string[] v4 = Read("Tcpip", adapter.Id), v6 = Read("Tcpip6", adapter.Id);
            return v4.Length + v6.Length == 0 ? DnsSetting.Auto : new(false, v4, v6);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { return DnsSetting.Auto; }
    }

    // Sets the DNS servers of this one connection (IPv4 and, where it has it, IPv6) with netsh by interface number, then reads them back.
    public async Task<NetworkActionResult> SetDnsAsync(NetAdapter adapter, DnsSetting target, CancellationToken token)
    {
        if (target.V4.Concat(target.V6).Any(address => !IPAddress.TryParse(address, out _))) return new(false, false, "That is not a DNS address. Nothing was changed.");
        if (adapter.V4Index == null && adapter.V6Index == null) return new(false, false, "Windows did not name this connection, so nothing was changed.");
        bool ok = true;
        async Task Set(string stack, int? index, IReadOnlyList<string> servers)
        {
            if (index == null) return;
            if (target.Automatic || servers.Count == 0) { ok &= (await RunCommandAsync("netsh.exe", ["interface", stack, "set", "dnsservers", $"name={index}", "source=dhcp"], CancellationToken.None)).ExitCode == 0; return; }
            ok &= (await RunCommandAsync("netsh.exe", ["interface", stack, "set", "dnsservers", $"name={index}", "source=static", $"address={servers[0]}", "register=primary", "validate=no"], CancellationToken.None)).ExitCode == 0;
            for (int i = 1; i < servers.Count; i++)
                ok &= (await RunCommandAsync("netsh.exe", ["interface", stack, "add", "dnsservers", $"name={index}", $"address={servers[i]}", $"index={i + 1}", "validate=no"], CancellationToken.None)).ExitCode == 0;
        }
        await Set("ipv4", adapter.V4Index, target.V4);
        await Set("ipv6", adapter.V6Index, target.V6);
        var now = ReadDns(adapter);
        bool same = target.Automatic ? now.Automatic : now.V4.SequenceEqual(target.V4, StringComparer.OrdinalIgnoreCase) && (adapter.V6Index == null || now.V6.SequenceEqual(target.V6, StringComparer.OrdinalIgnoreCase));
        return same ? new(true, false, $"Now using {NetworkPath.Describe(now)}.")
            : new(false, false, (ok ? "Windows did not keep the change" : "Windows refused the change (it needs administrator mode)") + $". It still uses {NetworkPath.Describe(now)}.");
    }

    // ----- Wi-Fi through Windows' WLAN service (read the saved networks; forget one) -----

    public IReadOnlyList<WifiNetwork> SavedWifi()
    {
        var networks = new List<WifiNetwork>();
        WithWlan(handle =>
        {
            var connected = WifiNow(handle);
            foreach (var id in Interfaces(handle))
            {
                if (WlanGetProfileList(handle, id, IntPtr.Zero, out IntPtr list) != 0) continue;
                try
                {
                    int count = Marshal.ReadInt32(list);
                    for (int i = 0; i < count; i++)
                    {
                        string name = Marshal.PtrToStringUni(list + 8 + i * ProfileInfoSize) ?? "";
                        if (name.Length > 0) networks.Add(new(name, connected.TryGetValue(id, out var now) && now == name, id));
                    }
                }
                finally { WlanFreeMemory(list); }
            }
        });
        return networks.OrderByDescending(network => network.Connected).ThenBy(network => network.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public string? ForgetWifi(WifiNetwork network)
    {
        string? problem = "Windows' Wi-Fi service is not running on this PC.";
        WithWlan(handle =>
        {
            var id = network.Interface;
            uint code = WlanDeleteProfile(handle, ref id, network.Name, IntPtr.Zero);
            problem = code switch
            {
                0 => null,
                5 => "Forgetting this network needs administrator mode. Nothing was changed.",
                1168 => "Windows no longer has this network saved.",
                _ => $"Windows refused to forget it (code {code}). Nothing was changed.",
            };
        });
        return problem;
    }

    private static Dictionary<Guid, string> WifiNow()
    {
        var now = new Dictionary<Guid, string>();
        WithWlan(handle => { foreach (var pair in WifiNow(handle)) now[pair.Key] = pair.Value; });
        return now;
    }

    // The profile each Wi-Fi interface is connected with now (wlan_intf_opcode_current_connection = 7; the name sits after two 4-byte fields).
    private static Dictionary<Guid, string> WifiNow(IntPtr handle)
    {
        var now = new Dictionary<Guid, string>();
        foreach (var id in Interfaces(handle))
        {
            var copy = id;
            if (WlanQueryInterface(handle, ref copy, 7, IntPtr.Zero, out _, out IntPtr data, IntPtr.Zero) != 0) continue;
            try { if (Marshal.ReadInt32(data) == 1 && Marshal.PtrToStringUni(data + 8) is { Length: > 0 } name) now[id] = name; }
            finally { WlanFreeMemory(data); }
        }
        return now;
    }

    private static List<Guid> Interfaces(IntPtr handle)
    {
        var ids = new List<Guid>();
        if (WlanEnumInterfaces(handle, IntPtr.Zero, out IntPtr list) != 0) return ids;
        try
        {
            int count = Marshal.ReadInt32(list);
            for (int i = 0; i < count; i++) ids.Add(Marshal.PtrToStructure<Guid>(list + 8 + i * InterfaceInfoSize));
        }
        finally { WlanFreeMemory(list); }
        return ids;
    }

    private static void WithWlan(Action<IntPtr> use)
    {
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out IntPtr handle) != 0) return;   // no Wi-Fi service (a PC without Wi-Fi): nothing to read
            try { use(handle); } finally { _ = WlanCloseHandle(handle, IntPtr.Zero); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    private const int InterfaceInfoSize = 16 + 512 + 4, ProfileInfoSize = 512 + 4;

    [DllImport("wlanapi.dll")] private static extern uint WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr handle);
    [DllImport("wlanapi.dll")] private static extern uint WlanCloseHandle(IntPtr handle, IntPtr reserved);
    [DllImport("wlanapi.dll")] private static extern uint WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);
    [DllImport("wlanapi.dll")] private static extern uint WlanGetProfileList(IntPtr handle, [In] in Guid interfaceId, IntPtr reserved, out IntPtr list);
    [DllImport("wlanapi.dll")] private static extern uint WlanQueryInterface(IntPtr handle, ref Guid interfaceId, int opCode, IntPtr reserved, out uint size, out IntPtr data, IntPtr valueType);
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] private static extern uint WlanDeleteProfile(IntPtr handle, ref Guid interfaceId, string profileName, IntPtr reserved);
    [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr memory);
}
