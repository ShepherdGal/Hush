using System.Globalization;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace Hush;

// Phase 5, feature 5 (owner, December 5, 2026: "recommended features"): clean on a schedule while Hush is closed. One per-user Windows scheduled task
// ("Hush scheduled clean", never the administrator task) starts "<exe>" --scheduled-clean weekly (Sunday) or daily at 12:00; a missed run happens as soon as
// the PC is on again. It always runs with the person's own rights (LeastPrivilege), so it can never raise the rights of the exe it points at. That run has
// no window: a Safe-only scan and clean through the same engine (re-check on delete, audit log, keep-list, empty-folder setting), background priority,
// a time limit, skipped while another Hush runs, and one result line in Logs\scheduled-clean.jsonl. Tests use a fake task and never register a real one.
internal enum CleanSchedule { Off, Weekly, Daily }

internal interface IScheduledCleanTask
{
    // The registered task's definition (XML), or null when there is none.
    string? Read();
    // Registers (or replaces) the task from this definition.
    void Write(string xml);
    void Remove();
}

internal static class ScheduledClean
{
    internal const string TaskName = "Hush scheduled clean", Argument = "--scheduled-clean", LogName = "scheduled-clean.jsonl";
    // The run stops itself after this long (the task's own limit, one hour, is the backstop).
    internal static readonly TimeSpan TimeLimit = TimeSpan.FromMinutes(20);
    // Noon, so a PC that is off at night still gets it; a Sunday as the first day so "weekly" means Sundays. Fixed, so the definition only changes with the exe.
    private const string StartBoundary = "2026-01-04T12:00:00";

    internal static string Id(CleanSchedule schedule) => schedule switch { CleanSchedule.Weekly => "weekly", CleanSchedule.Daily => "daily", _ => "off" };
    internal static CleanSchedule Parse(string? id) => id?.Trim().ToLowerInvariant() switch { "weekly" => CleanSchedule.Weekly, "daily" => CleanSchedule.Daily, _ => CleanSchedule.Off };

