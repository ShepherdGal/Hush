using System.IO;

namespace Hush;

// Phase 5 (owner, December 5, 2026: "recommended features"): the person's own cleaning rules, kept in the Preferences file and set in Settings > Cleaning rules
// (Expert mode). The keep-list ("Never clean these": files, folders and whole categories) is skipped by every scan and clean, Quick Boost and Automatic clean
// included. Their own folders ("Also clean these folders": a file pattern and a minimum age) become Review (opt-in) targets in the "Your Own Folders" category,
// and only when they pass the same root guard as Hush's own locations plus a few more refusals (Windows, Program Files, Hush's own data, links, network paths).

// One folder of the person's own, as stored in settings.json.
public sealed class OwnFolder
{
    public string Path { get; set; } = "";
    // Simple wildcards separated by ';' ("*" = every file).
    public string Pattern { get; set; } = "*";
    // Only files older than this many days (both written and created) are found; 0 = any age.
    public int Days { get; set; } = 30;
}

// The keep-list as the engine reads it: an immutable snapshot (the window replaces it whenever the person changes the list), so the scan's workers never
// see it change halfway. Paths are compared in their full, long form, without case.
internal sealed class KeepList
{
    internal static readonly KeepList Empty = new([], [], []);
    private readonly string[] folders;
    private readonly HashSet<string> files;
    private readonly HashSet<string> categories;

    internal KeepList(IEnumerable<string> keptFiles, IEnumerable<string> keptFolders, IEnumerable<string> keptCategories)
    {
        files = new(keptFiles.Select(Full).OfType<string>(), StringComparer.OrdinalIgnoreCase);
        folders = keptFolders.Select(Full).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        categories = new(keptCategories.Where(id => !string.IsNullOrWhiteSpace(id)), StringComparer.Ordinal);
    }

    internal bool IsEmpty => files.Count == 0 && folders.Length == 0 && categories.Count == 0;

    // The full, long form of a path without a trailing separator; null for anything that is not a full local path.
    internal static string? Full(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path)) return null;
            return System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(CleanupEngine.LongPath(path)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    internal bool KeepsCategory(string id) => categories.Contains(id);

    // True when the path is a kept file, a kept folder or anything inside a kept folder.
    internal bool Covers(string path)
    {
        if (files.Count == 0 && folders.Length == 0) return false;
        string? full = Full(path);
        if (full == null) return false;
        if (files.Contains(full)) return true;
        foreach (string folder in folders)
            if (full.Equals(folder, StringComparison.OrdinalIgnoreCase) || full.StartsWith(folder + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // A whole location is left out when its category is kept or its root is (inside) a kept folder.
    internal bool KeepsTarget(CleanupTarget target) =>
        KeepsCategory(ReviewCategory.CategoryFor(target.Kind, target.Group, target.Category)) || Covers(target.Root);

    // A found item is left out when its category is kept or its path is covered (registry and other non-file items have no full path, so only the category counts).
    internal bool Skips(CleanupItem item) => KeepsCategory(ReviewCategory.CategoryFor(item)) || Covers(item.Path);

    // The kept folders and files inside one location (null when there are none), so the scan of a location without any pays nothing per file.
    internal (HashSet<string>? Folders, HashSet<string>? Files) Under(string root)
    {
        string? full = Full(root);
        if (full == null) return (null, null);
        string prefix = full + System.IO.Path.DirectorySeparatorChar;
        var inFolders = folders.Where(folder => folder.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var inFiles = files.Where(file => file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (inFolders.Count > 0 ? inFolders : null, inFiles.Count > 0 ? inFiles : null);
    }
}

// The person's own folders as cleanup targets: checked, then built in one place.
internal static class OwnFolders
{
    internal const string CategoryId = "OwnFolders";
    internal static readonly int[] DayChoices = [0, 7, 30, 90];
    private static readonly char[] notInPattern = ['\\', '/', ':', '"', '<', '>', '|'];

    // Checks a folder before it is added and again before every scan and clean. reason is one plain sentence for the person.
    internal static bool Check(OwnFolder folder, CleanupEngine.RootRules rules, out string reason)
    {
        reason = "";
        string path = folder.Path?.Trim() ?? "";
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) { reason = "Hush cleans only folders on this PC's own drives, not network places."; return false; }
        string? full = KeepList.Full(path);
        if (full == null) { reason = "This is not a full folder path."; return false; }
        if (!PatternIsValid(folder.Pattern)) { reason = "The file pattern can only hold names with * or ?, separated by ;"; return false; }
        if (folder.Days is < 0 or > 3650) { reason = "The age must be between 0 and 3650 days."; return false; }
        if (full.Split(System.IO.Path.DirectorySeparatorChar).Skip(1).Any(part => part.StartsWith('$') || part.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)))
        { reason = "This folder belongs to Windows itself."; return false; }
        if (!CleanupEngine.IsAcceptableRoot(Target(folder, full), rules, out string why))
        {
            reason = why switch
            {
                "is a drive root" => "Hush never cleans a whole drive.",
                "is or lies inside a personal folder" => "This is one of your personal folders, or inside one, so Hush never cleans it.",
                "contains a personal folder" => "This folder holds one of your personal folders, so Hush never cleans it.",
                "is or contains a protected system or profile folder" => "This folder is or holds a Windows, program or profile folder, so Hush never cleans it.",
                _ => "Hush can't use this folder."
            };
            return false;
        }
        foreach (string sealedFolder in rules.Sealed ?? [])
        {
            string? closed = KeepList.Full(sealedFolder);
            if (closed != null && (full.Equals(closed, StringComparison.OrdinalIgnoreCase) || full.StartsWith(closed + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            { reason = "This folder is inside Windows, Program Files or Hush's own data, so Hush never cleans it."; return false; }
        }
        if (!Directory.Exists(full)) { reason = "This folder doesn't exist."; return false; }
        if (!CleanupEngine.SafePath(full, full)) { reason = "This folder is a link to another place, so Hush never cleans it."; return false; }
        return true;
    }

    internal static bool PatternIsValid(string? pattern) =>
        !string.IsNullOrWhiteSpace(pattern) && pattern.Length <= 200
        && pattern.Split(';', StringSplitOptions.TrimEntries).All(part => part.Length > 0 && part.IndexOfAny(notInPattern) < 0);

    // Review (opt-in) files of the person's own folder. Kind Junk: never a Temp or Cache location, so a clean never removes its emptied folders.
    private static CleanupTarget Target(OwnFolder folder, string full) =>
        new(full, System.IO.Path.GetFileName(full) is { Length: > 0 } name ? name : full, CleanupKind.Junk, TimeSpan.FromDays(Math.Max(0, folder.Days)),
            string.Join(';', (folder.Pattern ?? "*").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)), Category: CategoryId);

    // Every folder that passes the check, as a target; the rest are told to `rejected` (the scan notes them in its issues log).
    internal static List<CleanupTarget> Targets(IReadOnlyList<OwnFolder> folders, CleanupEngine.RootRules rules, Action<string>? rejected = null)
    {
        var list = new List<CleanupTarget>();
        foreach (var folder in folders)
        {
            if (!Check(folder, rules, out string reason)) { rejected?.Invoke($"Left out one of your own folders ({folder.Path}): {reason}"); continue; }
            var target = Target(folder, KeepList.Full(folder.Path)!);
            if (list.Any(other => other.Root.Equals(target.Root, StringComparison.OrdinalIgnoreCase))) continue;
            list.Add(target);
        }
        return list;
    }

    internal static string AgeLabel(int days) => days <= 0 ? "any age" : days == 1 ? "older than 1 day" : $"older than {days} days";
}
