using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Hush;

// Owner, November 28, 2026 (picked from the comparison research): three cleanups that are not plain file deletion in a listed folder, so they are
// system tools (ISystemTools): old driver versions, browser database compaction and orphaned Windows Installer files. Each one is read-only when probed,
// finds its work again when it runs (nothing is acted on from a stale list), refuses anything it cannot prove, and writes one line per action to
// Logs\care-tools.jsonl. The pure decision logic is static and tested with fixtures; nothing real is removed by a test.

// ----- Old driver versions -----
// A driver package is "old" when the driver store holds a newer package with the same original INF name, provider and class, and no device uses it.
// Windows' own pnputil lists the store (XML, Windows 11 24H2 and later) and removes a package; it is never forced, so Windows refuses a package in use.
internal sealed record DriverPackage(string PublishedName, string OriginalName, string Provider, string ClassName, DateTime Date, Version Version, bool InUse);

internal static class DriverStoreCleanup
{
    internal static readonly string Store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "DriverStore", "FileRepository");
    internal static readonly string InfFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");

    internal static IReadOnlyList<DriverPackage> Parse(string xml)
    {
        var list = new List<DriverPackage>();
        try
        {
            foreach (var driver in XDocument.Parse(xml).Root?.Elements("Driver") ?? [])
            {
                string published = (string?)driver.Attribute("DriverName") ?? "";
                string[] version = ((string?)driver.Element("DriverVersion") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (!published.StartsWith("oem", StringComparison.OrdinalIgnoreCase) || !published.EndsWith(".inf", StringComparison.OrdinalIgnoreCase) || version.Length < 2
                    || !DateTime.TryParseExact(version[0], "MM/dd/yyyy", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date)
                    || !Version.TryParse(version[1], out var number)) continue;
                list.Add(new(published, (string?)driver.Element("OriginalName") ?? "", (string?)driver.Element("ProviderName") ?? "", (string?)driver.Element("ClassName") ?? "",
                    date, number, driver.Element("Devices")?.Elements("Device").Any() == true));
            }
        }
        catch (System.Xml.XmlException) { return []; }
        return list;
    }

    // Every package that has a newer sibling and no device; the newest of each family is never returned, whatever its state.
    internal static IReadOnlyList<DriverPackage> Old(IReadOnlyList<DriverPackage> packages) =>
        packages.Where(p => p.OriginalName.Length > 0)
            .GroupBy(p => (p.OriginalName.ToLowerInvariant(), p.Provider, p.ClassName))
            .Where(family => family.Count() > 1)
            .SelectMany(family => family.OrderByDescending(p => p.Date).ThenByDescending(p => p.Version).Skip(1).Where(p => !p.InUse))
            .ToList();

    // The store folder of a published package: the one "<original>_*" folder whose INF is byte-identical to Windows\INF\oemNN.inf.
    internal static string? FolderOf(DriverPackage package, string store, string infFolder)
    {
        try
        {
            string published = Path.Combine(infFolder, package.PublishedName);
            if (!File.Exists(published)) return null;
            byte[] want = SHA256.HashData(File.ReadAllBytes(published));
            foreach (var folder in Directory.EnumerateDirectories(store, package.OriginalName + "_*"))
            {
                string inf = Path.Combine(folder, package.OriginalName);
                if (File.Exists(inf) && SHA256.HashData(File.ReadAllBytes(inf)).AsSpan().SequenceEqual(want)) return folder;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    internal static IReadOnlyList<(DriverPackage Package, long Bytes)> Find(CancellationToken token)
    {
        var (exit, output) = CareTools.Run("pnputil.exe", "/enum-drivers /devices /format xml", token);
        if (exit != 0 || !output.TrimStart().StartsWith("<?xml", StringComparison.Ordinal)) return [];
        return Old(Parse(output)).Select(p => (p, CareTools.FolderSize(FolderOf(p, Store, InfFolder), token))).ToList();
    }

    internal static (int Removed, List<string> Refused) Remove(CancellationToken token)
    {
        int removed = 0; var refused = new List<string>();
        foreach (var (package, bytes) in Find(token))
        {
            token.ThrowIfCancellationRequested();
            var (exit, output) = CareTools.Run("pnputil.exe", $"/delete-driver {package.PublishedName}", token);   // never /force: Windows refuses a package in use
            bool ok = exit == 0;
            CareTools.Log("old-driver", new { package.PublishedName, package.OriginalName, package.Provider, version = package.Version.ToString(), bytes, ok });
            if (ok) removed++; else refused.Add($"{package.OriginalName} ({package.Provider}): {output.Trim().Split('\n').LastOrDefault()?.Trim()}");
        }
        return (removed, refused);
    }
}

// ----- Browser database compaction -----
// Browsers keep history, icons, form data and cookies in SQLite databases that grow and keep the space of what was deleted. The database rewrites itself
// (VACUUM) with Windows' own SQLite (winsqlite3.dll); no row is removed. Only while that browser is closed. The free space shown is the database's own count
// of unused pages (a lower bound: compaction often saves a little more).
internal static class BrowserCompaction
{
    private static readonly string[] ChromiumFiles = ["History", "Favicons", "Web Data", "Top Sites", "Shortcuts", "Network Action Predictor", Path.Combine("Network", "Cookies")];
    private static readonly string[] FirefoxFiles = ["places.sqlite", "favicons.sqlite", "cookies.sqlite", "formhistory.sqlite", "webappsstore.sqlite", "content-prefs.sqlite"];
    internal const long MinimumSaving = 1 << 20;   // a database with less than 1 MB to gain is left alone

    internal sealed record Database(string Browser, string Process, string Path, long Unused);

    // The SQLite header says how big a page is (offset 16) and how many pages are free (offset 36), both big-endian. Read-only, no SQLite needed.
    internal static long UnusedBytes(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[100];
            if (stream.Read(header) < 100 || !Encoding.ASCII.GetString(header[..15]).Equals("SQLite format 3", StringComparison.Ordinal)) return 0;
            int pageSize = (header[16] << 8) | header[17];
            if (pageSize == 1) pageSize = 65536;
            long free = ((long)header[36] << 24) | ((long)header[37] << 16) | ((long)header[38] << 8) | header[39];
            return pageSize is >= 512 and <= 65536 ? free * pageSize : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    internal static IReadOnlyList<Database> Find(string local, string roaming)
    {
        var found = new List<Database>();
        foreach (var (folder, browser, process) in new[] { (Path.Combine("Google", "Chrome", "User Data"), "Chrome", "chrome"), (Path.Combine("Microsoft", "Edge", "User Data"), "Edge", "msedge"),
                     (Path.Combine("BraveSoftware", "Brave-Browser", "User Data"), "Brave", "brave"), (Path.Combine("Vivaldi", "User Data"), "Vivaldi", "vivaldi") })
        {
            string userData = Path.Combine(local, folder);
            if (!Directory.Exists(userData)) continue;
            foreach (var profile in CareTools.Folders(userData).Where(p => Path.GetFileName(p) is "Default" || Path.GetFileName(p).StartsWith("Profile ", StringComparison.Ordinal)))
                foreach (var file in ChromiumFiles) Add(browser, process, Path.Combine(profile, file));
        }
        foreach (var profile in CareTools.Folders(Path.Combine(roaming, "Mozilla", "Firefox", "Profiles")))
            foreach (var file in FirefoxFiles) Add("Firefox", "firefox", Path.Combine(profile, file));
        return found;

        void Add(string browser, string process, string path)
        {
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
            long unused = UnusedBytes(path);
            if (unused >= MinimumSaving) found.Add(new(browser, process, path, unused));
        }
    }

    internal static bool Running(string process) { var all = Process.GetProcessesByName(process); foreach (var p in all) p.Dispose(); return all.Length > 0; }

    // Compacts every database that still has space to gain and whose browser is closed; returns what was gained and the browsers left alone.
    internal static (long Saved, int Compacted, List<string> Skipped) Compact(IReadOnlyList<Database> databases, Func<string, bool> running, CancellationToken token)
    {
        long saved = 0; int compacted = 0; var skipped = new List<string>();
        foreach (var group in databases.GroupBy(d => (d.Browser, d.Process)))
        {
            if (running(group.Key.Process)) { skipped.Add($"{group.Key.Browser} is open"); continue; }
            foreach (var database in group)
            {
                token.ThrowIfCancellationRequested();
                long before = new FileInfo(database.Path).Length;
                bool ok = Vacuum(database.Path);
                long after = File.Exists(database.Path) ? new FileInfo(database.Path).Length : before;
                CareTools.Log("browser-compact", new { database.Browser, file = Path.GetFileName(database.Path), before, after, ok });
                if (ok) { compacted++; saved += Math.Max(0, before - after); }
                else skipped.Add($"{database.Browser} {Path.GetFileName(database.Path)} could not be compacted");
            }
        }
        return (saved, compacted, skipped);
    }

    private static bool Vacuum(string path) => Execute(path, "VACUUM;");

    // One SQL statement on one database file with Windows' own SQLite (tests use it to build fixtures).
    // Every SQLite answer is checked: the statement counts as done only when the wait could be set, the statement ran and the file closed cleanly.
    internal static bool Execute(string path, string sql)
    {
        const int SqliteOk = 0;
        if (sqlite3_open16(path, out IntPtr db) != SqliteOk)
        {
            if (db != IntPtr.Zero) _ = sqlite3_close(db);   // the open already failed: closing only frees the handle SQLite still gave
            return false;
        }
        bool ok = false;
        try { ok = sqlite3_busy_timeout(db, 2000) == SqliteOk && sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == SqliteOk; }
        finally { if (sqlite3_close(db) != SqliteOk) ok = false; }
        return ok;
    }

    [DllImport("winsqlite3.dll", CharSet = CharSet.Unicode)] private static extern int sqlite3_open16(string filename, out IntPtr db);
    [DllImport("winsqlite3.dll")] private static extern int sqlite3_close(IntPtr db);
    [DllImport("winsqlite3.dll")] private static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport("winsqlite3.dll", CharSet = CharSet.Ansi, BestFitMapping = false)] private static extern int sqlite3_exec(IntPtr db, string sql, IntPtr callback, IntPtr arg, IntPtr errmsg);
}

// ----- Orphaned Windows Installer files -----
// Windows\Installer keeps a copy of every installed program's .msi and every patch's .msp so they can be repaired or removed. A copy whose program or patch
// is no longer installed is dead weight. Windows Installer itself names every copy still in use (MsiEnumProductsEx / MsiEnumPatchesEx, all users and
// contexts); a top-level .msi/.msp file it does not name is an orphan. If that list cannot be read completely, nothing is offered. Sub-folders
// (including $PatchCache$) are never touched. Owner, November 28, 2026: this one checked case lifts the "never touch Installer" rule.
internal static class InstallerOrphans
{
    internal static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer");

    // The orphans among the folder's top-level files, given the set Windows Installer still uses (null = could not be read: offer nothing).
    internal static IReadOnlyList<(string Path, long Bytes)> Orphans(string folder, IReadOnlySet<string>? used)
    {
        if (used == null || used.Count == 0 || !Directory.Exists(folder)) return [];
        var list = new List<(string, long)>();
        try
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                string ext = file.Extension.ToLowerInvariant();
                if (ext is not (".msi" or ".msp")) continue;
                if (!used.Contains(Path.GetFullPath(file.FullName).ToLowerInvariant())) list.Add((file.FullName, file.Length));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        return list;
    }

    // Every LocalPackage Windows Installer knows, lower-case full paths; null when any enumeration failed (then nothing may be called an orphan).
    internal static IReadOnlySet<string>? UsedPackages()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const int AllContexts = 7;   // user-managed, user-unmanaged, machine
        var product = new StringBuilder(39); var sid = new StringBuilder(256);
        for (uint i = 0; ; i++)
        {
            product.Clear(); product.Capacity = 39; int sidLength = sid.Capacity; sid.Clear();
            int r = MsiEnumProductsEx(null, "s-1-1-0", AllContexts, i, product, out int context, sid, ref sidLength);
            if (r == 259) break;            // no more items
            if (r != 0) return null;
            if (!ProductInfo(product.ToString(), sidLength > 0 ? sid.ToString() : null, context, "LocalPackage", out string? local)) return null;
            if (!string.IsNullOrEmpty(local)) used.Add(Path.GetFullPath(local).ToLowerInvariant());
        }
        var patch = new StringBuilder(39); var target = new StringBuilder(39);
        for (uint i = 0; ; i++)
        {
            patch.Clear(); patch.Capacity = 39; target.Clear(); target.Capacity = 39; int sidLength = sid.Capacity; sid.Clear();
            int r = MsiEnumPatchesEx(null, "s-1-1-0", AllContexts, 15, i, patch, target, out int context, sid, ref sidLength);
            if (r == 259) break;
            if (r != 0) return null;
            if (!PatchInfo(patch.ToString(), target.ToString(), sidLength > 0 ? sid.ToString() : null, context, "LocalPackage", out string? local)) return null;
            if (!string.IsNullOrEmpty(local)) used.Add(Path.GetFullPath(local).ToLowerInvariant());
        }
        return used;
    }

    // True with the value (null when the product simply has no cached copy, error 1608 "unknown property"); false when Windows Installer did not answer,
    // which makes the whole list unreadable.
    private static bool ProductInfo(string code, string? sid, int context, string property, out string? value)
    {
        value = null; int size = 0;
        int r = MsiGetProductInfoEx(code, sid, context, property, null, ref size);
        if (r == 1608) return true;
        if (r is not (0 or 234)) return false;
        var buffer = new StringBuilder(++size);
        if (MsiGetProductInfoEx(code, sid, context, property, buffer, ref size) != 0) return false;
        value = buffer.ToString(); return true;
    }

    private static bool PatchInfo(string patch, string product, string? sid, int context, string property, out string? value)
    {
        value = null; int size = 0;
        int r = MsiGetPatchInfoEx(patch, product, sid, context, property, null, ref size);
        if (r == 1608) return true;
        if (r is not (0 or 234)) return false;
        var buffer = new StringBuilder(++size);
        if (MsiGetPatchInfoEx(patch, product, sid, context, property, buffer, ref size) != 0) return false;
        value = buffer.ToString(); return true;
    }

    internal static (int Removed, long Bytes, List<string> Problems) Remove(CancellationToken token)
    {
        int removed = 0; long bytes = 0; var problems = new List<string>();
        foreach (var (path, size) in Orphans(Folder, UsedPackages()))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
                removed++; bytes += size;
                CareTools.Log("installer-orphan", new { file = Path.GetFileName(path), bytes = size, ok = true });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{Path.GetFileName(path)}: {ex.Message}");
                CareTools.Log("installer-orphan", new { file = Path.GetFileName(path), bytes = size, ok = false });
            }
        }
        return (removed, bytes, problems);
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiEnumProductsEx(string? productCode, string userSid, int context, uint index, StringBuilder installedProductCode, out int installedContext, StringBuilder sid, ref int sidLength);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiEnumPatchesEx(string? productCode, string userSid, int context, int filter, uint index, StringBuilder patchCode, StringBuilder targetProductCode, out int targetContext, StringBuilder sid, ref int sidLength);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiGetProductInfoEx(string productCode, string? userSid, int context, string property, StringBuilder? value, ref int valueLength);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiGetPatchInfoEx(string patchCode, string productCode, string? userSid, int context, string property, StringBuilder? value, ref int valueLength);
}

// Shared helpers for the tools above.
internal static class CareTools
{
    internal static string? LogDirectory;   // tests point this at a throw-away folder

    internal static (int Exit, string Output) Run(string exe, string arguments, CancellationToken token)
    {
        try
        {
            var result = ToolRunner.Run(new ToolStart { File = WindowsTool.In(exe), CommandLine = arguments, Limit = TimeSpan.FromMinutes(2), OutputEncoding = Encoding.UTF8 }, token);
            return (result.Exited ? result.ExitCode : -1, result.Output);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return (-1, ""); }
    }

    internal static long FolderSize(string? folder, CancellationToken token)
    {
        if (folder == null || !Directory.Exists(folder)) return 0;
        long total = 0;
        try
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                if (token.IsCancellationRequested) break;
                total += file.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return total;
    }

    internal static IEnumerable<string> Folders(string parent)
    {
        try { return Directory.Exists(parent) ? Directory.EnumerateDirectories(parent).ToList() : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    internal static void Log(string action, object detail)
    {
        try
        {
            string directory = LogDirectory ?? Path.Combine(CleanupEngine.DataDirectory, "Logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "care-tools.jsonl"),
                System.Text.Json.JsonSerializer.Serialize(new { utc = DateTime.UtcNow, action, detail }) + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
