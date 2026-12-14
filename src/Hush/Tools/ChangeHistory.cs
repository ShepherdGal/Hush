using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Media;

namespace Hush;

// Phase 5 (3-4), December 5, 2026 (owner: "recommended features"; recommended options taken): Tools > History.
// Changes and Undo lists, in one place, everything Hush changed in Windows that it can still put back, read only when the page is opened, from the
// histories and backups the other tools already keep. Every Undo and Restore goes through the code that already owns it (the one Review changes
// confirmation, the Windows popup, LeftoverRemover.Restore, RegistryBackupService.Restore); nothing here changes Windows by itself.
// Cleaning History adds up what the clean logs (Logs\cleanup-*.jsonl) say was deleted: honest totals of logged sizes, nothing estimated.

// One thing Hush changed. Kind is one of ChangeKinds; Key is what the owning tool knows it by (a service name, task path, startup id, tweak id,
// backup folder or file). Action is the button's label ("" = nothing to press).
internal sealed record ChangeEntry(string Kind, string Key, string Title, string Detail, DateTime? When, string Action)
{
    public string Name => Title;
    public Geometry? Icon => UpdateIcons.Of(ChangeKinds.IconOf(Kind));
    public string Meta => (When is { } when ? ChangeKinds.WhenLabel(when) + " · " : "") + Detail;
    public bool HasAction => Action.Length > 0;
    public string ActionName => Action + " " + Title;
}

internal static class ChangeKinds
{
    // The tabs, in a fixed order: Windows settings first (most of what Hush changes), then backups of what tools removed.
    internal static readonly (string Key, string Title, string Icon)[] All =
    [
        ("Privacy", "Privacy", "Privacy"),
        ("Tweaks", "Tweaks", "Tweaks"),
        ("Services", "Services", "Services"),
        ("Tasks", "Tasks", "Tasks"),
        ("Startup", "Startup", "Startup"),
        ("Programs", "Removed", "Programs"),
        ("Registry", "Registry", "Registry"),
        ("Extensions", "Extensions", ProgramKinds.Browsers),
        ("Network", "Network", "Network"),
    ];

    internal static string IconOf(string kind) => All.FirstOrDefault(k => k.Key == kind).Icon ?? "Tweaks";
    internal static string TitleOf(string kind) => All.FirstOrDefault(k => k.Key == kind).Title ?? kind;

