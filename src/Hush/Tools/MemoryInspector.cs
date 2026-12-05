using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Hush;

// Performance > Memory (Phase C, rebuilt in Phase 4F; owner, December 5, 2026: "Memory", not "RAM & Leaks"): an on-demand look at Windows memory and at
// each program's share of it, grouped by app. No background polling timer. Protected processes are never closed, trimmed or reopened.

internal sealed record MemorySnapshot(
    long TotalBytes,
    long InUseBytes,
    long StandbyBytes,
    long AvailableBytes,
    IReadOnlyList<ProcessLeakInfo> Processes);

// One process. Path groups the parts of one app; HasWindow says the part has a window of its own (only such apps may be closed and reopened);
// AppName is the program's own description; LockReason says in plain words why Hush leaves it alone (null = Hush may act on it).
internal sealed record ProcessLeakInfo(
    int ProcessId,
    string Name,
    long WorkingSetBytes,
    int HandleCount,
    int GdiObjects,
    int UserObjects,
    bool IsProtected,
    DateTime? StartTime = null,
    string? Path = null,
    bool HasWindow = false,
    string? AppName = null,
    string? LockReason = null)
{
    // Owner, November 28, 2026: flag only clearly unusual counts (browsers and big apps pass 5,000 handles normally). Phase 4F: the person reads
    // "holding an unusual number of open items", never "handles" or "GDI".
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
    // Phase 4F: the same safe request Boost makes (EmptyWorkingSet), for the parts of ONE app. Nothing closes.
    Task<MemoryActionResult> FreeIdleMemoryAsync(string appName, IReadOnlyList<ProcessLeakInfo> parts, CancellationToken token);
    // Phase 4F: closes the parts of one app (asked first, ended after a moment); reopen starts its program file again (apps with a window only).
    Task<MemoryActionResult> CloseAppAsync(string appName, IReadOnlyList<ProcessLeakInfo> parts, bool reopen, CancellationToken token);
}

internal sealed class RealMemoryInspectorSystem : IMemoryInspectorSystem
{
    // Windows' own processes and security software (the shared Open apps list) plus a few more that must never be ended from here.
    private static readonly HashSet<string> ExtraProtected = new(StringComparer.OrdinalIgnoreCase) { "Hush", "Hush-Portable", "Hush-Setup" };

    internal static bool IsProtectedProcess(int pid, string name, string? path, int session, int ownSession) =>
        ProtectionReason(pid, name, path, session, ownSession) != null;

