using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace Hush;

// Owner, November 28, 2026 (picked from the comparison research): Usage now, Game session, Last used for programs and Windows' own slow-start
// measurements. Everything here is read on demand (no timer, no polling) and the parts that change something keep a way back.

// ----- Usage now: what uses the processor, memory, disk and network right now (one 1-second sample, on demand) -----
// Phase 4F: HasWindow = the program has a window of its own (it may hold unsaved work); LeftBehind = why it is a helper its closed app left behind
// (WindowsProcessManager.LeftBehindReason), null otherwise; InFront = the program the person is using right now; LockReason = why Hush can never close it.
internal sealed record UsageRow(int Pid, string Name, string? Path, double CpuPercent, long MemoryBytes, double DiskBytesPerSecond, int Connections, DateTime? StartTime, bool Protected,
    bool HasWindow = false, string? LeftBehind = null, bool InFront = false, string? LockReason = null);

internal interface IUsageSystem
{
    Task<IReadOnlyList<UsageRow>> SampleAsync(CancellationToken token);
}

internal enum CloseAdviceKind { Safe, Choice, Leave }

// Phase 4F, the written rules of Usage Now (owner, December 5, 2026: "red when bad, white when normal or good"; the suggested limits).
// Red: processor over 25 % of the whole PC, memory over 20 % of the PC's memory or over 2 GB, disk over 50 MB a second, more than 50 connections.
// Close advice, worked out per row; Hush closes nothing by itself:
//   Leave it     = Hush can never close it (Part of Windows, Security software, Another account's program, Hush itself), or it helps a device driver
//                  (its file sits in Windows' driver store or a folder named for drivers).
//   Your choice  = it has a window (it may hold unsaved work), it is the program in front, it started less than a minute ago, or it is a quiet
//                  background program.
//   Safe to close = a helper its closed app left behind, or a background program without a window that is red. Never the program in front, never
//                  one that started in the last minute.
internal static class UsageAdvice
{
    internal const double CpuLimit = 25;
    internal const double MemoryShare = 0.20;
    internal const long MemoryLimit = 2L << 30;
    internal const double DiskLimit = 50L << 20;
    internal const int ConnectionLimit = 50;
    internal static readonly TimeSpan Young = TimeSpan.FromMinutes(1);
    private static readonly System.Text.RegularExpressions.Regex DriverHelper = new(@"\\DriverStore\\|\\Drivers?\\|driver", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static bool CpuRed(UsageRow row) => row.CpuPercent > CpuLimit;
    internal static bool MemoryRed(UsageRow row, long totalMemory) => row.MemoryBytes > MemoryLimit || totalMemory > 0 && row.MemoryBytes > totalMemory * MemoryShare;
    internal static bool DiskRed(UsageRow row) => row.DiskBytesPerSecond > DiskLimit;
    internal static bool NetworkRed(UsageRow row) => row.Connections > ConnectionLimit;
    internal static bool AnyRed(UsageRow row, long totalMemory) => CpuRed(row) || MemoryRed(row, totalMemory) || DiskRed(row) || NetworkRed(row);

    internal static (CloseAdviceKind Kind, string Why) Advise(UsageRow row, long totalMemory, DateTime nowUtc)
    {
        if (row.Protected || row.StartTime == null) return (CloseAdviceKind.Leave, row.LockReason ?? "Part of Windows");
        if (row.Path != null && DriverHelper.IsMatch(row.Path)) return (CloseAdviceKind.Leave, "Helps a device driver");
        if (row.InFront) return (CloseAdviceKind.Choice, "You are using it right now");
        if (row.HasWindow) return (CloseAdviceKind.Choice, "Has a window, so it may hold unsaved work");
        if (nowUtc - row.StartTime.Value < Young) return (CloseAdviceKind.Choice, "Started less than a minute ago");
        if (row.LeftBehind != null) return (CloseAdviceKind.Safe, "Left behind by an app you closed");
        if (AnyRed(row, totalMemory)) return (CloseAdviceKind.Safe, "No window, and it uses a lot");
        return (CloseAdviceKind.Choice, "Runs quietly in the background");
    }
}

internal sealed class RealUsageSystem : IUsageSystem
{
    public Task<IReadOnlyList<UsageRow>> SampleAsync(CancellationToken token) => Task.Run(() => Sample(token), token);