    internal static string WhenLabel(DateTime when) => when.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture);

    // The newest time each id appears in one of Hush's own change logs (services.jsonl, tasks.jsonl, startup-changes.jsonl, tweaks.jsonl). Only the last
    // 512 KB are read; a missing or damaged log simply gives no times. Times are local.
    internal static Dictionary<string, DateTime> LastLogged(string file, string idField)
    {
        var found = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(file)) return found;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 512 * 1024) stream.Seek(-512 * 1024, SeekOrigin.End);
            using var reader = new StreamReader(stream);
            if (stream.Position > 0) reader.ReadLine();   // a cut first line
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    if (!root.TryGetProperty(idField, out var id) || id.ValueKind != JsonValueKind.String) continue;
                    DateTime when;
                    if (root.TryGetProperty("utc", out var utc) && utc.TryGetDateTime(out when)) when = when.ToLocalTime();
                    else if (!(root.TryGetProperty("time", out var time) && time.TryGetDateTime(out when))) continue;
                    string key = id.GetString() ?? "";
                    if (!found.TryGetValue(key, out var seen) || when > seen) found[key] = when;
                }
                catch (JsonException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return found;
    }

    // A browser extension's backup folder is named "yyyyMMdd-HHmmss <browser>" (BrowserExtensionFinder.Remove).
    internal static IReadOnlyList<ChangeEntry> ExtensionBackups(string folder)
    {
        var list = new List<ChangeEntry>();
        try
        {
            if (!Directory.Exists(folder)) return list;
            foreach (string backup in Directory.EnumerateDirectories(folder))
            {
                string name = Path.GetFileName(backup);
                DateTime? when = name.Length > 15 && DateTime.TryParseExact(name[..15], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
                string browser = name.Length > 16 ? name[16..] : "Browser";
                string inside = Directory.EnumerateFileSystemEntries(backup).Select(Path.GetFileName).FirstOrDefault() ?? "";
                list.Add(new("Extensions", backup, inside.Length > 0 ? inside : "Extension", $"Removed from {browser}; a copy is kept", when, "Show copy"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return list;
    }
}

// One clean, as its log says: when it ran, what was deleted (files and logged size) and the size per kind of item.
internal sealed record CleanRun(DateTime When, long Bytes, int Files, IReadOnlyDictionary<string, long> ByCategory)
{
    public string Name => ChangeKinds.WhenLabel(When);
    public string SizeLabel => "About " + Sizes.Format(Bytes);
    public string Meta => $"{Files:N0} item{(Files == 1 ? "" : "s")} · " + string.Join(", ", ByCategory.OrderByDescending(p => p.Value).Take(3).Select(p => CleaningHistory.TitleOf(p.Key)))
        + (ByCategory.Count > 3 ? $" and {ByCategory.Count - 3} more" : "");
}

internal sealed record CategoryTotal(string Id, long Bytes, int Files, double Share)
{
    public string Name => CleaningHistory.TitleOf(Id);
    public string SizeLabel => Sizes.Format(Bytes);
    public System.Windows.GridLength ShareStar => new(Math.Max(Share, 0.001), System.Windows.GridUnitType.Star);
    public System.Windows.GridLength RestStar => new(Math.Max(1 - Share, 0.001), System.Windows.GridUnitType.Star);
}

internal sealed record CleaningHistoryResult(IReadOnlyList<CleanRun> Runs, long Bytes, int Files, IReadOnlyList<CategoryTotal> ByCategory, int OlderNotRead, bool Stopped)
{
    internal static readonly CleaningHistoryResult Empty = new([], 0, 0, [], 0, false);
}

internal static class CleaningHistory
{
    internal const string Other = "Other";
    internal const int MaxLogs = 120;
    internal static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(20);
    private static readonly HashSet<string> KnownCategories = ReviewCategory.Definitions.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);

    internal static string TitleOf(string id) => id == Other ? "Other" : ReviewCategory.Definitions.FirstOrDefault(d => d.Id == id)?.Title ?? Other;

    // Reads the newest clean logs (at most MaxLogs, at most TimeLimit), read-only. Only lines whose status is exactly "Deleted" count; their logged sizes are
    // added up. A line without a category (logs written before Phase 5 (3-4)) counts as Other. Stops between lines when the token is cancelled.
    internal static CleaningHistoryResult Read(string logsFolder, CancellationToken token, IProgress<int>? progress = null, int maxLogs = MaxLogs, TimeSpan? limit = null)
    {
        if (!Directory.Exists(logsFolder)) return CleaningHistoryResult.Empty;
        var files = Directory.EnumerateFiles(logsFolder, "cleanup-*.jsonl").OrderByDescending(Path.GetFileName, StringComparer.Ordinal).ToList();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var budget = limit ?? TimeLimit;
        var runs = new List<CleanRun>();
        bool stopped = false;
        int read = 0;
        foreach (string file in files.Take(maxLogs))
        {
            if (token.IsCancellationRequested || clock.Elapsed > budget) { stopped = true; break; }
            var run = ReadOne(file, token, clock, budget);
            read++;
            progress?.Report(read);
            if (run == null) { stopped = true; break; }
            if (run.Files > 0) runs.Add(run);
        }
        var byCategory = new Dictionary<string, (long Bytes, int Files)>();
        foreach (var run in runs)
            foreach (var (id, bytes) in run.ByCategory)
            {
                var sum = byCategory.GetValueOrDefault(id);
                byCategory[id] = (sum.Bytes + bytes, sum.Files);
            }
        long total = runs.Sum(run => run.Bytes);
        var totals = byCategory.Select(p => new CategoryTotal(p.Key, p.Value.Bytes, p.Value.Files, total > 0 ? (double)p.Value.Bytes / total : 0))
            .OrderByDescending(t => t.Bytes).ThenBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        return new(runs, total, runs.Sum(run => run.Files), totals, Math.Max(0, files.Count - read), stopped);
    }

    // null = stopped (cancelled or out of time) in the middle of this log.
    private static CleanRun? ReadOne(string file, CancellationToken token, System.Diagnostics.Stopwatch clock, TimeSpan budget)
    {
        string name = Path.GetFileNameWithoutExtension(file);   // cleanup-yyyyMMdd-HHmmss-<guid>
        DateTime when = name.Length >= 23 && DateTime.TryParseExact(name.Substring(8, 15), "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed : File.GetLastWriteTime(file);
        var byCategory = new Dictionary<string, long>();
        long bytes = 0;
        int count = 0, lines = 0;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            using var reader = new StreamReader(stream);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if ((++lines & 1023) == 0 && (token.IsCancellationRequested || clock.Elapsed > budget)) return null;
                // Lines are written by CleanupEngine.AuditLog in one fixed shape, and every string in them is JSON-escaped, so this exact text can only be the status.
                if (!line.Contains("\"status\":\"Deleted\"", StringComparison.Ordinal)) continue;
                long size = Number(line, "\"bytes\":");
                string category = Text(line, "\"category\":\"") ?? Other;
                if (!KnownCategories.Contains(category)) category = Other;
                count++;
                bytes += Math.Max(0, size);
                byCategory[category] = byCategory.GetValueOrDefault(category) + Math.Max(0, size);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return new(when, bytes, count, byCategory);
    }

    private static long Number(string line, string field)
    {
        int at = line.IndexOf(field, StringComparison.Ordinal);
        if (at < 0) return 0;
        int start = at + field.Length, end = start;
        while (end < line.Length && char.IsAsciiDigit(line[end])) end++;
        return long.TryParse(line.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out long value) ? value : 0;
    }

    private static string? Text(string line, string field)
    {
        int at = line.IndexOf(field, StringComparison.Ordinal);
        if (at < 0) return null;
        int start = at + field.Length, end = line.IndexOf('"', start);
        return end > start ? line[start..end] : null;
    }
}