    internal static string CurrentUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new IOException("Windows did not report the current user.");
    }

    // The task: this user only, their own rights (never the highest), runs while they are signed in, not on battery, at most one at a time, one hour at most.
    internal static string TaskXml(string exe, string userSid, CleanSchedule schedule)
    {
        if (schedule == CleanSchedule.Off) throw new ArgumentException("An Off schedule has no task.", nameof(schedule));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var when = schedule == CleanSchedule.Daily
            ? new XElement(ns + "ScheduleByDay", new XElement(ns + "DaysInterval", "1"))
            : new XElement(ns + "ScheduleByWeek", new XElement(ns + "DaysOfWeek", new XElement(ns + "Sunday")), new XElement(ns + "WeeksInterval", "1"));
        var document = new XElement(ns + "Task", new XAttribute("version", "1.2"),
            new XElement(ns + "RegistrationInfo", new XElement(ns + "Description", "Hush cleans Safe temporary files on your schedule while it is closed.")),
            new XElement(ns + "Triggers", new XElement(ns + "CalendarTrigger", new XElement(ns + "StartBoundary", StartBoundary), new XElement(ns + "Enabled", "true"), when)),
            new XElement(ns + "Principals", new XElement(ns + "Principal", new XAttribute("id", "Author"),
                new XElement(ns + "UserId", userSid), new XElement(ns + "LogonType", "InteractiveToken"), new XElement(ns + "RunLevel", "LeastPrivilege"))),
            new XElement(ns + "Settings",
                new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"), new XElement(ns + "DisallowStartIfOnBatteries", "true"),
                new XElement(ns + "StopIfGoingOnBatteries", "true"), new XElement(ns + "AllowHardTerminate", "true"), new XElement(ns + "StartWhenAvailable", "true"),
                new XElement(ns + "AllowStartOnDemand", "true"), new XElement(ns + "Enabled", "true"), new XElement(ns + "ExecutionTimeLimit", "PT1H"), new XElement(ns + "Priority", "7")),
            new XElement(ns + "Actions", new XAttribute("Context", "Author"),
                new XElement(ns + "Exec", new XElement(ns + "Command", exe), new XElement(ns + "Arguments", Argument))));
        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n" + document;
    }

    // What a registered definition says: the exe it starts and its schedule (Off when it cannot be read or is not Hush's).
    internal static (string? Exe, CleanSchedule Schedule) Describe(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return (null, CleanSchedule.Off);
        try
        {
            var root = XDocument.Parse(xml.TrimStart((char)0xFEFF)).Root;
            if (root == null) return (null, CleanSchedule.Off);
            XNamespace ns = root.Name.Namespace;
            string? exe = root.Descendants(ns + "Exec").Elements(ns + "Command").FirstOrDefault()?.Value.Trim().Trim('"');
            var schedule = root.Descendants(ns + "ScheduleByDay").Any() ? CleanSchedule.Daily : root.Descendants(ns + "ScheduleByWeek").Any() ? CleanSchedule.Weekly : CleanSchedule.Off;
            return (exe, schedule);
        }
        catch (System.Xml.XmlException) { return (null, CleanSchedule.Off); }
    }

    // Brings the task in line with the choice: removed when Off, (re)registered when it is missing, starts another copy of Hush or has another schedule.
    // Called when the person chooses and at each start of the real window (an update or a moved portable folder changes the path). True when it wrote.
    internal static bool Sync(IScheduledCleanTask task, CleanSchedule schedule, string? exe, string userSid)
    {
        if (schedule == CleanSchedule.Off)
        {
            if (task.Read() == null) return false;
            task.Remove();
            return true;
        }
        if (string.IsNullOrEmpty(exe)) throw new IOException("Windows did not say where Hush is.");
        var (current, registered) = Describe(task.Read());
        if (registered == schedule && current != null && string.Equals(Path.GetFullPath(current), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase)) return false;
        task.Write(TaskXml(exe, userSid, schedule));
        return true;
    }

    // ----- The run itself (no window) -----

    internal sealed record Outcome(string Result, string Reason, int Deleted = 0, long Bytes = 0, long MeasuredFreed = 0, int EmptyFolders = 0, DateTime WhenUtc = default)
    {
        // One plain line for Settings: when, and what happened.
        internal string Describe(DateTime nowLocal)
        {
            var local = WhenUtc.ToLocalTime();
            string when = local.Date == nowLocal.Date ? "Today " + local.ToString("t", CultureInfo.CurrentCulture)
                : local.Date == nowLocal.Date.AddDays(-1) ? "Yesterday " + local.ToString("t", CultureInfo.CurrentCulture)
                : local.ToString("ddd d MMM, t", CultureInfo.CurrentCulture);
            return Result switch
            {
                "cleaned" => $"Last run {when}: {Sizes.Format(Bytes)} of Safe files cleaned",
                "nothing" => $"Last run {when}: nothing Safe to clean",
                "stopped" => $"Last run {when}: stopped at the time limit after {Sizes.Format(Bytes)}",
                "skipped" => $"Last run {when}: skipped, {Reason}",
                _ => $"Last run {when}: couldn't finish",
            };
        }
    }

    // Everything the run needs, so a test can point it at fixtures: the settings file, the engine, the one-Hush lock and the account check.
    internal sealed record RunContext(string PreferencesPath, string DataDirectory, Func<CleanupEngine> Engine, Func<IDisposable?> AcquireLock, Func<bool> SignedInUser, TimeSpan? Limit = null);

    internal static RunContext DefaultContext() => new(Path.Combine(CleanupEngine.DataDirectory, "settings.json"), CleanupEngine.DataDirectory,
        () => new CleanupEngine(), () => SingleInstance.TryAcquire(SingleInstance.NameFor()), () => AdminMode.Elevation.IsSignedInUser);

    // The run holds the one-Hush lock for as long as it works. A start the person makes meanwhile asks it to stop through this signal (it stops between two
    // files) and waits for it to end, so opening Hush always wins over the scheduled clean.
    private static string StopName => SingleInstance.NameFor("HushScheduledStop");
    private static string RunName => SingleInstance.NameFor("HushScheduledRun");

    // Called by a start that could not take the one-Hush lock. True when a scheduled clean was running (it has now ended, or 15 s passed).
    internal static bool StopRunning(TimeSpan? wait = null)
    {
        if (!EventWaitHandle.TryOpenExisting(StopName, out var stop)) return false;
        using (stop) stop.Set();
        if (!Mutex.TryOpenExisting(RunName, out var run)) return true;
        using (run)
        {
            try { if (run.WaitOne(wait ?? TimeSpan.FromSeconds(15))) run.ReleaseMutex(); }
            catch (AbandonedMutexException) { try { run.ReleaseMutex(); } catch (ApplicationException) { } }
        }
        return true;
    }

    // Runs one scheduled clean and writes its line. Never throws. Everything happens on the calling thread (the run mutex belongs to it).
    internal static Outcome Run(RunContext context)
    {
        Outcome outcome;
        IDisposable? held = null;
        Mutex? running = null;
        try
        {
            held = context.AcquireLock();
            if (held == null) outcome = new("skipped", "Hush was open");
            else if (!context.SignedInUser()) outcome = new("skipped", "Hush runs as another account than the one signed in");
            else
            {
                var prefs = Preferences.Load(context.PreferencesPath);
                if (Parse(prefs.Boost.Schedule) == CleanSchedule.Off || !prefs.Boost.ScheduleConsent) outcome = new("skipped", "Clean on a schedule is off");
                else
                {
                    running = new Mutex(true, RunName, out bool owned);
                    if (!owned) { running.Dispose(); running = null; }
                    using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopName);
                    using var person = new CancellationTokenSource();
                    var wait = ThreadPool.RegisterWaitForSingleObject(stop, (_, _) => { try { person.Cancel(); } catch (ObjectDisposedException) { } }, null, Timeout.Infinite, true);
                    try { outcome = Clean(context, prefs, person.Token); }
                    finally { wait.Unregister(null); }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException or WaitHandleCannotBeOpenedException)
        { outcome = new("failed", ex.Message); }
        finally
        {
            held?.Dispose();   // first the one-Hush lock, so the start that waits on the run mutex finds it free
            if (running != null) { try { running.ReleaseMutex(); } catch (ApplicationException) { } running.Dispose(); }
        }
        outcome = outcome with { WhenUtc = DateTime.UtcNow };
        Write(context.DataDirectory, outcome);
        return outcome;
    }

    private static Outcome Clean(RunContext context, Preferences prefs, CancellationToken person)
    {
        var engine = context.Engine();
        // The person's own rules: the keep-list and the empty-folder setting (their own folders are Review items, never in a Safe-only scan).
        engine.Keep = new KeepList(prefs.KeepFiles, prefs.KeepFolders, prefs.KeepCategories);
        engine.RemoveEmptyFolders = prefs.RemoveEmptyFolders;
        using var limit = new CancellationTokenSource(context.Limit ?? TimeLimit);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, person);
        // Safe items only, at background priority; every delete is re-checked and logged by the engine (Cleaning History reads that log).
        var result = new SmartBoostController(engine).RunAutomaticBoost(either.Token);
        string why = person.IsCancellationRequested ? "you opened Hush" : "the time limit was reached";
        if (result == null) return either.IsCancellationRequested ? new("stopped", why) : new("nothing", "");
        return new(result.Stopped ? "stopped" : "cleaned", result.Stopped ? why : "", result.Deleted, result.Bytes, result.MeasuredFreed, result.EmptyFolders);
    }

    private static string LogPath(string dataDirectory) => Path.Combine(dataDirectory, "Logs", LogName);

    private static void Write(string dataDirectory, Outcome outcome)
    {
        try
        {
            string path = LogPath(dataDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!CleanupEngine.SafePath(Path.GetDirectoryName(path)!, dataDirectory) || (File.Exists(path) && !CleanupEngine.SafePath(path, dataDirectory))) return;   // never through a link
            string line = JsonSerializer.Serialize(new
            {
                time = outcome.WhenUtc.ToString("o", CultureInfo.InvariantCulture), result = outcome.Result, reason = outcome.Reason,
                deleted = outcome.Deleted, bytes = outcome.Bytes, measuredFreed = outcome.MeasuredFreed, emptyFolders = outcome.EmptyFolders,
            });
            File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // The newest line of the log (reads only its last 8 KB), or null when there has been no run.
    internal static Outcome? LastRun(string dataDirectory)
    {
        try
        {
            string path = LogPath(dataDirectory);
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long start = Math.Max(0, stream.Length - 8192);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? last = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault(line => line.StartsWith('{'));
            if (last == null) return null;
            using var json = JsonDocument.Parse(last);
            var root = json.RootElement;
            string Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            long Number(string name) => root.TryGetProperty(name, out var value) && value.TryGetInt64(out long number) ? number : 0;
            if (!DateTime.TryParse(Text("time"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when)) return null;
            return new(Text("result"), Text("reason"), (int)Number("deleted"), Number("bytes"), Number("measuredFreed"), (int)Number("emptyFolders"), when.ToUniversalTime());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}

// The real task: schtasks.exe with an XML definition, for this user and with their own rights, so no administrator rights are needed to register it.
// An elevated Hush stages the definition only in the administrator-only folder (a file other programs can change could be swapped between writing it and
// handing it over, and an elevated schtasks could then register a task of their choosing with the highest rights); a normal Hush uses its own data folder.
internal sealed class SchtasksScheduledClean : IScheduledCleanTask
{
    private static (int Code, string Output) Run(params string[] arguments)
    {
        var result = ToolRunner.Run(new ToolStart { File = WindowsTool.In("schtasks.exe"), Arguments = arguments, Limit = TimeSpan.FromSeconds(30) });
        if (!result.Exited) throw new IOException("The task scheduler did not answer.");
        return (result.ExitCode, result.Output + result.Error);
    }

    public string? Read()
    {
        var result = ToolRunner.Run(new ToolStart { File = WindowsTool.In("schtasks.exe"), Arguments = ["/Query", "/TN", ScheduledClean.TaskName, "/XML"], Limit = TimeSpan.FromSeconds(30) });
        if (!result.Exited) throw new IOException("The task scheduler did not answer.");
        return result.ExitCode == 0 && result.Output.Contains("<Task", StringComparison.Ordinal) ? result.Output : null;
    }

    public void Write(string xml)
    {
        string folder = AdminMode.Elevation.IsElevated ? AdminOnlyDirectory.Ensure(HushSetup.AdminHelperRoot) : Directory.CreateDirectory(CleanupEngine.DataDirectory).FullName;
        string file = Path.Combine(folder, "hush-scheduled-clean-" + Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            File.WriteAllText(file, xml, Encoding.Unicode);
            var (code, output) = Run("/Create", "/TN", ScheduledClean.TaskName, "/XML", file, "/F");
            if (code != 0) throw new IOException("Windows did not register the scheduled clean: " + output.Trim());
        }
        finally { try { File.Delete(file); } catch { } }
    }

    public void Remove()
    {
        if (Read() == null) return;
        var (code, output) = Run("/Delete", "/TN", ScheduledClean.TaskName, "/F");
        if (code != 0) throw new IOException("Windows did not remove the scheduled clean: " + output.Trim());
    }
}