    private static IReadOnlyList<UsageRow> Sample(CancellationToken token)
    {
        var first = Read();
        var clock = Stopwatch.StartNew();
        token.WaitHandle.WaitOne(1000);
        token.ThrowIfCancellationRequested();
        var second = Read();
        double seconds = Math.Max(0.2, clock.Elapsed.TotalSeconds);
        var connections = Connections();
        int own = Process.GetCurrentProcess().SessionId, cores = Environment.ProcessorCount;
        // What the close advice needs (Phase 4F): which programs have a window, which one is in front, and who started whom (for left-behind helpers).
        var windowed = WindowsProcessManager.WindowedProcessIds();
        var framePids = WindowsProcessManager.VisibleWindowOwners();
        var parents = WindowsProcessManager.ParentIds();
        int front = 0;
        IntPtr frontWindow = GetForegroundWindow();
        if (frontWindow != IntPtr.Zero) _ = GetWindowThreadProcessId(frontWindow, out front);
        var rows = new List<UsageRow>();
        foreach (var (pid, now) in second)
        {
            if (!first.TryGetValue(pid, out var before) || before.Start != now.Start) continue;   // started in between: no fair difference
            double cpu = (now.Cpu - before.Cpu) / 10_000_000.0 / seconds / cores * 100;
            double disk = Math.Max(0, now.Io - before.Io) / seconds;
            string? reason = RealMemoryInspectorSystem.ProtectionReason(pid, now.Name, now.Path, now.Session, own);
            bool hasWindow = windowed.Contains(pid);
            string? leftBehind = null;
            if (reason == null && !hasWindow && now.Start is { } started)
            {
                try { leftBehind = WindowsProcessManager.LeftBehindReason(pid, now.Name, started.ToLocalTime(), parents, framePids); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            rows.Add(new(pid, now.Name, now.Path, Math.Max(0, cpu), now.Memory, disk, connections.GetValueOrDefault(pid), reason != null ? null : now.Start, reason != null,
                hasWindow, leftBehind, pid == front, reason));
        }
        return rows;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);

    private sealed record Snapshot(string Name, string? Path, long Cpu, long Io, long Memory, int Session, DateTime? Start);

    private static Dictionary<int, Snapshot> Read()
    {
        var result = new Dictionary<int, Snapshot>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    IntPtr handle = OpenProcess(0x1000, false, process.Id);   // the light query right: no exception for most processes
                    long cpu = 0, io = 0; DateTime? start = null; string? path = null;
                    if (handle != IntPtr.Zero)
                    {
                        try
                        {
                            if (GetProcessTimes(handle, out long created, out _, out long kernel, out long user)) { cpu = kernel + user; start = DateTime.FromFileTimeUtc(created); }
                            if (GetProcessIoCounters(handle, out var counters)) io = (long)(counters.ReadTransferCount + counters.WriteTransferCount);
                            var buffer = new char[1024]; int size = buffer.Length;
                            if (QueryFullProcessImageName(handle, 0, buffer, ref size)) path = new string(buffer, 0, size);
                        }
                        finally { CloseHandle(handle); }
                    }
                    result[process.Id] = new(process.ProcessName, path, cpu, io, process.WorkingSet64, process.SessionId, start);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        return result;
    }

    private static Dictionary<int, int> Connections()
    {
        try { return RealNetworkToolsSystem.ReadTcpConnections(CancellationToken.None).GroupBy(r => r.ProcessId).ToDictionary(g => g.Key, g => g.Sum(r => r.ConnectionCount)); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { return []; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr process, int flags, char[] buffer, ref int size);
}

// ----- Game session: pause chosen rarely-needed services and end left-behind helpers while you play; every service comes back afterwards -----
// The list of paused services is saved BEFORE anything is stopped (Windows settings\game-session.json); ending the session (or the next start of Hush
// after a crash) starts each one again and checks it runs. Start types are never changed, so nothing about Windows changes for good. Only services the
// Services card itself offers can be paused, and only while they run; helpers are the Open apps card's "left behind" ones (useless on their own).
internal sealed record GameSessionReport(List<string> Done, List<string> Problems);

internal sealed class GameSession(ServiceTuning services, IServiceSystem system, IProcessManager processes, string directory)
{
    private sealed record Saved(DateTime StartedUtc, List<string> Services);
    private string FilePath => Path.Combine(directory, "game-session.json");
    internal bool Active => File.Exists(FilePath);

    internal IReadOnlyList<ServiceCandidate> PausableServices() => services.Scan().Where(candidate => candidate.Running && !ServiceTuning.NeverTouch.Contains(candidate.Name)).ToList();
    internal IReadOnlyList<AppProcess> Helpers() => processes.ListBackground().Where(app => app.Kind == ProcessKind.LeftBehind && !app.NeedsAdministrator).ToList();

    internal GameSessionReport Start(IReadOnlyCollection<string> serviceNames, IReadOnlyCollection<AppProcess> helpers, CancellationToken token)
    {
        var done = new List<string>(); var problems = new List<string>();
        var offered = PausableServices().ToDictionary(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase);
        var chosen = serviceNames.Where(offered.ContainsKey).Select(name => offered[name]).ToList();
        if (chosen.Count > 0 && !system.IsAdministrator) throw new IOException("Pausing services needs administrator mode. Nothing was changed.");
        if (chosen.Count > 0)
        {
            var saved = new Saved(DateTime.UtcNow, chosen.Select(c => c.Name).ToList());
            Directory.CreateDirectory(directory);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(saved));   // the way back exists before anything is stopped
        }
        foreach (var candidate in chosen)
        {
            token.ThrowIfCancellationRequested();
            try { system.Stop(candidate.Name); }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception) { problems.Add($"{candidate.Title}: {ex.Message}"); continue; }
            if (system.Read(candidate.Name)?.Running == true) problems.Add($"{candidate.Title} is still running"); else done.Add(candidate.Title + " paused");
        }
        foreach (var helper in helpers)
        {
            token.ThrowIfCancellationRequested();
            var outcome = processes.End(helper, token);
            if (outcome.StillRunning > 0) problems.Add($"{helper.Name} is still running"); else done.Add(helper.Name + " ended");
        }
        return new(done, problems);
    }

    // Starts every paused service again and checks it runs; the session file goes only when all are back (or are not services any more).
    internal GameSessionReport End(CancellationToken token)
    {
        var done = new List<string>(); var problems = new List<string>();
        if (!Active) return new(done, problems);
        Saved? saved;
        try { saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(FilePath)); }
        catch (Exception ex) when (ex is IOException or JsonException) { saved = null; }
        var known = services.Scan().Select(candidate => candidate.Name).Concat(ServiceTuning.Catalog.Select(entry => entry.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in saved?.Services ?? [])
        {
            token.ThrowIfCancellationRequested();
            if (!known.Contains(name) || ServiceTuning.NeverTouch.Contains(name)) continue;   // a forged or stale name is never started
            var info = system.Read(name);
            if (info == null) continue;
            if (info.Running) { done.Add(name + " already running"); continue; }
            try { system.Start(name); }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception) { problems.Add($"{name}: {ex.Message}"); continue; }
            if (system.Read(name)?.Running == true) done.Add(name + " running again"); else problems.Add($"{name} did not start");
        }
        if (problems.Count == 0) try { File.Delete(FilePath); } catch (IOException) { }
        return new(done, problems);
    }
}

// ----- Last used: when each installed program was last started, from Windows' own records -----
// UserAssist (this account, programs started from Start, the taskbar or File Explorer; full paths) and Prefetch (every program, administrator only;
// file names). A program is matched by its install folder. No record does not prove a program was never used: Windows keeps a limited history.
internal static class ProgramUsage
{
    internal static Func<IReadOnlyList<(string Path, DateTime When)>> UserAssist = ReadUserAssist;
    internal static Func<IReadOnlyList<(string Exe, DateTime When)>> Prefetch = ReadPrefetch;
    // Programs that run by themselves (updaters, uninstallers, helpers) do not count as the person using the program.
    private static readonly string[] NotUse = ["unins", "uninstall", "update", "updater", "crash", "helper", "setup", "install", "service", "elevat", "report", "notif", "launcher_bg", "maintenance"];

