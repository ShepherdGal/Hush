using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Hush;

// Phase 4C (owner, December 5, 2026): what programs removed OUTSIDE Hush left behind. The uninstall popup's LeftoverFinder starts from a program that is
// still in Windows' list; a program removed by its own uninstaller is no longer there, so nothing looked. The hunt starts from the disk and the registry
// instead: every first-level folder in the usual program places and every first-level key under Software is compared with everything installed or alive
// (installed programs, Store apps, services and drivers, scheduled tasks, start-up entries, running programs, existing shortcuts, PATH, App Paths).
// Owner's picks: only what NOTHING matches and nothing changed for 30 days is offered; a match of any kind hides it (never shown as a weak match).
// Groups (Phase 4B rule, written per row): Safe to remove = empty, or only caches and logs; Check first = holds anything else (settings, presets, licences),
// and anything in a shared Common Files folder; Leave alone = security software, or the same publisher still has a program installed.
// Nothing is ticked for the person; removal goes through LeftoverRemover (backup first, re-check, Restore, Logs\uninstall.jsonl).
internal enum HuntGroup { Safe, First, Leave }

internal sealed record HuntFinding(Leftover Item, string Program, HuntGroup Group, string Inside, DateTime? Changed);

// Everything that is installed or alive on this PC, as flat names (letters and digits only, lower case) and full paths.
internal sealed class HuntWorld
{
    private readonly List<string> names, publishers, paths;

