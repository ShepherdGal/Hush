using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Hush;

// Performance > RAM & Leaks (Phase C): on-demand memory breakdown & process handle/GDI/User object inspector.
// No background polling timer. Protected system processes are never ended.

internal sealed record MemorySnapshot(
    long TotalBytes,
    long InUseBytes,
    long StandbyBytes,
    long AvailableBytes,
    IReadOnlyList<ProcessLeakInfo> Processes);

internal sealed record ProcessLeakInfo(
    int ProcessId,
    string Name,
    long WorkingSetBytes,
    int HandleCount,
    int GdiObjects,
    int UserObjects,
    bool IsProtected,
    DateTime? StartTime = null)
{
    // Owner, November 28, 2026: flag only clearly unusual counts (browsers and big apps pass 5,000 handles normally) and call it "Unusually high", not a leak.
    internal const int HandleLimit = 20_000, GdiLimit = 5_000, UserLimit = 5_000;
    public bool UnusuallyHigh => HandleCount >= HandleLimit || GdiObjects >= GdiLimit || UserObjects >= UserLimit;
}

internal sealed record MemoryActionResult(bool Ok, string Message);

internal interface IMemoryInspectorSystem
{
    bool IsAdministrator { get; }
    Task<MemorySnapshot> SnapshotAsync(CancellationToken token);
    Task<MemoryActionResult> EndProcessAsync(int processId, string name, DateTime? startTime, CancellationToken token);
    Task<MemoryActionResult> TrimStandbyCacheAsync(CancellationToken token);
}

internal sealed class RealMemoryInspectorSystem : IMemoryInspectorSystem
{
    // Windows' own processes and security software (the shared Open apps list) plus a few more that must never be ended from here.
    private static readonly HashSet<string> ExtraProtected = new(StringComparer.OrdinalIgnoreCase) { "Hush", "Hush-Portable", "Hush-Setup" };

    internal static bool IsProtectedProcess(int pid, string name, string? path, int session, int ownSession) =>
        pid <= 4 || pid == Environment.ProcessId || session != ownSession
        || WindowsProcessManager.Protected.Contains(name) || ExtraProtected.Contains(name)
        || path == null   // a program whose file Hush cannot read is never offered
        || path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\", StringComparison.OrdinalIgnoreCase)
        || WindowsProcessManager.SecurityPath.IsMatch(path);

    public bool IsAdministrator => WindowsSystemTools.IsElevated();

    public Task<MemorySnapshot> SnapshotAsync(CancellationToken token) =>
        Task.Run(() => CaptureSnapshot(token), token);