    internal static DateTime? LastUsed(InstalledProgram program, IReadOnlyList<(string Path, DateTime When)> userAssist, IReadOnlyList<(string Exe, DateTime When)> prefetch, Func<string, IReadOnlyCollection<string>> exesIn)
    {
        if (string.IsNullOrWhiteSpace(program.InstallLocation)) return null;
        string folder = Path.TrimEndingDirectorySeparator(program.InstallLocation.Trim().Trim('"')) + Path.DirectorySeparatorChar;
        if (folder.Length < 8) return null;   // never a drive root or a bare system folder
        DateTime? best = null;
        foreach (var (path, when) in userAssist)
            if (path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && Counts(Path.GetFileName(path)) && (best == null || when > best)) best = when;
        var exes = exesIn(folder);
        foreach (var (exe, when) in prefetch)
            if (exes.Contains(exe) && Counts(exe) && (best == null || when > best)) best = when;
        return best;
    }

    private static bool Counts(string exe) => !NotUse.Any(word => exe.Contains(word, StringComparison.OrdinalIgnoreCase));

    // The .exe names inside a program's folder, two levels deep, at most 300 (enough to recognise it; bounded so a huge folder costs nothing).
    internal static IReadOnlyCollection<string> ExesIn(string folder)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.exe", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                names.Add(file.Name);
                if (names.Count >= 300) break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return names;
    }