    internal HuntWorld(IEnumerable<string?> names, IEnumerable<string?> publishers, IEnumerable<string?> paths)
    {
        this.names = Distinct(names.Select(LeftoverHunt.Flat));
        this.publishers = Distinct(publishers.Select(LeftoverHunt.Flat));
        this.paths = paths.OfType<string>().Where(path => path.Length > 3 && Path.IsPathFullyQualified(path)).Select(LeftoverPlaces.Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> Distinct(IEnumerable<string> flat) => flat.Where(name => name.Length >= 3).Distinct(StringComparer.Ordinal).ToList();

    internal int NameCount => names.Count;

    // A name matches when it equals an alive name or one holds the other (the shorter at least four letters). Generous on purpose: a wrong match only
    // hides a leftover, a missed match would offer something alive.
    internal bool NameMatches(string candidate) => Matches(LeftoverHunt.Flat(candidate), names);
    internal bool PublisherMatches(string candidate) => Matches(LeftoverHunt.Flat(candidate), publishers);

    private static bool Matches(string flat, List<string> list)
    {
        if (flat.Length < 3) return true;   // too short to tell: treated as alive
        foreach (string alive in list)
        {
            if (alive.Equals(flat, StringComparison.Ordinal)) return true;
            if (flat.Length >= 4 && alive.Contains(flat, StringComparison.Ordinal)) return true;
            if (alive.Length >= 4 && flat.Contains(alive, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    // True when something alive lives in this folder (or is the folder).
    internal bool LivesIn(string folder)
    {
        string full = LeftoverPlaces.Normalize(folder);
        return paths.Any(path => path.Equals(full, StringComparison.OrdinalIgnoreCase) || LeftoverPlaces.IsInside(path, full));
    }

    // The real PC, read-only. Each source is guarded: one that cannot be read adds nothing (and so can only hide leftovers, never add one).
    internal static HuntWorld Read(IReadOnlyList<InstalledProgram> programs, Func<IReadOnlyList<StoreApp>> store, Func<IReadOnlyList<ServiceInfo>> services,
        IReadOnlyList<TaskInfo> tasks, LeftoverPlaces places, CancellationToken token)
    {
        var names = new List<string?>(); var publishers = new List<string?>(); var paths = new List<string?>();
        foreach (var program in programs)
        {
            names.AddRange(LeftoverFinder.Names(program)); publishers.Add(LeftoverFinder.CleanPublisher(program.Publisher));
            paths.Add(program.InstallLocation); paths.Add(ExeOf(program.UninstallCommand)); paths.Add(ExeOf(program.DisplayIcon?.Split(',')[0]));
        }
        Guard(() => { foreach (var app in store()) { names.Add(app.Name); names.Add(app.FullName.Split('_')[0]); publishers.Add(app.Publisher); paths.Add(app.InstallPath); } });
        token.ThrowIfCancellationRequested();
        Guard(() => { foreach (var service in services()) { names.Add(service.Name); names.Add(service.Display); paths.Add(ExeOf(service.ImagePath)); } });
        foreach (var task in tasks)
        {
            names.Add(task.Path[(task.Path.LastIndexOf('\\') + 1)..]);
            if (ExeOf(task.Command) is { } exe && File.Exists(exe)) paths.Add(exe);
        }
        token.ThrowIfCancellationRequested();
        Guard(() =>
        {
            foreach (var process in Process.GetProcesses())
                using (process) { if (WindowsProcessManager.PathOf(process.Id) is { } path) paths.Add(path); }
        });
        // Start menu, desktop and start-up shortcuts that still work, PATH, App Paths and Run entries: each points at something in use.
        int links = 0;
        foreach (string root in places.ShortcutFolders.Where(Directory.Exists))
            foreach (string link in Files(root, "*.lnk", 3))
            {
                if (++links > 3000 || token.IsCancellationRequested) break;
                if (ShortcutTarget.Read(link) is { } target && File.Exists(target)) paths.Add(target);
            }
        foreach (var scope in new[] { EnvironmentVariableTarget.Machine, EnvironmentVariableTarget.User })
            Guard(() =>
            {
                foreach (string entry in (Environment.GetEnvironmentVariable("PATH", scope) ?? "").Split(';'))
                {
                    string folder = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
                    paths.Add(folder);
                    // A tool installed without a Windows entry is often only on PATH: its folder names count as alive names (e.g. ...\.tool\bin -> "tool").
                    foreach (string part in folder.Split('\\', StringSplitOptions.RemoveEmptyEntries).Skip(1)) names.Add(part.TrimStart('.'));
                }
            });
        foreach (string appPaths in new[] { @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths", @"HKCU\Software\Microsoft\Windows\CurrentVersion\App Paths", @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths" })
            Guard(() =>
            {
                using var key = RegistryPaths.Open(appPaths);
                if (key == null) return;
                foreach (string name in key.GetSubKeyNames()) { using var sub = key.OpenSubKey(name); paths.Add(ExeOf(sub?.GetValue("") as string)); names.Add(Path.GetFileNameWithoutExtension(name)); }
            });
        foreach (string run in places.RunKeys)
            Guard(() =>
            {
                using var key = RegistryPaths.Open(run);
                if (key == null) return;
                foreach (string value in key.GetValueNames()) if (ExeOf(key.GetValue(value) as string) is { } exe && File.Exists(exe)) { paths.Add(exe); names.Add(value); }
            });
        return new HuntWorld(names, publishers, paths);
    }

    private static void Guard(Action read)
    {
        try { read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException or COMException or System.ComponentModel.Win32Exception or ArgumentException) { }
    }

    // The program file a command starts ("C:\a b\x.exe" -args, or C:\x.exe -args), environment variables expanded; null when there is none.
    internal static string? ExeOf(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        string text = Environment.ExpandEnvironmentVariables(command.Trim());
        if (text.StartsWith(@"\??\", StringComparison.Ordinal)) text = text[4..];
        string exe;
        if (text.StartsWith('"')) { int end = text.IndexOf('"', 1); exe = end > 1 ? text[1..end] : text.Trim('"'); }
        else
        {
            int dot = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            exe = dot > 0 ? text[..(dot + 4)] : text.Split(' ')[0];
        }
        try { return Path.IsPathFullyQualified(exe) ? Path.GetFullPath(exe) : null; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    internal static IEnumerable<string> Files(string root, string pattern, int depth)
    {
        try { return new DirectoryInfo(root).EnumerateFiles(pattern, new EnumerationOptions { RecurseSubdirectories = depth > 0, MaxRecursionDepth = depth, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).Select(file => file.FullName).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }
}

internal sealed class LeftoverHunt(LeftoverPlaces places, HuntWorld world, IReadOnlyList<TaskInfo> tasks, DateTime nowUtc)
{
    internal static readonly TimeSpan QuietFor = TimeSpan.FromDays(30);
    private const int MaxFilesPerFolder = 20000, MaxKeysPerKey = 2000;

    // Folder and key names that belong to Windows or are shared by many programs: never a leftover, at any time.
    private static readonly HashSet<string> NeverNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Windows", "Hush", "Hush.TestFixtures", "Classes", "Policies", "Clients", "RegisteredApplications", "WOW6432Node", "ODBC", "AppDataLow", "OEM", "Partner",
        "Setup", "System", "DefaultUserEnvironment", "Description", "Packages", "Programs", "Temp", "Tmp", "Comms", "ConnectedDevicesPlatform", "D3DSCache", "CrashDumps",
        "CrashReports", "Crash Reports", "PeerDistRepub", "Publishers", "VirtualStore", "IsolatedStorage", "Package Cache", "Downloaded Installations", "SquirrelTemp",
        "History", "Application Data", "assembly", "Desktop", "Documents", "Start Menu", "Templates", "USOShared", "USOPrivate", "ssh", "SoftwareDistribution",
        "Microsoft Help", "Microsoft Shared", "microsoft shared", "Windows NT", "Windows Defender", "Windows Mail", "Windows Media Player", "Windows Photo Viewer",
        "Windows Portable Devices", "Windows Security", "Windows Sidebar", "WindowsApps", "WindowsPowerShell", "ModifiableWindowsApps", "Internet Explorer", "Uninstall Information",
        "Common Files", "Reference Assemblies", "MSBuild", "dotnet", "Installer", "Accessibility", "Administrative Tools", "Startup", "Maintenance", "System Tools",
        "Accessories", "Games", "Audio", "Services", "SpeechEngines", "Designer", "Shared", "Fonts", "regid.1991-06.com.microsoft",
        "Device Stage", "DeviceSync", "Speech", "Speech_OneCore", "Sync", "Logs", "Log", "Cache", "Caches", "Plugins", "Plug-ins", "Drivers",
        "SystemFileAssociations", "Identities", "ToastNotificationManagerCompat", "Users", "bin", "cmd", "tools", "scripts", "Program Files", "Program Files (x86)", "AppData", "Local", "Roaming",
    };
    private static readonly string[] SecurityWords = ["antivirus", "anti-virus", "defender", "firewall", "security", "malware", "endpoint"];
    private static readonly HashSet<string> CacheFolders = new(StringComparer.OrdinalIgnoreCase)
        { "cache", "caches", "logs", "log", "temp", "tmp", "crashdumps", "crashpad", "crash reports", "crashreports", "reports", "dumps", "gpucache", "code cache", "shadercache", "dawncache", "blob_storage" };
    private static readonly HashSet<string> CacheExtensions = new(StringComparer.OrdinalIgnoreCase) { ".log", ".tmp", ".temp", ".etl", ".dmp", ".mdmp", ".old" };
    private static readonly Regex Noise = new(@"\(.*?\)|\b(x64|x86|64-bit|32-bit|amd64|win64|win32|version|v?\d+(\.\d+)+)\b", RegexOptions.IgnoreCase);
    private static readonly Regex CompanyTail = new(@"[,.]?\s*\b(inc|ltd|llc|limited|corp|corporation|gmbh|co|s\.?a|b\.?v|ag|pty|plc|software|technologies|labs)\b\.?$", RegexOptions.IgnoreCase);

    // letters and digits only, lower case, without version, bitness or a company ending: "Tonewave Studio 2 (x64)" -> "tonewavestudio2".
    internal static string Flat(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        string clean = Noise.Replace(name, " ");
        for (int i = 0; i < 2; i++) clean = CompanyTail.Replace(clean.Trim(), "");
        return new string(clean.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }

    // The general hunt: everything left behind, by the owner's rule (no match, untouched for 30 days).
    internal List<HuntFinding> Find(CancellationToken token, IProgress<int>? progress = null)
    {
        var found = new List<HuntFinding>();
        foreach (string root in places.Folders.Where(Directory.Exists))
            foreach (string folder in Directories(root))
            {
                token.ThrowIfCancellationRequested();
                if (Folder(folder, search: false, startMenu: false) is { } finding) found.Add(finding);
            }
        foreach (string root in StartMenus())
            foreach (string folder in Directories(root))
            {
                token.ThrowIfCancellationRequested();
                if (Folder(folder, search: false, startMenu: true) is { } finding) found.Add(finding);
            }
        progress?.Report(2);
        foreach (string software in places.RegistrySoftware)
            foreach (string name in KeyNames(software))
            {
                token.ThrowIfCancellationRequested();
                if (Key(software + "\\" + name, name, search: false) is { } finding) found.Add(finding);
            }
        progress?.Report(3);
        foreach (var task in tasks)
            if (TaskFinding(task, search: false) is { } finding) found.Add(finding);
        return Grouped(found);
    }

    // Search by name (owner's pick: inside Tools > Programs): every folder, key, shortcut, start-up entry and task whose name holds the text. Something alive
    // is shown as Leave alone; something changed in the last 30 days is Check first.
    internal List<HuntFinding> Search(string text, CancellationToken token, IProgress<int>? progress = null)
    {
        string wanted = Flat(text);
        if (wanted.Length < 3) return [];
        bool Hit(string name) => Flat(name).Contains(wanted, StringComparison.Ordinal);
        var found = new List<HuntFinding>();
        foreach (string root in places.Folders.Where(Directory.Exists))
            foreach (string folder in Directories(root))
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(folder);
                if (Hit(name)) { if (Folder(folder, search: true, startMenu: false) is { } finding) found.Add(finding); continue; }
                if (NeverNames.Contains(name)) continue;
                foreach (string inner in Directories(folder).Where(inner => Hit(Path.GetFileName(inner))))
                    if (Folder(inner, search: true, startMenu: false) is { } finding) found.Add(finding);
            }
        foreach (string root in StartMenus())
        {
            foreach (string folder in Directories(root).Where(folder => Hit(Path.GetFileName(folder))))
                if (Folder(folder, search: true, startMenu: true) is { } finding) found.Add(finding);
        }
        foreach (string root in places.ShortcutFolders.Where(Directory.Exists))
            foreach (string link in HuntWorld.Files(root, "*.lnk", 1).Where(link => Hit(Path.GetFileNameWithoutExtension(link))))
            {
                if (found.Any(finding => LeftoverPlaces.IsInside(link, finding.Item.Path))) continue;
                string? target = ShortcutTarget.Read(link);
                bool works = target != null && File.Exists(target);
                found.Add(new(new(LeftoverKind.File, link, SafeLength(link), !works, works ? "Its program is still here" : "A shortcut to a file that is gone"),
                    Path.GetFileNameWithoutExtension(link), works ? HuntGroup.Leave : HuntGroup.Safe, works ? "A working shortcut" : "Points to a file that is gone", null));
            }
        progress?.Report(2);
        foreach (string software in places.RegistrySoftware)
            foreach (string name in KeyNames(software))
            {
                token.ThrowIfCancellationRequested();
                if (Hit(name)) { if (Key(software + "\\" + name, name, search: true) is { } finding) found.Add(finding); continue; }
                if (NeverNames.Contains(name) || IsNeverKey(name)) continue;
                foreach (string inner in KeyNames(software + "\\" + name).Where(Hit))
                    if (Key(software + "\\" + name + "\\" + inner, inner, search: true) is { } finding) found.Add(finding);
            }
        progress?.Report(3);
        foreach (string run in places.RunKeys)
        {
            using var key = RegistryPaths.Open(run);
            if (key == null) continue;
            foreach (string value in key.GetValueNames())
            {
                string command = key.GetValue(value) as string ?? "";
                if (!Hit(value) && !Hit(command)) continue;
                bool works = HuntWorld.ExeOf(command) is { } exe && File.Exists(exe);
                found.Add(new(new(LeftoverKind.RunValue, run + "|" + value, 0, !works, works ? "Its program is still here" : "Starts with Windows, but its program is gone"),
                    value, works ? HuntGroup.Leave : HuntGroup.Safe, works ? "Starts a program that is still here" : "Starts a file that is gone", null));
            }
        }
        foreach (var task in tasks.Where(task => Hit(task.Path)))
            if (TaskFinding(task, search: true) is { } finding) found.Add(finding);
        return Grouped(found);
    }

    private IEnumerable<string> StartMenus()
    {
        string[] desktops = [Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)];
        // A desktop holds the person's own things: its folders are never looked at, only its shortcuts (by name, in the search).
        return places.ShortcutFolders.Where(root => Directory.Exists(root) && !desktops.Any(desktop => desktop.Length > 0 && LeftoverPlaces.Normalize(desktop).Equals(LeftoverPlaces.Normalize(root), StringComparison.OrdinalIgnoreCase)));
    }

    private HuntFinding? Folder(string folder, bool search, bool startMenu)
    {
        string name = Path.GetFileName(folder);
        if (!search && Skip(name)) return null;
        if (!FolderAllowed(folder)) return null;
        bool security = IsSecurity(name);
        bool alive = Skip(name) || world.LivesIn(folder) || world.NameMatches(name) || HoldsAlive(folder);
        if (alive && !search) return null;
        var look = Look(folder, startMenu);
        if (startMenu && look.WorkingShortcut && !search) return null;
        string? leave = alive || (startMenu && look.WorkingShortcut) ? "Belongs to something still installed, running or starting"
            : security ? "Security software: Hush leaves it alone"
            : world.PublisherMatches(name) ? "The same publisher still has a program installed" : null;
        bool recent = nowUtc - look.Changed < QuietFor;
        if (leave == null && recent && !search) return null;
        bool shared = places.Folders.Any(root => Path.GetFileName(LeftoverPlaces.Normalize(root)).Equals("Common Files", StringComparison.OrdinalIgnoreCase) && LeftoverPlaces.IsInside(folder, root));
        HuntGroup group; string why;
        if (leave != null) { group = HuntGroup.Leave; why = leave; }
        else if (recent) { group = HuntGroup.First; why = "Changed in the last 30 days"; }
        else if (shared && look.Files > 0) { group = HuntGroup.First; why = "In a shared folder: another program may still use it"; }
        else if (look.Files == 0) { group = HuntGroup.Safe; why = "Empty, and nothing installed, running or starting matches it"; }
        else if (look.DisposableOnly) { group = HuntGroup.Safe; why = "Only caches and logs, and nothing installed, running or starting matches it"; }
        else if (startMenu && look.BrokenShortcutsOnly) { group = HuntGroup.Safe; why = "Only shortcuts to files that are gone"; }
        else { group = HuntGroup.First; why = "Holds files you may want: settings, presets or licences"; }
        string inside = look.Files == 0 ? "Empty" : look.Many ? $"More than {MaxFilesPerFolder:N0} files" : look.DisposableOnly ? $"Only cache and log files ({look.Files:N0})"
            : startMenu && look.BrokenShortcutsOnly ? $"{look.Files:N0} shortcut{(look.Files == 1 ? "" : "s")} to files that are gone" : $"{look.Files:N0} file{(look.Files == 1 ? "" : "s")}";
        return new(new(LeftoverKind.Folder, folder, look.Bytes, group == HuntGroup.Safe, why), DisplayName(name), group, inside, look.Changed);
    }

    private HuntFinding? Key(string path, string name, bool search)
    {
        if (!search && (Skip(name) || IsNeverKey(name))) return null;
        if (path.Count(c => c == '\\') < 2) return null;
        bool alive = Skip(name) || IsNeverKey(name) || world.NameMatches(name);
        if (alive && !search) return null;
        var (values, changed, many, pointsToExisting) = LookKey(path);
        if (pointsToExisting && !search) return null;   // it names a file or folder that is still here: something uses it
        alive |= pointsToExisting;
        string? leave = alive ? "Belongs to something still installed, running or starting"
            : IsSecurity(name) ? "Security software: Hush leaves it alone"
            : world.PublisherMatches(name) ? "The same publisher still has a program installed" : null;
        bool recent = changed is { } when && nowUtc - when < QuietFor;
        if (leave == null && recent && !search) return null;
        HuntGroup group = leave != null ? HuntGroup.Leave : recent || values > 0 ? HuntGroup.First : HuntGroup.Safe;
        string why = leave ?? (recent ? "Changed in the last 30 days" : values > 0 ? "Holds settings of a program that is gone" : "Empty, and nothing installed, running or starting matches it");
        string inside = values == 0 ? "Empty" : many ? $"More than {values:N0} settings" : $"{values:N0} setting{(values == 1 ? "" : "s")}";
        return new(new(LeftoverKind.RegistryKey, path, 0, group == HuntGroup.Safe, why), DisplayName(name), group, inside, changed);
    }

    // A scheduled task outside Windows' own folder whose program file is certainly gone.
    private HuntFinding? TaskFinding(TaskInfo task, bool search)
    {
        if (task.Path.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase) || task.Path.StartsWith(@"\Hush", StringComparison.OrdinalIgnoreCase)) return null;
        string name = task.Path[(task.Path.LastIndexOf('\\') + 1)..];
        if (IsSecurity(task.Path)) return search ? new(new(LeftoverKind.Task, task.Path, 0, false, "Security software: Hush leaves it alone"), DisplayName(name), HuntGroup.Leave, "A scheduled task", null) : null;
        string? exe = HuntWorld.ExeOf(task.Command);
        bool gone = exe != null && CertainlyMissing(exe);
        if (!gone) return search ? new(new(LeftoverKind.Task, task.Path, 0, false, "Its program is still here"), DisplayName(name), HuntGroup.Leave, "A scheduled task that still works", null) : null;
        if (!search && world.NameMatches(name)) return null;
        return new(new(LeftoverKind.Task, task.Path, 0, true, "A scheduled task whose program is gone"), DisplayName(name), HuntGroup.Safe, "Starts a file that is gone", null);
    }

    // Never: a drive root, a protected folder or one holding one, anything inside Microsoft's, Temp or Hush's own folders.
    private bool FolderAllowed(string folder)
    {
        string path = LeftoverPlaces.Normalize(folder);
        if (Path.GetPathRoot(path) is { } root && LeftoverPlaces.Normalize(root).Equals(path, StringComparison.OrdinalIgnoreCase)) return false;
        if (places.Protected.Any(p => LeftoverPlaces.Normalize(p).Equals(path, StringComparison.OrdinalIgnoreCase) || LeftoverPlaces.IsInside(p, path))) return false;
        if (places.Protected.Select(LeftoverPlaces.Normalize).Where(p => p.EndsWith("\\Microsoft", StringComparison.OrdinalIgnoreCase) || p.EndsWith("\\Temp", StringComparison.OrdinalIgnoreCase) || p.EndsWith("\\Hush", StringComparison.OrdinalIgnoreCase))
            .Any(p => LeftoverPlaces.IsInside(path, p))) return false;
        try { if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        return true;
    }

    // A folder that holds a folder named like something alive (a publisher's folder with one of its programs, a shared plug-in folder) is alive too.
    private bool HoldsAlive(string folder) => Directories(folder).Select(Path.GetFileName).OfType<string>()
        .Any(child => child.Length >= 5 && !CacheFolders.Contains(child) && !NeverNames.Contains(child) && world.NameMatches(child));

    private static bool Skip(string name) => name.Length < 3 || NeverNames.Contains(name) || name[0] is '.' or '{' or '$' or '_' || name.All(c => char.IsDigit(c) || c is '.' or '-')
        || Guid.TryParse(name, out _) || name.StartsWith("regid.", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Windows", StringComparison.OrdinalIgnoreCase);
    private static bool IsNeverKey(string name) => name.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Windows", StringComparison.OrdinalIgnoreCase) || name.Equals("Hush", StringComparison.OrdinalIgnoreCase);
    private static bool IsSecurity(string name) => SecurityWords.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase));

    private sealed record FolderLook(long Bytes, int Files, bool DisposableOnly, bool Many, DateTime Changed, bool WorkingShortcut, bool BrokenShortcutsOnly);

    private static FolderLook Look(string folder, bool startMenu)
    {
        long bytes = 0; int files = 0; bool disposable = true, many = false, working = false, brokenOnly = true;
        DateTime changed = SafeTime(() => Directory.GetLastWriteTimeUtc(folder));
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
            {
                if (++files > MaxFilesPerFolder) { many = true; disposable = false; brokenOnly = false; break; }
                bytes += file.Length;
                if (file.LastWriteTimeUtc > changed) changed = file.LastWriteTimeUtc;
                if (disposable && !Disposable(Path.GetRelativePath(folder, file.FullName))) disposable = false;
                if (startMenu)
                {
                    string extension = file.Extension;
                    if (extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
                    {
                        string? target = ShortcutTarget.Read(file.FullName);
                        if (target == null || File.Exists(target) || Directory.Exists(target)) { if (target != null) working = true; brokenOnly = false; }
                    }
                    else if (!file.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) brokenOnly = false;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { disposable = false; brokenOnly = false; }
        return new(bytes, Math.Min(files, MaxFilesPerFolder), files > 0 && disposable, many, changed, working, startMenu && files > 0 && brokenOnly);
    }

    // A cache or log: inside a folder named like one, or a file type that only ever holds one.
    internal static bool Disposable(string relative)
    {
        var parts = relative.Split('\\');
        for (int i = 0; i < parts.Length - 1; i++)
            if (CacheFolders.Contains(parts[i]) || parts[i].EndsWith("cache", StringComparison.OrdinalIgnoreCase)) return true;
        string file = parts[^1];
        return CacheExtensions.Contains(Path.GetExtension(file)) || file.Contains(".log.", StringComparison.OrdinalIgnoreCase);
    }

    // How many values the key and its sub-keys hold (at most MaxKeysPerKey keys are read) and when the key or one of its first sub-keys last changed.
    private static (int Values, DateTime? Changed, bool Many, bool PointsToExisting) LookKey(string path)
    {
        using var key = RegistryPaths.Open(path);
        if (key == null) return (0, null, false, false);
        int values = 0, keys = 0, looked = 0; bool many = false, existing = false;
        DateTime? changed = LastWrite(key);
        var pending = new Stack<(RegistryKey Key, bool Own, int Depth)>();
        pending.Push((key, false, 0));
        while (pending.Count > 0)
        {
            var (current, own, depth) = pending.Pop();
            try
            {
                if (++keys > MaxKeysPerKey) { many = true; break; }
                values += current.ValueCount;
                // Up to 300 text values are read: one that is a full path to something still on disk means a program here still uses the key.
                foreach (string name in current.GetValueNames())
                {
                    if (existing || ++looked > 300) break;
                    // Some keys keep the path in the value's name (graphics driver lists), others in its text.
                    if (PointsToExisting(name) || current.GetValue(name) is string text && PointsToExisting(text)) existing = true;
                }
                foreach (string sub in current.GetSubKeyNames())
                {
                    var child = current.OpenSubKey(sub);
                    if (child == null) continue;
                    if (depth == 0 && LastWrite(child) is { } when && (changed == null || when > changed)) changed = when;
                    pending.Push((child, true, depth + 1));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            finally { if (own) current.Dispose(); }
        }
        while (pending.Count > 0) { var (rest, own, _) = pending.Pop(); if (own) rest.Dispose(); }
        return (values, changed, many, existing);
    }

    private static bool PointsToExisting(string text)
    {
        string value = Environment.ExpandEnvironmentVariables(text.Trim().Trim('"'));
        if (value.Length < 4 || value.Length > 260 || value[1] != ':' || value[2] != '\\') return false;
        if (HuntWorld.ExeOf(text) is { } exe && File.Exists(exe)) return true;
        try { return Path.IsPathFullyQualified(value) && (File.Exists(value) || Directory.Exists(value)) && Path.GetPathRoot(value) is { } root && !value.TrimEnd('\\').Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or IOException) { return false; }
    }

    private static DateTime? LastWrite(RegistryKey key)
    {
        try { return RegQueryInfoKey(key.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out long time) == 0 ? DateTime.FromFileTimeUtc(time) : null; }
        catch (Exception ex) when (ex is ObjectDisposedException or ArgumentOutOfRangeException) { return null; }
    }

    // Certainly gone: a full local path on a ready fixed drive, outside the Windows folder, whose file and folder are both missing.
    private static bool CertainlyMissing(string exe)
    {
        try
        {
            if (!Path.IsPathFullyQualified(exe) || File.Exists(exe)) return false;
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (windows.Length > 0 && LeftoverPlaces.IsInside(exe, windows)) return false;
            if (Path.GetPathRoot(exe) is not { Length: > 0 } root) return false;
            var drive = new DriveInfo(root);
            return drive.IsReady && drive.DriveType == DriveType.Fixed && Path.GetDirectoryName(exe) is { } folder && !Directory.Exists(folder);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
    }

    // One program per name: traces whose flat names are equal or start alike (at least four letters) belong together; the shortest name is shown.
    private static List<HuntFinding> Grouped(List<HuntFinding> found)
    {
        var keys = new List<(string Flat, string Name)>();
        var result = new List<HuntFinding>(found.Count);
        foreach (var finding in found.OrderBy(finding => Flat(finding.Program).Length).ThenBy(finding => finding.Program, StringComparer.OrdinalIgnoreCase))
        {
            string flat = Flat(finding.Program);
            var match = keys.FirstOrDefault(key => key.Flat.Length >= 4 && flat.StartsWith(key.Flat, StringComparison.Ordinal) || key.Flat == flat);
            if (match.Name == null) { keys.Add((flat, finding.Program)); result.Add(finding); }
            else result.Add(finding with { Program = match.Name });
        }
        return result.DistinctBy(finding => finding.Item.Path, StringComparer.OrdinalIgnoreCase)
            .OrderBy(finding => finding.Program, StringComparer.CurrentCultureIgnoreCase).ThenBy(finding => finding.Group).ThenByDescending(finding => finding.Item.Bytes).ToList();
    }

    private static string DisplayName(string name)
    {
        string clean = Regex.Replace(Noise.Replace(name, " "), @"\s+", " ").Trim(' ', '-', '_', '.');
        return clean.Length >= 3 ? clean : name;
    }

    private static IEnumerable<string> Directories(string root)
    {
        try { return Directory.EnumerateDirectories(root).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static string[] KeyNames(string path)
    {
        using var key = RegistryPaths.Open(path);
        if (key == null) return [];
        try { return key.GetSubKeyNames(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return []; }
    }

    private static long SafeLength(string file) { try { return new FileInfo(file).Length; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; } }
    private static DateTime SafeTime(Func<DateTime> read) { try { return read(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DateTime.MinValue; } }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryInfoKey(SafeRegistryHandle key, IntPtr className, IntPtr classLength, IntPtr reserved, IntPtr subKeys, IntPtr maxSubKeyLength,
        IntPtr maxClassLength, IntPtr values, IntPtr maxValueNameLength, IntPtr maxValueLength, IntPtr securityDescriptor, out long lastWriteTime);
}