    // Phase 4F: why a program can never be closed, trimmed or reopened from here, in the words its lock badge shows (null = it can be).
    // Order: Hush itself, Windows' own names, security software, Windows' folder, another account's session; a program whose file Hush cannot even
    // read is protected by Windows.
    internal static string? ProtectionReason(int pid, string name, string? path, int session, int ownSession)
    {
        if (pid == Environment.ProcessId || ExtraProtected.Contains(name)) return "Hush itself";
        if (pid <= 4 || WindowsProcessManager.Protected.Contains(name)) return "Part of Windows";
        if (WindowsProcessManager.SecurityPath.IsMatch(path ?? name)) return "Security software";
        if (path != null && path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\", StringComparison.OrdinalIgnoreCase)) return "Part of Windows";
        if (session != ownSession) return "Another account's program";
        if (path == null) return "Protected by Windows";
        return null;
    }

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
                    return new MemoryActionResult(false, $"{name} is no longer running (measure again).");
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

    // The same request Boost makes, for one app's parts: each part is checked again (same name, same start, still not protected) first.
    public Task<MemoryActionResult> FreeIdleMemoryAsync(string appName, IReadOnlyList<ProcessLeakInfo> parts, CancellationToken token) =>
        Task.Run(() =>
        {
            long before = 0, after = 0; int asked = 0;
            int own = Process.GetCurrentProcess().SessionId;
            foreach (var part in parts)
            {
                if (token.IsCancellationRequested) break;
                using var proc = Same(part, own);
                if (proc == null) continue;
                IntPtr handle = OpenProcess(0x0100 | 0x1000, false, part.ProcessId);   // set quota + limited query: all EmptyWorkingSet needs
                if (handle == IntPtr.Zero) continue;
                try
                {
                    long was = proc.WorkingSet64;
                    if (!EmptyWorkingSet(handle)) continue;
                    proc.Refresh();
                    before += was; after += proc.WorkingSet64; asked++;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                finally { CloseHandle(handle); }
            }
            return asked == 0
                ? new MemoryActionResult(false, $"{appName} is no longer running, or Windows did not allow it. Nothing was changed.")
                : new MemoryActionResult(true, $"Windows set {InstalledProgram.FormatBytes(Math.Max(0, before - after))} of {appName}'s idle memory aside. Nothing was closed; it comes back as {appName} needs it.");
        }, token);

    // Closes every part of one app: windows are asked to close first, whatever still runs after 1.5 s is ended. Reopen starts the program file of its
    // window again as the signed-in person (through the desktop shell when Hush runs as administrator). Logged to Logs\process-ends.jsonl.
    public Task<MemoryActionResult> CloseAppAsync(string appName, IReadOnlyList<ProcessLeakInfo> parts, bool reopen, CancellationToken token) =>
        Task.Run(() =>
        {
            int own = Process.GetCurrentProcess().SessionId;
            var live = parts.Select(part => Same(part, own)).OfType<Process>().ToList();
            try
            {
                if (live.Count == 0) return new MemoryActionResult(false, $"{appName} is no longer running (check again).");
                string? program = parts.FirstOrDefault(part => part.HasWindow)?.Path;
                bool asked = false;
                foreach (var proc in live) { try { asked |= proc.CloseMainWindow(); } catch (InvalidOperationException) { } }
                var clock = Stopwatch.StartNew();
                if (asked)
                    foreach (var proc in live)
                    {
                        int left = 1500 - (int)clock.ElapsedMilliseconds;
                        if (left <= 0) break;
                        try { proc.WaitForExit(left); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    }
                int ended = 0;
                foreach (var proc in live.Where(p => !Gone(p)))
                {
                    try { proc.Kill(entireProcessTree: false); proc.WaitForExit(1500); ended++; }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
                bool allGone = live.All(Gone);
                Log(appName, program, allGone && ended == 0);
                if (!allGone) return new MemoryActionResult(false, $"Part of {appName} is still running. Windows did not let Hush end it.");
                if (!reopen || program == null) return new MemoryActionResult(true, $"Closed {appName}.");
                try
                {
                    if (IsAdministrator) Process.Start(new ProcessStartInfo(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + program + "\"") { UseShellExecute = false });
                    else Process.Start(new ProcessStartInfo(program) { UseShellExecute = true });
                    return new MemoryActionResult(true, $"Closed {appName} and started it again.");
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
                {
                    return new MemoryActionResult(false, $"Closed {appName}, but it could not be started again: {ex.Message}");
                }
            }
            finally { foreach (var proc in live) proc.Dispose(); }
        }, token);

    // The process that was listed, if it is still the same program (name and start time) and still not protected; null otherwise.
    private static Process? Same(ProcessLeakInfo part, int ownSession)
    {
        if (part.IsProtected || part.StartTime == null) return null;
        try
        {
            var proc = Process.GetProcessById(part.ProcessId);
            if (proc.ProcessName.Equals(part.Name, StringComparison.OrdinalIgnoreCase) && SafeStart(proc) == part.StartTime
                && !IsProtectedProcess(proc.Id, proc.ProcessName, ImagePath(proc.Id), proc.SessionId, ownSession)) return proc;
            proc.Dispose();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { }
        return null;
    }

    private static bool Gone(Process proc)
    {
        try { return proc.HasExited; } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return true; }
    }

    private static void Log(string name, string? path, bool closed)
    {
        try
        {
            string directory = MainWindow.ProcessLogDirectory ?? System.IO.Path.Combine(CleanupEngine.DataDirectory, "Logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(System.IO.Path.Combine(directory, "process-ends.jsonl"), System.Text.Json.JsonSerializer.Serialize(new
            { utc = DateTime.UtcNow, app = name, path, kind = "MemoryTool", processes = 1, closed = closed ? 1 : 0, ended = closed ? 0 : 1 }) + Environment.NewLine);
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
                return new MemoryActionResult(false, "Freeing cached memory needs administrator mode.");
            if (!EnablePrivilege("SeProfileSingleProcessPrivilege"))
                return new MemoryActionResult(false, "Could not enable the required Windows memory privilege.");

            const int SystemMemoryListInformation = 80;
            int command = 4; // MemoryPurgeStandbyList
            int status = NtSetSystemInformation(SystemMemoryListInformation, ref command, sizeof(int));
            return status == 0
                ? new MemoryActionResult(true, "Cached memory freed. Windows fills it again as you use your PC.")
                : new MemoryActionResult(false, $"Windows returned status 0x{status:X8} while freeing cached memory.");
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
        var windowed = WindowsProcessManager.WindowedProcessIds();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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
                    string? reason = ProtectionReason(pid, name, path, proc.SessionId, ownSession);
                    string appName = path == null ? name : names.TryGetValue(path, out var known) ? known : names[path] = WindowsProcessManager.DisplayName(path);
                    list.Add(new ProcessLeakInfo(pid, name, ws, handles, gdi, user, reason != null, reason != null ? null : SafeStart(proc), path, windowed.Contains(pid), appName, reason));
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

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr process);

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

// Phase 4F: the written rules of the Memory tool (shared by the window and the tests).
internal static class MemoryRules
{
    // "Memory is tight" from 80 % used; below that it is fine.
    internal const int TightPercent = 80;
    // "Grew" since the last look: by at least 50 MB AND at least 10 % of what it held then (small wobbles are not growth).
    internal const long GrowthBytes = 50L << 20;
    internal static bool Grew(long before, long now) => now - before >= GrowthBytes && now - before >= before / 10;

    internal static int UsedPercent(MemorySnapshot snap) => snap.TotalBytes <= 0 ? 0 : (int)Math.Round(snap.InUseBytes * 100.0 / snap.TotalBytes);

    // The one verdict line on top: fine, or tight with the share the three biggest apps hold of what is in use.
    internal static string Verdict(MemorySnapshot snap, IReadOnlyList<long> appBytes)
    {
        int used = UsedPercent(snap);
        if (used < TightPercent) return $"Memory is fine: {used} % used";
        var top = appBytes.OrderByDescending(b => b).Take(3).ToList();
        int share = snap.InUseBytes <= 0 ? 0 : (int)Math.Round(top.Sum() * 100.0 / snap.InUseBytes);
        return $"Memory is tight: {used} % used, and {top.Count} program{(top.Count == 1 ? "" : "s")} hold {share} % of it";
    }
}