    private static IReadOnlyList<(string, DateTime)> ReadUserAssist()
    {
        var list = new List<(string, DateTime)>();
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist");
            if (root == null) return list;
            foreach (var guid in root.GetSubKeyNames())
            {
                using var count = root.OpenSubKey(guid + @"\Count");
                if (count == null) continue;
                foreach (var name in count.GetValueNames())
                {
                    if (count.GetValue(name) is not byte[] { Length: >= 68 } data) continue;
                    long filetime = BitConverter.ToInt64(data, 60);
                    if (filetime <= 0) continue;
                    string path = Resolve(Rot13(name));
                    if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) list.Add((path, DateTime.FromFileTimeUtc(filetime)));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) { }
        return list;
    }

    private static IReadOnlyList<(string, DateTime)> ReadPrefetch()
    {
        var list = new List<(string, DateTime)>();
        try
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Prefetch");
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.pf"))
            {
                int dash = file.Name.LastIndexOf('-');
                if (dash > 0) list.Add((file.Name[..dash], file.LastWriteTimeUtc));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return list;
    }

    internal static string Rot13(string text) => new(text.Select(c => c switch
    {
        >= 'a' and <= 'z' => (char)('a' + (c - 'a' + 13) % 26),
        >= 'A' and <= 'Z' => (char)('A' + (c - 'A' + 13) % 26),
        _ => c
    }).ToArray());

    // "{6D809377-6AF0-444B-8957-A3773F02200E}\App\app.exe" -> "C:\Program Files\App\app.exe" (any known folder Windows can name).
    internal static string Resolve(string path)
    {
        if (path.Length < 39 || path[0] != '{' || path[37] != '}' || !Guid.TryParse(path[..38], out var id)) return path;
        if (SHGetKnownFolderPath(id, 0, IntPtr.Zero, out IntPtr result) != 0) return path;
        try { return Marshal.PtrToStringUni(result) + path[38..]; }
        finally { Marshal.FreeCoTaskMem(result); }
    }

    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);
}

// ----- Slow starts: the apps Windows itself measured slowing down start-up (Diagnostics-Performance event 101, the last 60 days) -----
internal sealed record SlowStart(string Exe, string Name, TimeSpan Delay, DateTime When);

internal static class SlowStarts
{
    internal static Func<(IReadOnlyList<SlowStart> Items, string? Note)> Reader = Read;

    private static (IReadOnlyList<SlowStart>, string?) Read()
    {
        var found = new List<SlowStart>();
        try
        {
            var query = new EventLogQuery("Microsoft-Windows-Diagnostics-Performance/Operational", PathType.LogName,
                "*[System[(EventID=101) and TimeCreated[timediff(@SystemTime) <= 5184000000]]]") { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            using var selector = new EventLogPropertySelector(["Event/EventData/Data[@Name='Name']", "Event/EventData/Data[@Name='FriendlyName']", "Event/EventData/Data[@Name='DegradationTime']"]);
            for (int i = 0; i < 400; i++)
            {
                using var record = reader.ReadEvent() as EventLogRecord;
                if (record == null) break;
                var values = record.GetPropertyValues(selector);
                if (values.Count < 3 || values[0] is not string exe || !long.TryParse(values[2]?.ToString(), out long ms) || ms <= 0) continue;
                found.Add(new(exe, values[1] as string ?? exe, TimeSpan.FromMilliseconds(ms), record.TimeCreated ?? DateTime.Now));
            }
        }
        catch (UnauthorizedAccessException) { return ([], "Windows' start-up measurements need administrator mode to read."); }
        catch (Exception ex) when (ex is EventLogException or IOException) { return ([], null); }
        return (found, null);
    }

    // The worst recent delay Windows measured for each program file name (the newest first when equal).
    internal static IReadOnlyDictionary<string, SlowStart> ByExe(IReadOnlyList<SlowStart> items) =>
        items.GroupBy(item => item.Exe, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(item => item.Delay).ThenByDescending(item => item.When).First(), StringComparer.OrdinalIgnoreCase);
}
