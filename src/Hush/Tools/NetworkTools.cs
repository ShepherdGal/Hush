using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace Hush;

// Repair > Network (Phase B): on-demand active TCP connections snapshot (no polling timer),
// plus safe repair actions (Flush DNS cache, Reset Winsock & TCP/IP) with consent and logging.

internal sealed record NetworkConnectionRow(string AppName, int ProcessId, int ConnectionCount, string RemoteSummary);

internal sealed record NetworkActionResult(bool Ok, bool RebootRecommended, string Message);

internal interface INetworkToolsSystem
{
    bool IsAdministrator { get; }
    Task<IReadOnlyList<NetworkConnectionRow>> ListConnectionsAsync(CancellationToken token);
    Task<NetworkActionResult> FlushDnsAsync(CancellationToken token);
    Task<NetworkActionResult> ResetStackAsync(CancellationToken token);

    // Round 2 (owner's pick B): the path check and the new fixes. Reads first; every change is one Windows command through ToolRunner or one WLAN call.
    NetAdapter? ActiveAdapter();
    Task<int?> PingAsync(IPAddress address, CancellationToken token);                 // round trip in ms, null = no answer
    Task<int?> ConnectAsync(IPAddress address, int port, CancellationToken token);     // time to open (and close) a connection, null = none
    Task<int?> ResolveAsync(string host, CancellationToken token);                     // time to look the name up, null = no answer
    Task<NetworkActionResult> RenewAddressAsync(NetAdapter adapter, CancellationToken token);
    DnsSetting ReadDns(NetAdapter adapter);
    Task<NetworkActionResult> SetDnsAsync(NetAdapter adapter, DnsSetting target, CancellationToken token);
    IReadOnlyList<WifiNetwork> SavedWifi();
    string? ForgetWifi(WifiNetwork network);   // null on success, otherwise one plain sentence
}

internal sealed partial class RealNetworkToolsSystem : INetworkToolsSystem
{
    public bool IsAdministrator => WindowsSystemTools.IsElevated();

    public Task<IReadOnlyList<NetworkConnectionRow>> ListConnectionsAsync(CancellationToken token) =>
        Task.Run(() => ReadTcpConnections(token), token);

    public async Task<NetworkActionResult> FlushDnsAsync(CancellationToken token)
    {
        var (code, output) = await RunCommandAsync("ipconfig.exe", ["/flushdns"], token);
        return code == 0
            ? new(true, false, "Cleared. Windows asks for website addresses fresh.")
            : new(false, false, "Windows could not clear the name cache.");
    }

    public async Task<NetworkActionResult> ResetStackAsync(CancellationToken token)
    {
        var winsock = await RunCommandAsync("netsh.exe", ["winsock", "reset"], token);
        if (token.IsCancellationRequested) return new(false, false, "Network reset canceled.");
        var ip = await RunCommandAsync("netsh.exe", ["int", "ip", "reset"], token);
        bool ok = winsock.ExitCode == 0 && ip.ExitCode == 0;
        return ok
            ? new(true, true, "Winsock and TCP/IP stack reset. Restart your PC to apply the changes.")
            : new(false, false, "Could not reset the network stack completely (administrator mode is required).");
    }

    internal static async Task<(int ExitCode, string Output)> RunCommandAsync(string exe, string[] args, CancellationToken token)
    {
        try
        {
            var result = await ToolRunner.RunAsync(new ToolStart { File = WindowsTool.In(exe), Arguments = args, Limit = TimeSpan.FromMinutes(2) }, token);
            if (result.End == ToolEnd.Canceled) return (-1, "Canceled");
            if (result.End == ToolEnd.TimedOut) return (-1, exe + " did not answer.");
            return (result.ExitCode, (result.Output + "\n" + result.Error).Trim());
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (-1, ex.Message);
        }
    }

    internal static IReadOnlyList<NetworkConnectionRow> ReadTcpConnections(CancellationToken token)
    {
        var byPid = new Dictionary<int, List<string>>();
        if (!TryGetExtendedTcpTable(byPid, token))
        {
            try
            {
                foreach (var conn in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections())
                {
                    if (token.IsCancellationRequested) break;
                    if (!byPid.TryGetValue(0, out var list)) byPid[0] = list = [];
                    list.Add(conn.RemoteEndPoint.ToString());
                }
            }
            catch (NetworkInformationException) { }
        }

        var rows = new List<NetworkConnectionRow>(byPid.Count);
        foreach (var (pid, endpoints) in byPid)
        {
            if (token.IsCancellationRequested) break;
            string name = ResolveProcessName(pid);
            var distinct = endpoints.Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToList();
            string summary = distinct.Count == 0 ? "Local" : string.Join(", ", distinct) + (endpoints.Count > distinct.Count ? $" (+{endpoints.Count - distinct.Count} more)" : "");
            rows.Add(new(name, pid, endpoints.Count, summary));
        }

        return rows
            .OrderByDescending(r => r.ConnectionCount)
            .ThenBy(r => r.AppName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string ResolveProcessName(int pid)
    {
        if (pid <= 0) return "System";
        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return $"Process {pid}";
        }
    }

    private static bool TryGetExtendedTcpTable(Dictionary<int, List<string>> byPid, CancellationToken token)
    {
        const int AfInet = 2;
        const int TcpTableOwnerPidAll = 5;
        int bufferSize = 0;
        uint status = GetExtendedTcpTable(IntPtr.Zero, ref bufferSize, false, AfInet, TcpTableOwnerPidAll, 0);
        if (bufferSize <= 0) return false;

        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            status = GetExtendedTcpTable(buffer, ref bufferSize, false, AfInet, TcpTableOwnerPidAll, 0);
            if (status != 0) return false;

            int count = Marshal.ReadInt32(buffer);
            IntPtr rowPtr = IntPtr.Add(buffer, 4);
            int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            for (int i = 0; i < count; i++)
            {
                if (token.IsCancellationRequested) break;
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);
                if (row.State is 2 or 1) continue; // skip LISTEN / CLOSED
                int pid = unchecked((int)row.OwningPid);
                var ip = new IPAddress(row.RemoteAddr);
                int port = IPAddress.NetworkToHostOrder((short)row.RemotePort) & 0xFFFF;
                if (!byPid.TryGetValue(pid, out var list)) byPid[pid] = list = [];
                list.Add($"{ip}:{port}");
            }
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }
}