    // Ends exactly the process that was listed: the id, the name and the start time are checked again, so a reused id never ends another program.
    // Asks it to close first; only what is still running after 1.5 s is ended. Logged to Logs\process-ends.jsonl like Open apps.
    public Task<MemoryActionResult> EndProcessAsync(int processId, string name, DateTime? startTime, CancellationToken token) =>
        Task.Run(() =>
        {
            try
            {
                using var proc = Process.GetProcessById(processId);
                string? path = ImagePath(proc.Id);
                if (!proc.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase) || startTime == null || SafeStart(proc) != startTime)
                    return new MemoryActionResult(false, $"{name} is no longer running (refresh the list).");
                if (IsProtectedProcess(processId, proc.ProcessName, path, proc.SessionId, Process.GetCurrentProcess().SessionId))
                    return new MemoryActionResult(false, $"{name} is part of Windows or security software and is never closed from here.");
                bool closed = proc.CloseMainWindow() && proc.WaitForExit(1500);
                if (!closed) proc.Kill(entireProcessTree: false);
                Log(name, path, closed);
                return new MemoryActionResult(true, $"Closed {name}.");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return new MemoryActionResult(false, $"Could not close {name}: {ex.Message}");
            }
        }, token);

    private static void Log(string name, string? path, bool closed)
    {
        try
        {
            string directory = MainWindow.ProcessLogDirectory ?? Path.Combine(CleanupEngine.DataDirectory, "Logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "process-ends.jsonl"), System.Text.Json.JsonSerializer.Serialize(new
            { utc = DateTime.UtcNow, app = name, path, kind = "RamTool", processes = 1, closed = closed ? 1 : 0, ended = closed ? 0 : 1 }) + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static DateTime? SafeStart(Process proc)
    {
        try { return proc.StartTime.ToUniversalTime(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
    }

    // The program's file, read with the light query right (works for most processes without opening them fully).
    private static string? ImagePath(int pid)
    {
        IntPtr handle = OpenProcess(0x1000, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new char[1024];
            int size = buffer.Length;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? new string(buffer, 0, size) : null;
        }
        finally { CloseHandle(handle); }
    }

    // GDI and User object counts with the same light handle (no exception per process that refuses full access).
    private static (int Gdi, int User) GuiCounts(int pid)
    {
        IntPtr handle = OpenProcess(0x1000, false, pid);
        if (handle == IntPtr.Zero) return (0, 0);
        try { return ((int)GetGuiResources(handle, 0), (int)GetGuiResources(handle, 1)); }
        finally { CloseHandle(handle); }
    }

    public Task<MemoryActionResult> TrimStandbyCacheAsync(CancellationToken token) =>
        Task.Run(() =>
        {
            if (!IsAdministrator)
                return new MemoryActionResult(false, "Administrator mode is required to trim the standby cache.");
            if (!EnablePrivilege("SeProfileSingleProcessPrivilege"))
                return new MemoryActionResult(false, "Could not enable the required Windows memory privilege.");

            const int SystemMemoryListInformation = 80;
            int command = 4; // MemoryPurgeStandbyList
            int status = NtSetSystemInformation(SystemMemoryListInformation, ref command, sizeof(int));
            return status == 0
                ? new MemoryActionResult(true, "Standby cache cleared. Windows will refill it naturally as you use your PC.")
                : new MemoryActionResult(false, $"Windows returned status 0x{status:X8} while clearing the standby cache.");
        }, token);

    private static MemorySnapshot CaptureSnapshot(CancellationToken token)
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        GlobalMemoryStatusEx(ref mem);
        long total = (long)mem.ullTotalPhys;
        long available = (long)mem.ullAvailPhys;
        long inUse = Math.Max(0, total - available);

        long standby = 0;
        var perf = new PERFORMANCE_INFORMATION { cb = (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>() };
        if (GetPerformanceInfo(out perf, perf.cb))
        {
            long pageSize = (long)perf.PageSize;
            long cached = (long)perf.SystemCache * pageSize;
            standby = Math.Min(available, cached);
        }

        var list = new List<ProcessLeakInfo>();
        int ownSession = Process.GetCurrentProcess().SessionId;
        var processes = Process.GetProcesses();
        try
        {
            foreach (var proc in processes)
            {
                if (token.IsCancellationRequested) break;
                try
                {
                    int pid = proc.Id;
                    string name = proc.ProcessName;
                    long ws = proc.WorkingSet64;
                    int handles = proc.HandleCount;
                    var (gdi, user) = GuiCounts(pid);
                    string? path = ImagePath(pid);
                    bool isProtected = IsProtectedProcess(pid, name, path, proc.SessionId, ownSession);
                    list.Add(new ProcessLeakInfo(pid, name, ws, handles, gdi, user, isProtected, isProtected ? null : SafeStart(proc)));
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
            }
        }
        finally { foreach (var proc in processes) proc.Dispose(); }

        var sorted = list
            .OrderByDescending(p => p.UnusuallyHigh)
            .ThenByDescending(p => p.WorkingSetBytes)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new MemorySnapshot(total, inUse, standby, available, sorted);
    }

    private static bool EnablePrivilege(string privilege)
    {
        if (!OpenProcessToken(GetCurrentProcess(), 0x0020 | 0x0008, out IntPtr token)) return false;
        try
        {
            if (!LookupPrivilegeValue(null, privilege, out long luid)) return false;
            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = 0x00000002 };
            return AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) && Marshal.GetLastWin32Error() == 0;
        }
        finally { CloseHandle(token); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION pPerformanceInformation, uint cb);

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, char[] buffer, ref int size);

    [DllImport("ntdll.dll")]
    private static extern int NtSetSystemInformation(int SystemInformationClass, ref int SystemInformation, int SystemInformationLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out long lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr TokenHandle, bool DisableAllPrivileges, ref TOKEN_PRIVILEGES NewState, uint BufferLength, IntPtr PreviousState, IntPtr ReturnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public UIntPtr CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public long Luid;
        public uint Attributes;
    }
}
