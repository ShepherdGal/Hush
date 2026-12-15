using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Hush;

internal sealed class CleanupEngine
{
    private const string AppPaths = @"Software\Microsoft\Windows\CurrentVersion\App Paths";
    // Pro registry traces and issues (owner, November 14, 2026); tests point it at a fixture key.
    internal RegistryTraces Traces { get; set; } = RegistryTraces.Real;
    // Runs once, before the first registry entry of a clean is touched (owner, November 19, 2026: a full registry backup before each registry clean).
    // Null = done (or turned off); otherwise the reason it failed, and then every registry entry of that clean is left alone.
    internal Func<string?>? BeforeRegistryChanges { get; set; }
    // Phase 4C (owner, December 5, 2026): the Risky "Left behind by removed programs" group. The hunt (Tools/LeftoverHunt.cs) runs beside the scan as a
    // guarded step; only its Safe-to-remove findings are offered here (owner's pick A), never ticked. The clean hunts again and removes only what is
    // still Safe, through LeftoverRemover (backup first, Restore in Tools > Programs). Null = off (tests, and the window until it sets them).
    internal Func<CancellationToken, IReadOnlyList<HuntFinding>>? RemovedPrograms { get; set; }
    internal Func<string, IReadOnlyList<Leftover>, LeftoverReport>? RemoveLeftovers { get; set; }
    internal const string LeftoverToolId = "removed-program", LeftoverRoot = "Removed programs", LeftoverCategory = "RemovedPrograms";
    // Measuring hook for `Hush.Tests.exe --scan-report --timing` (Phase 2 of the work plan): told how long each location (target set) and each extra
    // step (target null) took, in milliseconds, once it ends. Called from the scan's own threads; null in the app, so it costs nothing there.
    internal Action<string, CleanupTarget?, double>? Timed { get; set; }
    // Phase 5 (owner, December 5, 2026: "recommended features"; Settings > Cleaning rules, see Cleaning/OwnRules.cs). Snapshots the window replaces as the
    // person changes them: the keep-list every scan and clean skips, the person's own folders (Review targets, checked by the root guard before every scan
    // and clean), and whether a clean removes the folders it left empty (on by default). OwnFolderRules: tests only (null = the real root rules).
    internal KeepList Keep { get; set; } = KeepList.Empty;
    internal IReadOnlyList<OwnFolder> OwnFolders { get; set; } = [];
    internal RootRules? OwnFolderRules { get; set; }
    internal bool RemoveEmptyFolders { get; set; } = true;
    private List<CleanupTarget> OwnTargets() =>
        OwnFolders.Count == 0 ? [] : Hush.OwnFolders.Targets(OwnFolders, OwnFolderRules ?? CurrentRootRules(), LogScanIssue);
    // The person's own folders as the current clean approves them (checked again at the start of each clean, so a folder removed from the list since the
    // scan is no longer an approved location).
    private volatile Dictionary<string, Approved>? ownApproved;
    internal static string DataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hush");
    // Targets (and the delete-time lookup of the approved target for an item) are built on first use: the default list
    // looks at the disk, which must not slow window startup, and the lookup is never a per-file scan of the list.
    private Lazy<IReadOnlyList<CleanupTarget>> targetSource;
    private Lazy<Dictionary<string, Approved>> approvedSource;
    // Temporary files (0.9, user direction): files of any age are found. The safety that stays: a file in use is always skipped (exclusive-handle delete)
    // and every file is checked again at delete time.
    private IReadOnlyList<CleanupTarget> targets => targetSource.Value;
    private Dictionary<string, Approved> approved => approvedSource.Value;
    private readonly bool includeRegistry;
    private readonly IRecycleBin? recycleBin;
    private readonly ISystemTools? systemTools;
    private readonly string dataDirectory;
    private readonly ProcessGate processes = new();
    // The app's own engine scans from the two-part default list (hand-written first, discovered later); an engine made with a fixed list has none.
    private readonly StagedTargets? staged;

    // A target the engine will delete from, with its wildcards parsed once instead of once per file.
    private sealed record Approved(CleanupTarget Target, string[]? Patterns);

    public CleanupEngine() : this(new StagedTargets(note => LogIssue(DataDirectory, note))) { }
    private CleanupEngine(StagedTargets staged) : this(new Lazy<IReadOnlyList<CleanupTarget>>(staged.All), true, null, new ShellRecycleBin(), new WindowsSystemTools()) => this.staged = staged;
    internal CleanupEngine(IReadOnlyList<CleanupTarget> targets, bool includeRegistry = false, string? dataDirectory = null, IRecycleBin? recycleBin = null, ISystemTools? systemTools = null)
        : this(new Lazy<IReadOnlyList<CleanupTarget>>(targets), includeRegistry, dataDirectory, recycleBin, systemTools) { }
    private CleanupEngine(Lazy<IReadOnlyList<CleanupTarget>> targetSource, bool includeRegistry, string? dataDirectory, IRecycleBin? recycleBin, ISystemTools? systemTools)
    {
        this.targetSource = targetSource;
        this.includeRegistry = includeRegistry;
        this.recycleBin = recycleBin;
        this.systemTools = systemTools;
        this.dataDirectory = dataDirectory ?? DataDirectory;
        approvedSource = NewApprovedSource();
    }

    private Lazy<Dictionary<string, Approved>> NewApprovedSource() => new(() =>
    {
        var lookup = new Dictionary<string, Approved>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targetSource.Value)
        {
            try { lookup.TryAdd(ApprovalKey(Path.GetFullPath(target.Root), target.Kind, target.Group), new(target, Patterns(target.Pattern))); }
            catch (ArgumentException) { } // An unresolvable location can never be scanned or cleaned.
        }
        return lookup;
    });

    // True when this process is elevated as a different Windows account than the person signed in (see AdminMode). Read once per target build.
    internal static bool UserLocationsSkipped => !AdminMode.Elevation.IsSignedInUser;

    private static string ApprovalKey(string root, CleanupKind kind, string group) => $"{root}|{kind}|{group}";

    // Every default location, its risk category and its rules live here and nowhere else.
    // Locations marked DeletableOnly are system-protected: a file is listed only if this user can open it for deletion right now.
    // Folders that do not exist (application not installed) are never added, so a scan only visits what is really there.
    // rejected (optional): told about every location that was left out because it is, contains or lies inside a personal or protected folder.
    // Built in two parts since Phase 2 (December 4, 2026): the hand-written locations (fast) and the ones app discovery finds (it walks AppData, so it takes
    // longer). A scan starts on the first part while the second is still being found. Both parts are finished the same way (long paths, other account,
    // root guard), so this list is exactly the one a single pass gave.
    internal static List<CleanupTarget> DefaultTargets(Action<string>? rejected = null)
    {
        var handWritten = HandWrittenTargets();
        var discovered = DiscoveredTargets(handWritten);
        var list = Finish([.. handWritten], rejected);
        list.AddRange(Finish(discovered, rejected));
        return list;
    }

    // The two parts, each built once per engine and only when first asked for; the app's engine scans from these.
    private sealed class StagedTargets
    {
        private readonly Lazy<List<CleanupTarget>> raw = new(HandWrittenTargets);
        private readonly Lazy<List<CleanupTarget>> handWritten, discovered;
        internal StagedTargets(Action<string>? rejected)
        {
            handWritten = new(() => Finish([.. raw.Value], rejected));
            discovered = new(() => Finish(DiscoveredTargets(raw.Value), rejected));
        }
        internal List<CleanupTarget> HandWritten => handWritten.Value;
        internal List<CleanupTarget> Discovered => discovered.Value;
        internal IReadOnlyList<CleanupTarget> All() => [.. HandWritten, .. Discovered];
    }

    private static List<CleanupTarget> HandWrittenTargets()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string systemDrive = (Environment.GetEnvironmentVariable("SystemDrive") ?? Path.GetPathRoot(windows) ?? "C:").TrimEnd('\\') + "\\";
        static TimeSpan Days(int days) => TimeSpan.FromDays(days);
        const string dumps = "*.dmp;*.hdmp;*.mdmp";
        var list = new List<CleanupTarget>
        {
            // ----- Recommended -----
            new(Path.GetTempPath(), "User temp", CleanupKind.Temp, TimeSpan.Zero, Category: "Temp"),
            new(Path.Combine(windows, "Temp"), "Windows temp", CleanupKind.Temp, TimeSpan.Zero, Category: "Temp"),
            // Explorer keeps these open, so only unlocked files are listed.
            new(Path.Combine(local, "Microsoft", "Windows", "Explorer"), "Thumbnail cache", CleanupKind.Cache, Days(1),
                "thumbcache_*.db;iconcache_*.db", Recursive: false, Category: "Thumbnails", DeletableOnly: true),
            // Windows Error Reporting archives/queues (per user, then machine-wide).
            new(Path.Combine(local, "Microsoft", "Windows", "WER", "ReportArchive"), "Windows diagnostics", CleanupKind.Junk, Days(30), "*.wer;" + dumps, Category: "Junk"),
            new(Path.Combine(local, "Microsoft", "Windows", "WER", "ReportQueue"), "Windows diagnostics", CleanupKind.Junk, Days(30), "*.wer;" + dumps, Category: "Junk"),
            new(Path.Combine(common, "Microsoft", "Windows", "WER", "ReportArchive"), "Windows diagnostics", CleanupKind.Junk, Days(30), "*.wer;" + dumps, Category: "Junk", DeletableOnly: true),
            new(Path.Combine(common, "Microsoft", "Windows", "WER", "ReportQueue"), "Windows diagnostics", CleanupKind.Junk, Days(30), "*.wer;" + dumps, Category: "Junk", DeletableOnly: true),
            // Scratch space Windows Error Reporting uses while it packages a report.
            new(Path.Combine(local, "Microsoft", "Windows", "WER", "Temp"), "Windows diagnostics", CleanupKind.Temp, Days(7), Category: "Junk"),
            new(Path.Combine(common, "Microsoft", "Windows", "WER", "Temp"), "Windows diagnostics", CleanupKind.Temp, Days(7), Category: "Junk", DeletableOnly: true),
            // Windows Update downloads, update logs, Delivery Optimization and setup logs (Review, opt-in, usually need administrator rights).
            // While Windows is installing an update (the servicing worker is running) its downloads are in use: the location is skipped with a note, never forced.
            new(Path.Combine(windows, "SoftwareDistribution", "Download"), "Windows Update downloads", CleanupKind.Temp, Days(14), Processes: ["TiWorker", "TrustedInstaller"], Category: "Update", DeletableOnly: true),
            new(Path.Combine(windows, "Logs", "WindowsUpdate"), "Windows Update logs", CleanupKind.Temp, Days(14), "*.etl", Category: "Update", DeletableOnly: true),
            new(Path.Combine(windows, "ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache"),
                "Delivery Optimization cache", CleanupKind.Cache, Days(7), Category: "Delivery", DeletableOnly: true),
            new(Path.Combine(windows, "SoftwareDistribution", "DeliveryOptimization"), "Delivery Optimization cache", CleanupKind.Cache, Days(7), Category: "Delivery", DeletableOnly: true),
            new(Path.Combine(common, "USOShared", "Logs"), "Update Orchestrator logs", CleanupKind.Temp, Days(14), "*.etl;*.log", Category: "Update", DeletableOnly: true),
            new(Path.Combine(windows, "Panther"), "Windows setup logs", CleanupKind.Temp, Days(30), "*.log;*.etl", Category: "Setup", DeletableOnly: true),
            // Windows servicing and DISM logs (Review, opt-in, protected). The Event Log, security logs and boot logs are never listed.
            new(Path.Combine(windows, "Logs", "CBS"), "Windows servicing logs", CleanupKind.Temp, Days(30), "*.log;*.cab", Category: "SystemLogs", DeletableOnly: true),
            new(Path.Combine(windows, "Logs", "DISM"), "Windows servicing logs", CleanupKind.Temp, Days(30), "*.log", Category: "SystemLogs", DeletableOnly: true),
            new(Path.Combine(windows, "Logs", "MoSetup"), "Windows servicing logs", CleanupKind.Temp, Days(30), "*.log;*.etl", Category: "SystemLogs", DeletableOnly: true),
            new(Path.Combine(windows, "Logs", "waasmedic"), "Windows servicing logs", CleanupKind.Temp, Days(30), "*.etl;*.log", Category: "SystemLogs", DeletableOnly: true),
            new(Path.Combine(windows, "Logs", "NetSetup"), "Windows servicing logs", CleanupKind.Temp, Days(30), "*.log;*.etl", Category: "SystemLogs", DeletableOnly: true),
            new(Path.Combine(windows, "Logs", "DPX"), "Windows servicing logs", CleanupKind.Temp, Days(30), "*.log", Category: "SystemLogs", DeletableOnly: true),
            // Driver-install history (setupapi.dev.log and friends) is only useful for troubleshooting a driver install.
            new(Path.Combine(windows, "INF"), "Windows driver-install logs", CleanupKind.Temp, Days(30), "setupapi*.log", Recursive: false, Category: "SystemLogs", DeletableOnly: true),
            new(Path.Combine(windows, "Debug"), "Windows debug logs", CleanupKind.Temp, Days(30), "*.log", Recursive: false, Category: "SystemLogs", DeletableOnly: true),
            // Microsoft Defender: only its own diagnostic support logs. Never Scans, Quarantine, History, Definition Updates or Platform.
            new(Path.Combine(common, "Microsoft", "Windows Defender", "Support"), "Defender diagnostic logs", CleanupKind.Temp, Days(7),
                "MPLog-*.log;MpCmdRun*.log;MpWppTracing-*.etl;MpDetection*.log", Recursive: false, Category: "Defender", DeletableOnly: true),
            // ----- Additional system items -----
            // Crash reports and memory dumps (never anything but dump files).
            new(Path.Combine(local, "CrashDumps"), "Crash reports", CleanupKind.Temp, Days(14), "*.dmp", Category: "Crash"),
            new(Path.Combine(windows, "Minidump"), "Crash reports", CleanupKind.Temp, Days(14), "*.dmp", Category: "Crash", DeletableOnly: true),
            new(Path.Combine(windows, "LiveKernelReports"), "Crash reports", CleanupKind.Temp, Days(14), "*.dmp", Category: "Crash", DeletableOnly: true),
            new(windows, "Crash reports", CleanupKind.Temp, Days(14), "MEMORY.DMP", Recursive: false, Category: "Crash", DeletableOnly: true),
            // Leftover installer extractions at the drive root (Review, opt-in, protected).
            new(Path.Combine(systemDrive, "NVIDIA"), "Driver installer leftovers", CleanupKind.Temp, Days(30), Category: "Installer", DeletableOnly: true),
            new(Path.Combine(systemDrive, "AMD"), "Driver installer leftovers", CleanupKind.Temp, Days(30), Category: "Installer", DeletableOnly: true),
            // Shortcuts whose application and install folder are verified missing.
            new(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Broken shortcuts", CleanupKind.Shortcut, Days(7), "*.lnk", Recursive: false, Category: "Shortcuts"),
            new(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Broken shortcuts", CleanupKind.Shortcut, Days(7), "*.lnk", Category: "Shortcuts"),
            new(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "Broken shortcuts", CleanupKind.Shortcut, Days(7), "*.lnk", Recursive: false, Category: "Shortcuts", DeletableOnly: true),
            new(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Broken shortcuts", CleanupKind.Shortcut, Days(7), "*.lnk", Category: "Shortcuts", DeletableOnly: true),
            // ----- Computer usage traces -----
            // Only the shortcuts Windows and Office keep to list recent files. The files themselves, and jump lists, are never touched.
            new(Path.Combine(roaming, "Microsoft", "Windows", "Recent"), "Recent item shortcuts", CleanupKind.Temp, TimeSpan.Zero, "*.lnk", Recursive: false, Category: "RecentAccess"),
            new(Path.Combine(roaming, "Microsoft", "Office", "Recent"), "Office recent documents", CleanupKind.Temp, TimeSpan.Zero, "*.lnk", Recursive: false, Category: "RecentDocs"),
            // Diagnostic trace files only; never the Windows Event Log (.evtx) and never security logs.
            new(Path.Combine(common, "Microsoft", "Diagnosis", "ETLLogs"), "Windows diagnostic traces", CleanupKind.Temp, Days(1), "*.etl", Category: "EventTrace", DeletableOnly: true),
            new(Path.Combine(windows, "Logs", "SIH"), "Windows update trace logs", CleanupKind.Temp, Days(1), "*.etl", Category: "EventTrace", DeletableOnly: true),
        };
        // Adds one target per named sub-folder of baseDir that exists today. The application must be closed (processes) for its cache.
        void AddFolders(string category, string group, CleanupKind kind, int days, string baseDir, string[] subfolders, string[]? processes = null,
            string? pattern = null, bool deletableOnly = false, bool recursive = true)
        {
            if (!Directory.Exists(baseDir)) return;
            foreach (var sub in subfolders)
            {
                string folder = Path.Combine(baseDir, sub);
                if (Directory.Exists(folder)) list.Add(new(folder, group, kind, Days(days), pattern, processes, recursive, category, deletableOnly));
            }
        }
        List<string> Folders(string parent, string pattern = "*")
        {
            try { return Directory.Exists(parent) ? Directory.EnumerateDirectories(parent, pattern).ToList() : []; }
            catch (Exception ex) when (IsFileError(ex)) { return []; }
        }
        // Legacy Internet Explorer / WebView cache folders only. INetCache also holds Outlook and Word attachment copies (Content.Outlook,
        // Content.Word) and, on some PCs, whole application data folders, so it is never cleaned as a whole.
        AddFolders("InternetCache", "Temporary Internet Files", CleanupKind.Cache, 7, Path.Combine(local, "Microsoft", "Windows", "INetCache"),
            ["IE", "Content.IE5", Path.Combine("Low", "Content.IE5")]);
        // Old CHKDSK fragments at the drive root (found.000 ...).
        foreach (var folder in Folders(systemDrive, "found.*"))
            list.Add(new(folder, "Old CHKDSK files", CleanupKind.Temp, Days(30), "*.chk", Category: "Installer", DeletableOnly: true));
        // Phase C (owner, November 19, 2026): web server (IIS) log files, Windows' font cache (Pro, Advanced: rebuilt by Windows, the first start after can
        // be slower; in use while the font service runs, so usually only what it lets go) and broken shortcuts in Quick Launch / pinned taskbar folders.
        string iisLogs = Path.Combine(systemDrive, "inetpub", "logs", "LogFiles");
        if (Directory.Exists(iisLogs)) list.Add(new(iisLogs, "Web server (IIS) logs", CleanupKind.Temp, Days(14), "*.log", Category: "SystemLogs", DeletableOnly: true));
        string fontCache = Path.Combine(windows, "ServiceProfiles", "LocalService", "AppData", "Local", "FontCache");
        if (Directory.Exists(fontCache)) list.Add(new(fontCache, "Windows font cache", CleanupKind.Cache, Days(1), "*.dat", Recursive: false, Category: "FontCache", DeletableOnly: true));
        string quickLaunch = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Internet Explorer", "Quick Launch");
        if (Directory.Exists(quickLaunch)) list.Add(new(quickLaunch, "Broken shortcuts", CleanupKind.Shortcut, Days(7), "*.lnk", Category: "Shortcuts"));
        // Prefetch: Windows' own hints about which programs you start. Pruning entries older than 30 days removes stale apps without slowing down daily ones.
        // Review, never Safe. System-protected: listed only when this user may delete the file.
        string prefetch = Path.Combine(windows, "Prefetch");
        if (Directory.Exists(prefetch))
            list.Add(new(prefetch, "Prefetch files", CleanupKind.Cache, Days(30), "*.pf", Recursive: false, Category: "Prefetch", DeletableOnly: true));
        // Shader caches are rebuilt by the graphics driver on demand.
        AddFolders("DirectX", "DirectX cache", CleanupKind.Cache, 7, local, ["D3DSCache"]);
        AddFolders("DirectX", "DirectX cache", CleanupKind.Cache, 7, Path.Combine(local, "Microsoft"), ["DirectX Shader Cache"]);
        AddFolders("NvidiaShader", "NVIDIA shader cache", CleanupKind.Cache, 7, Path.Combine(local, "NVIDIA"), ["DXCache", "GLCache", "ComputeCache", "OptixCache"]);
        AddFolders("NvidiaShader", "NVIDIA shader cache", CleanupKind.Cache, 7, Path.Combine(local, "NVIDIA Corporation"), ["NV_Cache"]);
        AddFolders("NvidiaShader", "NVIDIA shader cache", CleanupKind.Cache, 7, Path.Combine(roaming, "NVIDIA"), ["ComputeCache"]);
        AddFolders("NvidiaShader", "NVIDIA shader cache", CleanupKind.Cache, 7, Path.Combine(common, "NVIDIA Corporation"), ["NV_Cache"], deletableOnly: true);
        AddFolders("GpuShader", "AMD shader cache", CleanupKind.Cache, 7, Path.Combine(local, "AMD"), ["DxCache", "DxcCache", "GLCache", "VkCache"]);
        AddFolders("GpuShader", "Intel shader cache", CleanupKind.Cache, 7, Path.Combine(local, "Intel"), ["ShaderCache"]);
        // Windows apps (Store/MSIX) keep their own temporary state and web cache inside each package folder.
        foreach (var package in Folders(Path.Combine(local, "Packages")))
        {
            AddFolders("Temp", "Windows app temp files", CleanupKind.Temp, 3, package, ["TempState", Path.Combine("AC", "Temp")]);
            AddFolders("Cache", "Windows app cache", CleanupKind.Cache, 7, package, [Path.Combine("AC", "INetCache")]);
        }
        AddFolders("Cache", "Microsoft Store cache", CleanupKind.Cache, 7, Path.Combine(local, "Packages", "Microsoft.WindowsStore_8wekyb3d8bbwe"), ["LocalCache"], ["WinStore.App"]);
        // Certificate download cache (Pro, Advanced; owner, November 14, 2026): copies of revocation lists and certificates Windows
        // downloaded to check signatures. It downloads them again when needed; the certificate store itself is never touched.
        AddFolders("CertCache", "Certificate download cache", CleanupKind.Cache, 7, Path.Combine(Path.GetDirectoryName(local)!, "LocalLow", "Microsoft", "CryptnetUrlCache"), ["Content", "MetaData"]);
        // CapCut keeps effect, template and AI caches in User Data\Cache and downloads them again when needed; drafts and exports live elsewhere.
        AddFolders("Cache", "CapCut cache", CleanupKind.Cache, 7, Path.Combine(local, "CapCut", "User Data"), ["Cache"], ["CapCut"]);
        // Office keeps downloaded add-ins (web extensions) in Wef and fetches them again. OfficeFileCache and UnsavedFiles are never touched.
        AddFolders("Cache", "Office add-in cache", CleanupKind.Cache, 7, Path.Combine(local, "Microsoft", "Office", "16.0"), ["Wef"],
            ["WINWORD", "EXCEL", "POWERPNT", "OUTLOOK", "ONENOTE", "MSACCESS", "VISIO", "MSPUB"]);
        // Installers that apps downloaded for their next update (electron-updater style: installer.exe and a pending folder inside <app>-updater).
        // The app downloads the update again if it still needs it. Only these exact files and the pending folder, only when that layout is present.
        foreach (var updater in Folders(local, "*-updater").Concat(Folders(local, "*.update")))
        {
            string name = Path.GetFileName(updater), pending = Path.Combine(updater, "pending");
            bool hasPending = Directory.Exists(pending);
            if (!hasPending && !File.Exists(Path.Combine(updater, "installer.exe"))) continue;
            list.Add(new(updater, $"Update downloads ({name})", CleanupKind.Cache, Days(7), "installer.exe;current.blockmap", Recursive: false, Category: "Cache"));
            if (hasPending) list.Add(new(pending, $"Update downloads ({name} pending)", CleanupKind.Cache, Days(7), null, Category: "Cache"));
        }
        AddFolders("Cache", "Remote Desktop cache", CleanupKind.Cache, 7, Path.Combine(local, "Microsoft", "Terminal Server Client"), ["Cache"], pattern: "*.bmc;*.bin");
        // Chromium browsers. Per profile: rebuildable caches (Review), history files (Review) and the cookie database (Advanced). Passwords
        // ("Login Data"), bookmarks, saved sessions, autofill and extensions are never listed. Group names stay stable (Brave-Browser) for audit logs.
        const string chromiumHistory = "History;History-journal;Visited Links;Top Sites;Top Sites-journal;Network Action Predictor;Network Action Predictor-journal;Shortcuts;Shortcuts-journal";
        foreach (var browser in new[] { (Path.Combine("Google", "Chrome", "User Data"), "Chrome", "chrome", "BrowserChrome"),
            (Path.Combine("Microsoft", "Edge", "User Data"), "Edge", "msedge", "BrowserEdge"),
            (Path.Combine("BraveSoftware", "Brave-Browser", "User Data"), "Brave-Browser", "brave", "BrowserOther"),
            (Path.Combine("Vivaldi", "User Data"), "Vivaldi", "vivaldi", "BrowserOther") })
        {
            string userData = Path.Combine(local, browser.Item1);
            if (!Directory.Exists(userData) || !SafePath(userData, userData)) continue;
            AddFolders(browser.Item4, browser.Item2 + " cache", CleanupKind.Cache, 7, userData, ["GrShaderCache", "ShaderCache", "DawnCache", "GraphiteDawnCache"], [browser.Item3]);
            // Component and extension installer downloads that the browser fetches again when it needs them.
            AddFolders(browser.Item4, browser.Item2 + " cache", CleanupKind.Cache, 14, userData, ["component_crx_cache", "extensions_crx_cache"], [browser.Item3]);
            // Crash reports and usage-metrics files (the "log files" of a Chromium browser).
            AddFolders("BrowserLogs", browser.Item2 + " crash reports", CleanupKind.Temp, 14, Path.Combine(userData, "Crashpad"), ["reports"], [browser.Item3], "*.dmp;*.meta");
            AddFolders("BrowserLogs", browser.Item2 + " usage metrics", CleanupKind.Temp, 14, userData, ["BrowserMetrics"], [browser.Item3], "*.pma");
            foreach (var profile in Folders(userData))
            {
                string name = Path.GetFileName(profile);
                if (name != "Default" && !name.StartsWith("Profile ", StringComparison.Ordinal)) continue;
                AddFolders(browser.Item4, browser.Item2 + " cache", CleanupKind.Cache, 7, profile,
                    ["Cache", "Code Cache", "GPUCache", "DawnGraphiteCache", "DawnWebGPUCache", "Media Cache"], [browser.Item3]);
                list.Add(new(profile, browser.Item2 + " history", CleanupKind.Junk, TimeSpan.Zero, chromiumHistory, [browser.Item3], false, "BrowserHistory"));
                AddFolders("BrowserCookies", browser.Item2 + " cookies", CleanupKind.Junk, 0, profile, ["Network"], [browser.Item3], "Cookies;Cookies-journal", recursive: false);
                list.Add(new(profile, browser.Item2 + " website icons", CleanupKind.Junk, TimeSpan.Zero, "Favicons;Favicons-journal", [browser.Item3], false, "WebsiteIcons"));
            }
        }
        foreach (var opera in new[] { "Opera Stable", "Opera GX Stable" })
        {
            string root = Path.Combine(local, "Opera Software", opera);
            AddFolders("BrowserOther", "Opera cache", CleanupKind.Cache, 7, root, ["Cache", "Code Cache", "GPUCache"], ["opera"]);
            AddFolders("BrowserOther", "Opera cache", CleanupKind.Cache, 7, Path.Combine(root, "Default"), ["Cache", "Code Cache", "GPUCache"], ["opera"]);
        }
        foreach (var profile in Folders(Path.Combine(local, "Mozilla", "Firefox", "Profiles")))
            AddFolders("BrowserFirefox", "Firefox cache", CleanupKind.Cache, 7, profile, ["cache2", "startupCache", "thumbnails", "jumpListCache", "OfflineCache"], ["firefox"]);
        foreach (var profile in Folders(Path.Combine(roaming, "Mozilla", "Firefox", "Profiles")))
            if (Directory.Exists(profile))
            {
                list.Add(new(profile, "Firefox cookies", CleanupKind.Junk, TimeSpan.Zero, "cookies.sqlite;cookies.sqlite-wal;cookies.sqlite-shm", ["firefox"], false, "BrowserCookies"));
                list.Add(new(profile, "Firefox website icons", CleanupKind.Junk, TimeSpan.Zero, "favicons.sqlite;favicons.sqlite-wal;favicons.sqlite-shm", ["firefox"], false, "WebsiteIcons"));
            }
        // Firefox crash reports (the dump and its description) in the roaming profile, only while Firefox is closed.
        AddFolders("BrowserLogs", "Firefox crash reports", CleanupKind.Temp, 14, Path.Combine(roaming, "Mozilla", "Firefox"), ["Crash Reports"], ["firefox"], "*.dmp;*.extra;*.txt");
        // NVIDIA app: driver installers it downloaded (the installed driver is not affected).
        AddFolders("NvidiaApp", "NVIDIA installer downloads", CleanupKind.Cache, 30, Path.Combine(common, "NVIDIA Corporation"), ["Downloader"], deletableOnly: true);
        AddFolders("NvidiaApp", "NVIDIA driver logs", CleanupKind.Temp, 14, Path.Combine(common, "NVIDIA Corporation"), ["umdlogs"], pattern: "*.log;*.txt", deletableOnly: true, recursive: false);
        // Firefox keeps downloaded update packages per installation; only the package and log files, only while Firefox is closed.
        foreach (var updates in Folders(Path.Combine(local, "Mozilla", "updates")))
            AddFolders("BrowserUpdates", "Firefox update files", CleanupKind.Cache, 7, updates, ["updates"], ["firefox"], "*.mar;*.log;*.bak");
        // Chat, editor and launcher apps built on web engines: their caches rebuild on next start.
        AddFolders("Cache", "Discord cache", CleanupKind.Cache, 7, Path.Combine(roaming, "discord"), ["Cache", "Code Cache", "GPUCache"], ["discord"]);
        AddFolders("Cache", "Slack cache", CleanupKind.Cache, 7, Path.Combine(roaming, "Slack"), ["Cache", "Code Cache", "GPUCache"], ["slack"]);
        AddFolders("Cache", "Teams cache", CleanupKind.Cache, 7, Path.Combine(roaming, "Microsoft", "Teams"), ["Cache", "blob_storage", "GPUCache", "tmp", "Code Cache"], ["teams"]);
        AddFolders("Cache", "VS Code cache", CleanupKind.Cache, 7, Path.Combine(roaming, "Code"), ["Cache", "CachedData", "CachedExtensionVSIXs", "Code Cache", "GPUCache"], ["code"]);
        AddFolders("Cache", "Steam web cache", CleanupKind.Cache, 7, Path.Combine(local, "Steam"), ["htmlcache"], ["steam", "steamwebhelper"]);
        foreach (var web in Folders(Path.Combine(local, "EpicGamesLauncher", "Saved"), "webcache*"))
            list.Add(new(web, "Epic Games Launcher web cache", CleanupKind.Cache, Days(7), null, ["EpicGamesLauncher", "EpicWebHelper"], true, "Cache"));
        // Microsoft WebView2 app caches (AppDiscovery skips Microsoft and Packages\Microsoft.* trees): New Teams, New Outlook and Windows Widgets.
        void AddWebView2(string group, string ebWebView, string[] procs)
        {
            if (!Directory.Exists(ebWebView)) return;
            AddFolders("Cache", group, CleanupKind.Cache, 7, ebWebView, ["GrShaderCache", "ShaderCache", "DawnCache", "GraphiteDawnCache"], procs);
            AddFolders("Cache", group, CleanupKind.Cache, 7, Path.Combine(ebWebView, "Default"), ["Cache", "Code Cache", "GPUCache", "DawnGraphiteCache", "DawnWebGPUCache"], procs);
        }
        foreach (var pkg in Folders(Path.Combine(local, "Packages"), "MSTeams_*"))
            AddWebView2("New Teams cache", Path.Combine(pkg, "LocalCache", "Microsoft", "MSTeams", "EBWebView"), ["ms-teams"]);
        AddWebView2("New Outlook cache", Path.Combine(local, "Microsoft", "Olk", "EBWebView"), ["olk"]);
        foreach (var pkg in Folders(Path.Combine(local, "Packages"), "Microsoft.OutlookForWindows_*"))
            AddWebView2("New Outlook cache", Path.Combine(pkg, "LocalCache", "Local", "Microsoft", "Olk", "EBWebView"), ["olk"]);
        foreach (var pkg in Folders(Path.Combine(local, "Packages"), "MicrosoftWindows.Client.WebExperience_*"))
            AddWebView2("Windows Widgets cache", Path.Combine(pkg, "LocalState", "EBWebView"), ["Widgets", "WidgetService"]);
        // Spotify media cache (Storage is skipped by AppDiscovery), Telegram media cache (never touches chat DBs/auth), and game launcher web caches.
        AddFolders("Cache", "Spotify cache", CleanupKind.Cache, 7, Path.Combine(local, "Spotify"),
            ["Storage", Path.Combine("Browser", "Cache"), Path.Combine("Browser", "Code Cache"), Path.Combine("Browser", "GPUCache")], ["Spotify"]);
        AddFolders("Cache", "Telegram media cache", CleanupKind.Cache, 7, Path.Combine(roaming, "Telegram Desktop", "tdata", "user_data"),
            ["cache", "media_cache"], ["Telegram"]);
        AddFolders("Cache", "Battle.net cache", CleanupKind.Cache, 7, Path.Combine(local, "Battle.net"), ["BrowserCache", "Cache"], ["Battle.net"]);
        AddFolders("Cache", "Battle.net cache", CleanupKind.Cache, 7, Path.Combine(roaming, "Battle.net"), ["BrowserCache"], ["Battle.net"]);
        AddFolders("Cache", "EA App cache", CleanupKind.Cache, 7, Path.Combine(local, "Electronic Arts", "EA Desktop"),
            [Path.Combine("CEF", "Cache"), Path.Combine("CEF", "Code Cache"), Path.Combine("CEF", "GPUCache"), "BrowserCache", "cache"], ["EADesktop", "EABackgroundService"]);
        AddFolders("Cache", "Ubisoft Connect cache", CleanupKind.Cache, 7, Path.Combine(local, "Ubisoft Game Launcher"),
            [Path.Combine("cache", "http2"), Path.Combine("cache", "assets")], ["upc", "UbisoftConnect"]);
        AddFolders("Cache", "GOG Galaxy cache", CleanupKind.Cache, 7, Path.Combine(local, "GOG.com", "Galaxy"), ["webcache"], ["GalaxyClient", "GalaxyClientHelper"]);
        AddFolders("Cache", "Riot Client cache", CleanupKind.Cache, 7, Path.Combine(local, "Riot Games", "Riot Client"), [Path.Combine("Data", "Cache")], ["RiotClientServices", "RiotClientUx"]);
        // Logs and caches of other common programs (all rebuilt or rewritten by the program itself).
        AddFolders("Cache", "Zoom logs", CleanupKind.Temp, 14, Path.Combine(roaming, "Zoom"), ["logs"], ["zoom"], "*.log;*.txt");
        AddFolders("Cache", "Epic Games Launcher logs", CleanupKind.Temp, 14, Path.Combine(local, "EpicGamesLauncher", "Saved"), ["Logs"], ["EpicGamesLauncher"], "*.log");
        AddFolders("Cache", "Windows Package Manager logs", CleanupKind.Temp, 14, Path.Combine(local, "Packages", "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe", "LocalState"), ["DiagOutputDir"], pattern: "*.log");
        AddFolders("Cache", "Java download cache", CleanupKind.Cache, 30, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "Sun", "Java", "Deployment"), ["cache"], ["java", "javaw"]);
        // Developer and creator caches: rebuildable, but re-downloading or re-indexing costs time, so they are Review (opt-in).
        AddFolders("DevCache", "NuGet cache", CleanupKind.Cache, 14, Path.Combine(local, "NuGet"), ["v3-cache", "plugins-cache", "Cache"]);
        // The restored packages themselves (0.9): re-downloaded on the next build, so an offline build fails until then. Its own Review row.
        AddFolders("NuGetPackages", "NuGet packages", CleanupKind.Cache, 0, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget"), ["packages"]);
        // Download caches of programming tools in the home folder (their own category, because they are outside AppData). Each is fetched again by its tool; only these
        // cache folders, never a tool's installed toolchains, projects, settings or the local Maven repository (which can hold the only copy of a locally built library).
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        AddFolders("DevHomeCaches", "Gradle cache", CleanupKind.Cache, 14, Path.Combine(home, ".gradle"), ["caches"], ["java", "gradle", "studio64"]);
        AddFolders("DevHomeCaches", "Cargo crate downloads", CleanupKind.Cache, 14, Path.Combine(home, ".cargo", "registry"), ["cache"], ["cargo", "rustc"]);
        AddFolders("DevHomeCaches", "Bun install cache", CleanupKind.Cache, 14, Path.Combine(home, ".bun", "install"), ["cache"], ["bun"]);
        // Caches of apps found on a real PC: Stremio's streaming cache (chunks of what was streamed, fetched again when watched), Dart's pub cache and the TypeScript
        // server's acquired type definitions (VS Code and Visual Studio fetch them again).
        AddFolders("Cache", "Stremio streaming cache", CleanupKind.Cache, 3, Path.Combine(roaming, "stremio", "stremio-server"), ["stremio-cache"], ["stremio", "stremio-runtime"]);
        AddFolders("DevCache", "Dart pub cache", CleanupKind.Cache, 14, Path.Combine(local, "Pub"), ["Cache"], ["dart", "flutter"]);
        foreach (var version in Folders(Path.Combine(local, "Microsoft", "TypeScript")))
            AddFolders("DevCache", "TypeScript type cache", CleanupKind.Cache, 14, version, ["node_modules"], ["Code", "devenv"]);
        // Large downloads and installed-app files (Advanced, red, opt-in: owner request). Each folder is re-downloaded or reinstalled by its own app, but that can take a
        // long time, the app may not start until then, and (Unity Asset Store) the packages must be fetched again from the person's account. Only these exact folders,
        // only while the app is closed, never any project, document, setting or sign-in of the app.
        AddFolders("DownloadsUnity", "Unity Asset Store downloads", CleanupKind.Cache, 0, Path.Combine(roaming, "Unity"), ["Asset Store-5.x"], ["Unity", "Unity Hub"]);
        AddFolders("DownloadsAutodesk", "Fusion 360 app files (webdeploy)", CleanupKind.Cache, 0, Path.Combine(local, "Autodesk"), ["webdeploy"], ["Fusion360", "FusionLauncher"]);
        AddFolders("DownloadsCapCut", "CapCut app files", CleanupKind.Cache, 0, Path.Combine(local, "CapCut"), ["Apps"], ["CapCut"]);
        AddFolders("DownloadsCodex", "Codex runtimes", CleanupKind.Cache, 0, Path.Combine(home, ".cache"), ["codex-runtimes"], ["codex", "Codex"]);
        AddFolders("DownloadsZed", "Zed downloaded tools", CleanupKind.Cache, 0, Path.Combine(local, "Zed"), ["copilot", "node"], ["Zed", "zed"]);
        AddFolders("DownloadsGitHub", "GitHub Desktop update packages", CleanupKind.Cache, 0, Path.Combine(local, "GitHubDesktop"), ["packages"], ["GitHubDesktop"]);
        // Owner's pick (December 15, 2026, "Test browsers (as Risky)"): the browsers that automated-test tools downloaded. Risky: they come back only by downloading
        // them again, the next time a test needs them. Only these exact folders; a browser in use keeps its files (each delete needs an exclusive handle).
        AddFolders("TestBrowsers", "Downloaded test browsers", CleanupKind.Cache, 0, local, ["ms-playwright"]);
        AddFolders("TestBrowsers", "Downloaded test browsers", CleanupKind.Cache, 0, Path.Combine(home, ".cache"), ["puppeteer"]);
        // Owner's pick (December 15, 2026, "Developer download caches"): the download caches of desktop app frameworks' build tools (fetched again when needed).
        AddFolders("DevCache", "App framework downloads", CleanupKind.Cache, 0, Path.Combine(local, "electron"), ["Cache"]);
        AddFolders("DevCache", "App framework downloads", CleanupKind.Cache, 0, Path.Combine(local, "electron-builder"), ["Cache"]);
        AddFolders("DevCache", "npm cache", CleanupKind.Cache, 14, local, ["npm-cache"]);
        AddFolders("DevCache", "pnpm cache", CleanupKind.Cache, 14, Path.Combine(local, "pnpm"), ["cache"]);
        AddFolders("DevCache", "pip cache", CleanupKind.Cache, 14, Path.Combine(local, "pip"), ["Cache"]);
        AddFolders("DevCache", "Yarn cache", CleanupKind.Cache, 14, Path.Combine(local, "Yarn"), ["Cache"]);
        AddFolders("DevCache", "Composer cache", CleanupKind.Cache, 14, Path.Combine(local, "Composer"), ["cache"]);
        AddFolders("DevCache", "Poetry cache", CleanupKind.Cache, 14, Path.Combine(local, "pypoetry"), ["Cache"]);
        AddFolders("DevCache", "Go build cache", CleanupKind.Cache, 14, local, ["go-build"]);
        foreach (var ide in Folders(Path.Combine(local, "JetBrains")))
            AddFolders("DevCache", "JetBrains caches", CleanupKind.Cache, 14, ide, ["caches"]);
        foreach (var studio in Folders(Path.Combine(local, "Google")).Where(path => Path.GetFileName(path).StartsWith("AndroidStudio", StringComparison.Ordinal)))
            AddFolders("DevCache", "Android Studio caches", CleanupKind.Cache, 14, studio, ["caches"]);
        foreach (var version in Folders(Path.Combine(local, "Microsoft", "VisualStudio")))
            AddFolders("DevCache", "Visual Studio caches", CleanupKind.Cache, 14, version, ["ComponentModelCache"], ["devenv"]);
        AddFolders("DevCache", "Adobe media cache", CleanupKind.Cache, 14, Path.Combine(roaming, "Adobe", "Common"),
            ["Media Cache Files", "Media Cache", "Peak Files"], ["Adobe Premiere Pro", "AfterFX", "Adobe Media Encoder", "Audition"]);
        // Application usage logs written by the .NET runtime (which programs ran); the programs themselves are untouched.
        // More developer and creator caches found on a real PC (all rebuilt by the tools themselves).
        AddFolders("DevCache", "uv cache", CleanupKind.Cache, 14, Path.Combine(local, "uv"), ["cache"]);
        AddFolders("DevCache", "node-gyp cache", CleanupKind.Cache, 14, Path.Combine(local, "node-gyp"), ["Cache"]);
        AddFolders("DevCache", "Adobe analyzer cache", CleanupKind.Cache, 14, Path.Combine(roaming, "Adobe", "Common"), ["Analyzer Cache Files"],
            ["Adobe Premiere Pro", "AfterFX", "Adobe Media Encoder", "Audition"]);
        AddFolders("Cache", "Squirrel installer temp", CleanupKind.Temp, 14, local, ["SquirrelTemp"]);
        list.Add(new(Path.Combine(common, "Microsoft", "EdgeUpdate", "Log"), "Edge updater logs", CleanupKind.Temp, Days(14), "*.log;*.log.*", Category: "SystemLogs", DeletableOnly: true));
        AddFolders("UsageHistory", ".NET usage logs", CleanupKind.Temp, 0, Path.Combine(local, "Microsoft"), ["CLR_v4.0\\UsageLogs", "CLR_v4.0_32\\UsageLogs"], pattern: "*.log", recursive: false);
        return list;
    }

    // Apps without a hand-written rule: Electron/WebView2/CEF caches, Firefox-family caches, per-app logs, temp and crash dumps (see AppDiscovery).
    // Locations the hand-written rules already own are not added twice (compared with their roots as written, before Finish). The walk is bounded.
    private static List<CleanupTarget> DiscoveredTargets(IReadOnlyList<CleanupTarget> handWritten) =>
        AppDiscovery.Discover(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Path.GetTempPath(), handWritten.Select(target => target.Root).ToList());

    // The same last steps for both parts, in the order they always ran.
    internal static readonly TimeSpan LogWaitingTime = TimeSpan.FromDays(7);
    internal static CleanupTarget WithWaitingTime(CleanupTarget target)
    {
        // Prefetch keeps its 30 days: those files make programs start faster, so only stale ones are offered.
        if (target.Kind == CleanupKind.Cache && target.Category != "Prefetch") return target.MinimumAge > TimeSpan.Zero ? target with { MinimumAge = TimeSpan.Zero } : target;
        bool log = target.Group.EndsWith(" logs", StringComparison.OrdinalIgnoreCase) || target.Category is "AppLogs" or "SystemLogs" or "BrowserLogs"
            || (target.Pattern ?? "").Split(';').Any(part => part.Equals("*.log", StringComparison.OrdinalIgnoreCase) || part.Equals("*.etl", StringComparison.OrdinalIgnoreCase));
        return log && target.MinimumAge > LogWaitingTime ? target with { MinimumAge = LogWaitingTime } : target;
    }

    private static List<CleanupTarget> Finish(List<CleanupTarget> list, Action<string>? rejected)
    {
        // Waiting times (owner's pick, December 15, 2026, "Shorter waiting times"): a cache is offered at any age (it is rebuilt by its program; a cache in use
        // is still skipped by its process and lock-file checks and the exclusive-handle delete), and a log once it is 7 days old at most.
        for (int index = 0; index < list.Count; index++) list[index] = WithWaitingTime(list[index]);
        // Roots are written in their long form (0.9 audit): TEMP is often an 8.3 short name (C:\Users\LONGUS~1\...), and a file's real path as Windows reports it
        // at delete time is always the long one, so a short root made every delete fail the "file location changed" check. The root guard below also compares long forms.
        for (int index = 0; index < list.Count; index++)
        {
            string longRoot = LongPath(list[index].Root);
            if (!string.Equals(longRoot, list[index].Root, StringComparison.Ordinal)) list[index] = list[index] with { Root = longRoot };
        }
        // Administrator mode, different account: when Hush runs as an administrator who is not the signed-in person (a standard user typed an admin's
        // password), every "user" folder above is the administrator's profile, not the person's. Those locations are left out; system locations stay.
        if (UserLocationsSkipped)
        {
            string profile = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            list.RemoveAll(target => { try { return UnderRoot(Path.GetFullPath(target.Root), profile); } catch (ArgumentException) { return true; } });
        }
        // Last line of defense (0.9 audit): a location whose path comes from the environment (the temp folder follows the TEMP/TMP variables, which
        // a person or a tool can point anywhere) must never turn Documents, the Desktop, a drive root or another protected folder into a cleanup target.
        var rules = CurrentRootRules();
        list.RemoveAll(target =>
        {
            if (IsAcceptableRoot(target, rules, out string reason)) return false;
            rejected?.Invoke($"Left out a cleanup location because it {reason}: {target.Group} ({target.Root})");
            return true;
        });
        return list;
    }

    // The folders a cleanup location may never be, contain or (for the first group) lie inside. Injectable so tests need no real folders.
    // Sealed (Phase 5): folders the person's own folders may not lie inside (Windows, Program Files, Hush's own data); Hush's own locations ignore it.
    internal sealed record RootRules(IReadOnlyList<string> Personal, IReadOnlyList<string> Containers, IReadOnlyList<string>? Sealed = null);

    internal static RootRules CurrentRootRules()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var personal = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments),
            profile.Length > 0 ? Path.Combine(profile, "Downloads") : "",
            Environment.GetEnvironmentVariable("OneDrive") ?? "", Environment.GetEnvironmentVariable("OneDriveConsumer") ?? "", Environment.GetEnvironmentVariable("OneDriveCommercial") ?? ""
        };
        var containers = new List<string>
        {
            profile, profile.Length > 0 ? (Path.GetDirectoryName(Normalizable(profile)) ?? "") : "",
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), Environment.GetFolderPath(Environment.SpecialFolder.Windows)
        };
        var sealedFolders = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), DataDirectory
        };
        return new(personal, containers, sealedFolders);
    }

    private static string Normalizable(string path) => Path.TrimEndingDirectorySeparator(path);

    // A location is accepted unless it is a drive root, lies inside a personal-data folder, or equals/contains a personal or protected folder.
    // Narrow locations (one file pattern, not recursive: the Desktop's *.lnk, the Windows folder's MEMORY.DMP) only need to be no drive root.
    internal static bool IsAcceptableRoot(CleanupTarget target, RootRules rules, out string reason)
    {
        reason = "";
        string root;
        try { root = Normalize(target.Root); }
        catch (ArgumentException) { reason = "has an invalid path"; return false; }
        if (root.Length < 4) { reason = "is a drive root"; return false; }
        if (!target.Recursive && target.Pattern != null) return true;
        static string? Full(string path) { try { return string.IsNullOrWhiteSpace(path) ? null : Normalize(path); } catch (ArgumentException) { return null; } }
        static bool Within(string path, string folder) => path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        foreach (string personal in rules.Personal.Select(Full).OfType<string>())
        {
            if (Within(root, personal)) { reason = "is or lies inside a personal folder"; return false; }
            if (Within(personal, root)) { reason = "contains a personal folder"; return false; }
        }
        foreach (string container in rules.Containers.Select(Full).OfType<string>())
            if (Within(container, root)) { reason = "is or contains a protected system or profile folder"; return false; }
        return true;
    }

    private readonly record struct Raw(string? Name, long Length, long Modified, long Created, bool IsDirectory);

    private static bool Matches(string[]? patterns, ReadOnlySpan<char> name)
    {
        if (patterns == null) return true;
        foreach (string pattern in patterns)
            if (FileSystemName.MatchesSimpleExpression(pattern, name)) return true;
        return false;
    }

    private static string[]? Patterns(string? pattern) => pattern?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Normalize(string root) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    // The long form of a path that contains 8.3 short names ("PROGRA~1"); anything else, or a path that does not exist, comes back unchanged.
    internal static string LongPath(string path)
    {
        try
        {
            if (path.IndexOf('~', StringComparison.Ordinal) < 0) return path;
            var buffer = new char[32768];
            uint length = Native.GetLongPathName(path, buffer, (uint)buffer.Length);
            return length > 0 && length < buffer.Length ? new string(buffer, 0, (int)length) : path;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ArgumentException) { return path; }
    }

    // Where two targets overlap, the most specific one owns the files: an outer target never enters the root of an inner one, and targets
    // with the same root share one "already counted" set. Nothing is remembered for targets that overlap nothing, so a scan of millions
    // of files holds no per-path set.
    private static (HashSet<string>?[] Skip, HashSet<string>?[] Seen) PlanOverlaps(IReadOnlyList<CleanupTarget> list)
    {
        var skip = new HashSet<string>?[list.Count];
        var seen = new HashSet<string>?[list.Count];
        string?[] roots = new string?[list.Count];
        for (int i = 0; i < list.Count; i++) { try { roots[i] = Normalize(list[i].Root); } catch (ArgumentException) { } }
        var shared = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < list.Count; i++)
        {
            if (roots[i] == null) continue;
            for (int j = 0; j < list.Count; j++)
            {
                if (i == j || roots[j] == null) continue;
                if (string.Equals(roots[i], roots[j], StringComparison.OrdinalIgnoreCase))
                { if (!shared.TryGetValue(roots[i]!, out var set)) shared[roots[i]!] = set = new(StringComparer.OrdinalIgnoreCase); seen[i] = set; }
                else if (roots[j]!.StartsWith(roots[i] + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    (skip[i] ??= new(StringComparer.OrdinalIgnoreCase)).Add(roots[j]!);
            }
        }
        return (skip, seen);
    }

    // One location's results. A location runs on a worker so that one call that never returns (a stuck network path, a security product holding a
    // file open, a dead drive) cannot freeze the scan: the coordinator watches the heartbeat and abandons the location. A run ends either Done (its
    // results are merged) or Abandoned (they never are); both are decided under the pool's lock, so it is never both.
    private sealed class TargetRun(int index, ScanJob job, int position)
    {
        internal readonly int Index = index;
        internal readonly ScanJob Job = job;
        internal readonly int Position = position;
        internal readonly long Started = Environment.TickCount64;
        internal readonly Stopwatch Clock = Stopwatch.StartNew();
        internal readonly List<CleanupItem> Items = [];
        internal int Examined, Inaccessible, Protected, Seen;
        internal long Files, Bytes;
        internal bool Busy, Done;
        internal volatile bool Abandoned;
        private long heartbeat = Environment.TickCount64;
        internal void Beat() => Volatile.Write(ref heartbeat, Environment.TickCount64);
        internal long LastBeat => Volatile.Read(ref heartbeat);
    }

    // Locations that share a duplicate guard (same root, see PlanOverlaps) form one job and are scanned in their original order by one worker, so
    // which of them owns a file is the same as when everything ran one after another. Position is where a job continues after an abandoned location.
    private sealed record ScanJob(int[] Indices, int Position);

    // Workers that scan locations at the same time (Phase 2): half the logical processors, 2 to 4 (2 on a 4-thread i3). One on a hard disk (a drive with a
    // seek penalty, where reading two folders at once is slower than one after another) and in low-resource scans (Smart Boost, Quick Boost). Tests may set it.
    internal static int? ScanWorkersForTests;
    private static readonly Lazy<bool> systemDriveSeeks = new(() => SeekPenalty(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
    private static int ScanWorkers(ScanOptions options) =>
        ScanWorkersForTests ?? (options.Background || systemDriveSeeks.Value ? 1 : Math.Clamp(Environment.ProcessorCount / 2, 2, 4));

    // True when the drive holding this folder reports a seek penalty (a spinning disk), or when Windows cannot say (then the scan stays one at a time).
    internal static bool SeekPenalty(string folder)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(folder));
            if (root is not { Length: >= 2 } || root[1] != ':') return true;
            using SafeFileHandle volume = Native.CreateFile(@"\\.\" + root[..2], 0, 3 /* read | write sharing */, IntPtr.Zero, 3 /* open existing */, 0, IntPtr.Zero);
            if (volume.IsInvalid) return true;
            var query = new Native.StoragePropertyQuery { PropertyId = 7 /* StorageDeviceSeekPenaltyProperty */, QueryType = 0 /* standard */ };
            if (!Native.DeviceIoControl(volume, 0x002D1400 /* IOCTL_STORAGE_QUERY_PROPERTY */, ref query, Marshal.SizeOf<Native.StoragePropertyQuery>(),
                    out Native.SeekPenaltyDescriptor answer, Marshal.SizeOf<Native.SeekPenaltyDescriptor>(), out _, IntPtr.Zero)) return true;
            return answer.IncursSeekPenalty != 0;
        }
        catch (Exception ex) when (IsFileError(ex) || ex is DllNotFoundException or EntryPointNotFoundException) { return true; }
    }

    // How many discovered locations the last scan had: the progress estimate while discovery is still running (progress is never allowed to go back, so a
    // poor estimate only makes the gauge pause for a moment).
    private static int lastDiscoveredCount;

    internal ScanResult Scan(IProgress<ScanProgress>? progress, CancellationToken token, ScanOptions? options = null)
    {
        options ??= new();
        var keep = options.Keep ?? Keep;
        options = options with { Keep = keep };
        var own = OwnTargets();
        using var background = options.Background ? LowResourceMode.BackgroundScope() : null;
        var scanClock = Stopwatch.StartNew();
        progress?.Report(new("Preparing scan", 0, 0, 0, 0));
        bool countOnly = options.CountOnly;
        bool extras = !countOnly && options.Include == null;
        // The three extra steps ask Windows itself (registry, shell, Windows' driver and installer lists). Since Phase 2 they start first and run beside
        // the file locations; each is still guarded, so a stuck answer cannot hold the scan forever, and what it found is added only if it finished in time.
        var steps = new List<ScanStep>();
        if (extras && !token.IsCancellationRequested)
        {
            if (includeRegistry) steps.Add(ScanStep.Start("App registry leftovers", options.StepTimeoutMilliseconds, options.Background, list => { ScanRegistry(list, token); Traces.Scan(list, token); }));
            if (recycleBin != null) steps.Add(ScanStep.Start("Recycle Bin", options.StepTimeoutMilliseconds, options.Background, ScanRecycleBin));
            if (systemTools != null) steps.Add(ScanStep.Start("Windows cleanup tools", options.StepTimeoutMilliseconds * 3, options.Background, list => ScanSystemTools(list, token)));
            if (RemovedPrograms != null) steps.Add(ScanStep.Start("Removed programs", options.StepTimeoutMilliseconds * 3, options.Background, list => ScanRemovedPrograms(list, token)));
        }
        // A normal scan leaves out the Settings-only categories (browser history and cookies); they are scanned only when Settings asks for them.
        // The keep-list (Phase 5) leaves out a whole location when its category is kept or its root is (inside) a kept folder.
        List<CleanupTarget> Pick(IEnumerable<CleanupTarget> source) => (options.Include == null
            ? source.Where(target => !ReviewCategory.SettingsOnly.Contains(target.Category ?? ""))
            : source.Where(options.Include)).Where(target => keep.IsEmpty || !keep.KeepsTarget(target)).ToList();
        List<CleanupTarget> first;
        Task<List<CleanupTarget>>? later = null;
        if (staged != null)
        {
            first = Pick(staged.HandWritten.Concat(own));
            Timed?.Invoke("Hand-written list ready (at)", null, scanClock.Elapsed.TotalMilliseconds);
            var stagedTargets = staged;
            later = Task.Factory.StartNew(() =>
            {
                var discovered = Pick(stagedTargets.Discovered);
                Timed?.Invoke("Discovered list ready (at)", null, scanClock.Elapsed.TotalMilliseconds);
                return discovered;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        else first = Pick(targets.Concat(own));
        // One list of running programs for the whole scan (Phase 2), taken the first time a location names a program (a list the engine read less than half a
        // second ago is used as it is, as before). The clean asks again before it deletes anything.
        var running = new Lazy<HashSet<string>?>(() => processes.Current(500), LazyThreadSafetyMode.ExecutionAndPublication);
        int estimate = later == null ? 0 : lastDiscoveredCount > 0 ? lastDiscoveredCount : Math.Max(first.Count, 1); // first scan: about as many as hand-written
        var pool = new ScanPool(this, options, token, progress, running, steps.Count, estimate);
        pool.Add(first, last: later == null);
        int discoveredCount = pool.Run(later);
        if (later != null && discoveredCount >= 0) lastDiscoveredCount = discoveredCount;

        List<CleanupItem> found = [];
        int inaccessible = 0, busy = 0, examined = 0, stalled = pool.Stalled, protectedFiles = 0;
        long fileCount = 0, bytes = 0;
        // Merged in the original location order, so the list is the same one a one-at-a-time scan returned.
        foreach (var run in pool.Runs)
        {
            if (run is not { Done: true }) continue;
            found.AddRange(run.Items); examined += run.Examined; inaccessible += run.Inaccessible; protectedFiles += run.Protected; fileCount += run.Files; bytes += run.Bytes;
            if (run.Busy) busy++;
        }
        for (int index = 0; index < steps.Count && !token.IsCancellationRequested; index++)
        {
            var step = steps[index];
            if (!step.IsCompleted) pool.ReportStep(step.Name, examined, found.Count, bytes);
            if (!step.Collect(token, found, LogScanIssue)) stalled++;
            else if (!token.IsCancellationRequested) Timed?.Invoke(step.Name, null, step.Elapsed);
            pool.StepDone();
        }
        // A removed program's folder that is or holds or sits inside one of this scan's locations is left to that location's own rows (both in one clean
        // would remove the same files twice); it stays in Tools > Programs > Removed programs.
        if (found.Any(IsLeftover))
        {
            var roots = first.Concat(later is { IsCompletedSuccessfully: true } ? later.Result : []).Select(target => Normalize(target.Root)).ToList();
            found.RemoveAll(item => IsLeftover(item) && Path.IsPathFullyQualified(item.Path) && roots.Any(root => string.Equals(Normalize(item.Path), root, StringComparison.OrdinalIgnoreCase)
                || UnderRoot(Normalize(item.Path), root) || UnderRoot(root, Normalize(item.Path))));
        }
        // The Windows steps (registry, Recycle Bin, tools, removed programs) know nothing of the keep-list; their kept items are dropped here.
        if (!keep.IsEmpty) found.RemoveAll(item => item.Kind is CleanupKind.Registry or CleanupKind.RecycleBin or CleanupKind.SystemTool && keep.Skips(item));
        if (!token.IsCancellationRequested) progress?.Report(new("Complete", examined, found.Count, bytes, 1,
            RegistryEntries: found.Count(item => item.Kind is CleanupKind.Registry or CleanupKind.RecycleBin or CleanupKind.SystemTool)));
        return new(found.OrderByDescending(x => x.Bytes).ToList(), inaccessible, busy, token.IsCancellationRequested, fileCount, bytes, stalled, protectedFiles);
    }

    // One extra step on its own thread with a time limit, started at the beginning of the scan. Whatever it found is added only if it finished in time.
    private sealed class ScanStep
    {
        internal readonly string Name;
        private readonly int timeoutMilliseconds;
        private readonly Task task;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly List<CleanupItem> result = [];
        private double elapsed;
        private ScanStep(string name, int timeoutMilliseconds, bool background, Action<List<CleanupItem>> step)
        {
            Name = name;
            this.timeoutMilliseconds = timeoutMilliseconds;
            task = Task.Factory.StartNew(() =>
            {
                using var scope = background ? LowResourceMode.BackgroundScope() : null; // low-resource scans stay at background priority here too
                try { step(result); }
                finally { elapsed = clock.Elapsed.TotalMilliseconds; }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        internal static ScanStep Start(string name, int timeoutMilliseconds, bool background, Action<List<CleanupItem>> step) => new(name, timeoutMilliseconds, background, step);
        internal bool IsCompleted => task.IsCompleted;
        internal double Elapsed => elapsed; // the step's own running time (read after Collect)

        // True when it finished in time (its findings are added) or the scan was stopped; false when it did not answer within its limit.
        internal bool Collect(CancellationToken token, List<CleanupItem> found, Action<string> log)
        {
            try
            {
                while (!task.Wait(150))
                {
                    if (token.IsCancellationRequested) return true;
                    if (timeoutMilliseconds > 0 && clock.ElapsedMilliseconds > timeoutMilliseconds)
                    { log($"Skipped a Windows step that did not answer in time: {Name}"); return false; }
                }
            }
            catch (AggregateException failure) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure.InnerException ?? failure).Throw(); }
            found.AddRange(result);
            return true;
        }
    }

    // Phase 2 (December 4, 2026): the file locations of one scan, scanned by a few long-lived workers instead of one new thread per location, one after
    // another. Kept exactly from the one-at-a-time scan: every location runs on a worker that the coordinator (the thread that called Scan) watches through
    // its heartbeat and abandons after StallMilliseconds of silence (a replacement worker takes over the rest of the queue); a location's results are
    // merged only when it finished; an abandoned worker never touches shared state again (it leaves as soon as it returns); Stop gives the running
    // locations 1.5 s to hand back what they have, then leaves them behind; progress never moves backward.
    private sealed class ScanPool
    {
        private readonly CleanupEngine engine;
        private readonly ScanOptions options;
        private readonly CancellationToken token;
        private readonly IProgress<ScanProgress>? progress;
        private readonly Lazy<HashSet<string>?> running;
        // One enumeration pass per directory returns size, times and attributes, so no file is stat'ed twice.
        // Reparse points and system files are never returned; hidden files are (the default would skip them).
        private readonly EnumerationOptions enumeration = new() { RecurseSubdirectories = false, IgnoreInaccessible = false, ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
        private readonly object gate = new();
        private readonly List<CleanupTarget> targets = [];
        private readonly List<HashSet<string>?> skipSets = [], seenSets = [];
        private readonly List<TargetRun?> runs = [];
        private readonly LinkedList<ScanJob> queue = new();
        private readonly List<TargetRun> inFlight = [];
        private readonly int stepStages, maxWorkers;
        // activeJobs: jobs a worker has taken and not finished (counted in the same lock as the queue, so "queue empty" never hides a job in hand).
        private int estimatedLater, doneStages, liveWorkers, activeJobs, finishedExamined, finishedFound;
        private long finishedBytes;
        private bool moreComing, closed;
        private Exception? failure;
        private double lastFraction;
        private int lastExamined, lastFound;
        private long lastBytes;
        private string? stepLabel;
        private string lastLabel = "Preparing scan"; // kept while no location happens to be running (between two of them)
        internal int Stalled;

        internal ScanPool(CleanupEngine engine, ScanOptions options, CancellationToken token, IProgress<ScanProgress>? progress, Lazy<HashSet<string>?> running,
            int stepStages, int estimatedLater)
        {
            this.engine = engine; this.options = options; this.token = token; this.progress = progress; this.running = running;
            this.stepStages = stepStages; this.estimatedLater = estimatedLater;
            moreComing = estimatedLater > 0;
            maxWorkers = ScanWorkers(options);
        }

        // Every location's run, in the original order (null where a location never finished).
        internal IReadOnlyList<TargetRun?> Runs => runs;

        // Adds locations (the hand-written ones, later the discovered ones) and queues their jobs. Overlaps are planned within the added part; a discovered
        // location that overlaps one already added is left out with a note (app discovery never adds such a location, so this should never happen).
        internal void Add(List<CleanupTarget> part, bool last)
        {
            lock (gate)
            {
                if (targets.Count > 0 && part.Count > 0)
                {
                    var known = targets.Select(Root).OfType<string>().ToList();
                    part = part.Where(target =>
                    {
                        string? root = Root(target);
                        if (root == null || !known.Any(other => Within(root, other) || Within(other, root))) return true;
                        engine.LogScanIssue($"Left out a discovered location that overlaps a hand-written one: {target.Group} ({target.Root})");
                        return false;
                    }).ToList();
                }
                int offset = targets.Count;
                var (skip, seen) = PlanOverlaps(part);
                var shared = new Dictionary<HashSet<string>, List<int>>(ReferenceEqualityComparer.Instance);
                var jobs = new List<List<int>>();
                for (int i = 0; i < part.Count; i++)
                {
                    targets.Add(part[i]); skipSets.Add(skip[i]); seenSets.Add(seen[i]); runs.Add(null);
                    if (seen[i] == null) jobs.Add([offset + i]);
                    else if (shared.TryGetValue(seen[i]!, out var group)) group.Add(offset + i);
                    else { shared[seen[i]!] = group = [offset + i]; jobs.Add(group); }
                }
                foreach (var job in jobs) queue.AddLast(new ScanJob([.. job], 0));
                if (last) { moreComing = false; estimatedLater = 0; }
                Monitor.PulseAll(gate);
            }
        }

        private static string? Root(CleanupTarget target) { try { return Normalize(target.Root); } catch (ArgumentException) { return null; } }
        private static bool Within(string path, string folder) =>
            path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        // Runs until every location finished, was abandoned or the scan was stopped. Returns how many discovered locations were added (-1: none were).
        internal int Run(Task<List<CleanupTarget>>? later)
        {
            using var wake = token.Register(() => { lock (gate) Monitor.PulseAll(gate); });
            later?.ContinueWith(_ => { lock (gate) Monitor.PulseAll(gate); }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            int discovered = -1;
            var notes = new List<string>();
            lock (gate) for (int count = 0; count < maxWorkers; count++) StartWorker();
            while (true)
            {
                lock (gate)
                {
                    if (failure != null || token.IsCancellationRequested) break;
                    if (options.StallMilliseconds > 0)
                    {
                        long now = Environment.TickCount64;
                        foreach (var run in inFlight.ToList())
                            if (now - run.LastBeat > options.StallMilliseconds)
                            {
                                Abandon(run, stalled: true);
                                notes.Add($"Skipped a location that stopped responding for {options.StallMilliseconds / 1000.0:0.#} s: {targets[run.Index].Group} ({targets[run.Index].Root})");
                            }
                    }
                    if (later is { IsCompleted: true })
                    {
                        if (later.IsFaulted) { failure = later.Exception!.InnerException ?? later.Exception; break; }
                        var part = later.Result;
                        later = null;
                        Add(part, last: true); // the lock is held already (it can be taken again by the same thread)
                        discovered = part.Count;
                        if (liveWorkers < maxWorkers && queue.Count > 0) StartWorker();
                    }
                    if (later == null && queue.Count == 0 && activeJobs == 0) break;
                    if (liveWorkers == 0 && queue.Count > 0) StartWorker(); // every worker left (abandoned): someone must take the rest
                    if (notes.Count == 0) Monitor.Wait(gate, 150);
                }
                foreach (string note in notes) engine.LogScanIssue(note);
                notes.Clear();
            }
            foreach (string note in notes) engine.LogScanIssue(note);
            lock (gate)
            {
                closed = true;
                Monitor.PulseAll(gate); // idle workers leave; busy ones finish only the location they are in
                if (token.IsCancellationRequested && failure == null)
                {
                    // Stop answers at once: give the running locations a moment to hand back what they have, then leave them behind.
                    long deadline = Environment.TickCount64 + 1500;
                    while (inFlight.Count > 0 && failure == null)
                    {
                        long left = deadline - Environment.TickCount64;
                        if (left <= 0) break;
                        Monitor.Wait(gate, (int)left);
                    }
                }
                foreach (var run in inFlight.ToList()) Abandon(run, stalled: false); // after a stop or a failure; empty after a normal finish
            }
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            return discovered;
        }

        // Under the lock. The run's results are never merged; its worker leaves when (if ever) it returns, and a replacement takes the rest of its job.
        private void Abandon(TargetRun run, bool stalled)
        {
            var seen = seenSets[run.Index];
            if (seen != null) lock (seen) run.Abandoned = true; // after this the old worker can never add to the set the rest of its job shares
            else run.Abandoned = true;
            inFlight.Remove(run);
            doneStages++; liveWorkers--; activeJobs--; // its worker leaves; the rest of its job goes back to the queue
            if (stalled) Stalled++;
            engine.Timed?.Invoke(targets[run.Index].Group, targets[run.Index], run.Clock.Elapsed.TotalMilliseconds);
            if (closed || token.IsCancellationRequested) return;
            if (run.Position + 1 < run.Job.Indices.Length) queue.AddFirst(run.Job with { Position = run.Position + 1 });
            if (queue.Count > 0 || moreComing) StartWorker();
        }

        private void StartWorker()
        {
            liveWorkers++;
            new Thread(Work) { IsBackground = true, Name = "Hush scan worker" }.Start();
        }

        private void Work()
        {
            using var scope = options.Background ? LowResourceMode.BackgroundScope() : null;
            while (true)
            {
                ScanJob job;
                lock (gate)
                {
                    while (queue.Count == 0 && moreComing && !closed && failure == null && !token.IsCancellationRequested) Monitor.Wait(gate);
                    if (queue.Count == 0 || closed || failure != null || token.IsCancellationRequested) { liveWorkers--; Monitor.PulseAll(gate); return; }
                    job = queue.First!.Value;
                    queue.RemoveFirst();
                    activeJobs++;
                }
                for (int position = job.Position; position < job.Indices.Length; position++)
                {
                    int index = job.Indices[position];
                    var run = new TargetRun(index, job, position);
                    CleanupTarget target;
                    HashSet<string>? skip, seen;
                    lock (gate)
                    {
                        if (closed || failure != null || token.IsCancellationRequested) { liveWorkers--; activeJobs--; Monitor.PulseAll(gate); return; }
                        target = targets[index]; skip = skipSets[index]; seen = seenSets[index];
                        inFlight.Add(run);
                    }
                    Report(run);
                    try { engine.ScanTarget(target, skip, seen, options, enumeration, running, token, run, Report); }
                    catch (Exception ex)
                    {
                        lock (gate)
                        {
                            if (run.Abandoned) return; // already left behind; nothing it throws matters now
                            failure ??= ex; inFlight.Remove(run); liveWorkers--; activeJobs--;
                            Monitor.PulseAll(gate);
                        }
                        return;
                    }
                    lock (gate)
                    {
                        if (run.Abandoned) return; // replaced: never touch anything again
                        run.Done = true;
                        inFlight.Remove(run);
                        runs[index] = run;
                        doneStages++;
                        finishedExamined += run.Examined; finishedFound += run.Items.Count; finishedBytes += run.Bytes;
                        Monitor.PulseAll(gate);
                    }
                    if (!token.IsCancellationRequested) Report(null);
                    engine.Timed?.Invoke(target.Group, target, run.Clock.Elapsed.TotalMilliseconds);
                    // A location that finished but took long is noted, so "why did it sit at one percentage?" can be answered from the log.
                    if (run.Clock.ElapsedMilliseconds >= options.SlowNoteMilliseconds)
                        engine.LogScanIssue($"Slow location: {target.Group} ({target.Root}) took {run.Clock.Elapsed.TotalSeconds:0.#} s and looked at {run.Examined:N0} entries ({run.Files:N0} listed)");
                }
                lock (gate) { activeJobs--; Monitor.PulseAll(gate); }
            }
        }

        // One report for the whole scan: finished locations plus what the running ones have found so far. Each running location's share of the gauge fills
        // on a saturating curve (discovery has no known total). The name shown is the location that has been running longest, so a slow one is named
        // even while others start and finish beside it. Numbers never go backward (a location that was left behind can take its partial counts with it).
        private void Report(TargetRun? from)
        {
            if (progress == null) return;
            lock (gate)
            {
                if (from != null && from.Abandoned) return; // a location that was given up on must not push stale counts or names into the UI
                double partial = 0;
                int examined = finishedExamined, found = finishedFound;
                long bytes = finishedBytes;
                TargetRun? oldest = null;
                foreach (var run in inFlight)
                {
                    partial += run.Seen / (run.Seen + 4000.0);
                    examined += run.Examined; found += run.Items.Count; bytes += run.Bytes;
                    if (oldest == null || run.Started < oldest.Started) oldest = run;
                }
                int total = Math.Max(1, targets.Count + (moreComing ? estimatedLater : 0) + stepStages);
                lastFraction = Math.Max(lastFraction, Math.Min(1, (doneStages + partial) / total));
                lastExamined = Math.Max(lastExamined, examined); lastFound = Math.Max(lastFound, found); lastBytes = Math.Max(lastBytes, bytes);
                string label = lastLabel = stepLabel ?? (oldest != null ? "Discovering " + targets[oldest.Index].Group.ToLowerInvariant() : lastLabel);
                progress.Report(new(label, lastExamined, lastFound, lastBytes, lastFraction));
            }
        }

        // After the file locations: the scan now waits for an extra step that is still running (its name is shown) or collects one that is done.
        internal void ReportStep(string name, int examined, int found, long bytes)
        {
            if (progress == null || token.IsCancellationRequested) return;
            lock (gate)
            {
                stepLabel = name;
                int total = Math.Max(1, targets.Count + stepStages);
                lastFraction = Math.Max(lastFraction, Math.Min(1, (double)doneStages / total));
                progress.Report(new(name, Math.Max(lastExamined, examined), Math.Max(lastFound, found), Math.Max(lastBytes, bytes), lastFraction));
            }
        }

        internal void StepDone() { lock (gate) doneStages++; }
    }

    // A short local note, so "why did Hush skip that?" has an answer. Written under this engine's data directory. Never throws.
    private void LogScanIssue(string text) => LogIssue(dataDirectory, text);

    private static readonly object issueLog = new(); // the scan's workers may write at the same moment
    private static void LogIssue(string dataDirectory, string text)
    {
        try
        {
            string directory = Path.Combine(dataDirectory, "Logs");
            lock (issueLog)
            {
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, "scan-issues.log"), $"{DateTime.UtcNow:O}  {text}{Environment.NewLine}");
            }
        }
        catch { }
    }

    // The scan of one location. Runs on a worker; every counter it touches belongs to `run`, which the pool merges only if the location finished (or was
    // stopped cleanly). It calls run.Beat() with every entry so a location that is merely big is never mistaken for a stuck one.
    private void ScanTarget(CleanupTarget target, HashSet<string>? skipSet, HashSet<string>? seenSet, ScanOptions options, EnumerationOptions enumeration,
        Lazy<HashSet<string>?> running, CancellationToken token, TargetRun run, Action<TargetRun> report)
    {
        options.OnTargetStart?.Invoke(target);
        if (run.Abandoned) return;
        if (!Directory.Exists(target.Root) || !SafePath(target.Root, target.Root)) return;
        if (ProgramRunning(target, running) || AppOpen(target)) { run.Busy = true; return; }
        bool countOnly = options.CountOnly;
        string fullRoot = Path.GetFullPath(target.Root);
        string[]? patterns = Patterns(target.Pattern);
        long cutoff = (DateTime.UtcNow - target.MinimumAge).Ticks;
        string[]? excludedNames = target.ExcludeFolders;
        bool selected = SelectedByDefault(target);
        // The keep-list (Phase 5): kept folders inside this location are never entered and kept files never listed. A location without any pays nothing.
        HashSet<string>? keptFolders = null, keptFiles = null;
        if (options.Keep is { IsEmpty: false } keep)
        {
            if (keep.KeepsTarget(target)) return;
            (keptFolders, keptFiles) = keep.Under(fullRoot);
        }
        // Only locations that need the full path of every file (protected probe, shortcut check, duplicate guard, kept files) pay for building it.
        bool needPath = target.DeletableOnly || target.Kind == CleanupKind.Shortcut || seenSet != null || keptFiles != null;
        bool wantName = !countOnly || needPath;
        bool firstReported = false;
        var reportClock = Stopwatch.StartNew();
        void Report()
        {
            if (run.Abandoned) return; // a location that was given up on must not push stale counts or names into the UI
            report(run);
            reportClock.Restart();
        }
        Stack<string> pending = new();
        pending.Push(target.Root);
        while (pending.Count > 0 && !token.IsCancellationRequested && !run.Abandoned)
        {
            string directory = pending.Pop();
            run.Beat();
            if (!directory.StartsWith(Path.TrimEndingDirectorySeparator(target.Root), StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var entries = new FileSystemEnumerable<Raw>(directory,
                    (ref FileSystemEntry entry) => entry.IsDirectory
                        ? new Raw(entry.FileName.ToString(), 0, 0, 0, true)
                        : new Raw(wantName ? entry.FileName.ToString() : null, entry.Length, entry.LastWriteTimeUtc.UtcTicks, entry.CreationTimeUtc.UtcTicks, false), enumeration)
                {
                    ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                    {
                        run.Beat(); // also counts entries the pattern filters out, so a huge folder of other files still shows life
                        if (entry.IsDirectory)
                        {
                            if (!target.Recursive) return false;
                            if (excludedNames != null)
                                foreach (string excluded in excludedNames)
                                    if (entry.FileName.Equals(excluded, StringComparison.OrdinalIgnoreCase)) return false;
                            return true;
                        }
                        return Matches(patterns, entry.FileName) && entry.LastWriteTimeUtc.UtcTicks < cutoff && entry.CreationTimeUtc.UtcTicks < cutoff;
                    }
                };
                foreach (var raw in entries)
                {
                    if (token.IsCancellationRequested || run.Abandoned) break;
                    run.Examined++; run.Seen++;
                    if (raw.IsDirectory)
                    {
                        string sub = Path.Combine(directory, raw.Name!);
                        if ((skipSet == null || !skipSet.Contains(sub)) && (keptFolders == null || !keptFolders.Contains(sub))) pending.Push(sub);
                        continue;
                    }
                    try
                    {
                        string? full = null;
                        if (needPath)
                        {
                            full = Path.Combine(directory, raw.Name!);
                            if (keptFiles != null && keptFiles.Contains(full)) continue;
                            if (seenSet != null)
                            {
                                bool? added = AddSeen(seenSet, full, run);
                                if (added == null) break; // abandoned: it must never touch a set that later locations share
                                if (added == false) continue;
                            }
                            if (target.DeletableOnly)
                            {
                                run.Beat();
                                bool deletable = CanDelete(full);
                                run.Beat();
                                if (!deletable) { run.Protected++; continue; }
                            }
                        }
                        string? shortcutTarget = null, shortcutHash = null;
                        if (target.Kind == CleanupKind.Shortcut)
                        {
                            shortcutTarget = ShortcutProbe.MissingApplication(full!);
                            if (shortcutTarget == null) continue;
                            using var shortcut = new FileStream(full!, FileMode.Open, FileAccess.Read, FileShare.Read);
                            shortcutHash = Convert.ToHexString(SHA256.HashData(shortcut));
                        }
                        run.Files++; run.Bytes += raw.Length;
                        if (!countOnly)
                            run.Items.Add(new CleanupItem { Folder = directory, FileName = raw.Name, Root = fullRoot, Group = target.Group,
                                Kind = target.Kind, CategoryId = target.Category, Bytes = raw.Length, ModifiedTicks = raw.Modified,
                                CreatedTicks = raw.Created, ShortcutTarget = shortcutTarget, ShortcutHash = shortcutHash, Selected = selected });
                    }
                    catch (Exception ex) when (IsFileError(ex)) { run.Inaccessible++; }
                    // Report the first file of a location right away, then from inside a huge flat folder too, not only between folders.
                    if (!firstReported) { firstReported = true; Report(); }
                    else if ((run.Seen & 127) == 0 && reportClock.ElapsedMilliseconds >= options.ReportIntervalMs) Report();
                }
            }
            catch (Exception ex) when (IsFileError(ex)) { if (!target.DeletableOnly) run.Inaccessible++; }
            if (reportClock.ElapsedMilliseconds >= options.ReportIntervalMs) Report();
        }
    }

    // Adds a path to a duplicate guard that the rest of the location's job shares. Null when the location was abandoned (then the set is never touched:
    // Abandon sets the flag under the same lock). Kept out of the scan loop so the loop itself holds no lock block.
    private static bool? AddSeen(HashSet<string> seenSet, string path, TargetRun run)
    {
        lock (seenSet) return run.Abandoned ? null : seenSet.Add(path);
    }

    // Only the Safe category is selected by default; Review, Advanced and the Recycle Bin are always opt-in.
    private static bool SelectedByDefault(CleanupTarget target) =>
        target.Kind is not (CleanupKind.Registry or CleanupKind.RecycleBin or CleanupKind.SystemTool)
        && ReviewCategory.SafetyOf(ReviewCategory.CategoryFor(target.Kind, target.Group, target.Category)) == SafetyLevel.Safe;

    // Read-only supported query (SHQueryRecycleBin); nothing is changed by scanning.
    private void ScanRecycleBin(List<CleanupItem> found)
    {
        try
        {
            var info = recycleBin!.Query();
            if (info.Items <= 0) return;
            found.Add(new CleanupItem { Path = "Recycle Bin", Root = "Recycle Bin", Group = "Recycle Bin", Kind = CleanupKind.RecycleBin,
                CategoryId = "RecycleBin", Bytes = info.Bytes, ItemCount = info.Items,
                Detail = info.Items == 1 ? "1 deleted item on all drives" : $"{info.Items:N0} deleted items on all drives", Selected = false });
        }
        catch (Exception ex) when (IsFileError(ex) || ex is COMException) { }
    }

    // Read-only probe of the Windows tools that apply to this PC (Disk Cleanup, DISM, clipboard history). Always opt-in.
    internal static bool IsLeftover(CleanupItem item) => item.Kind == CleanupKind.SystemTool && item.ToolId == LeftoverToolId;

    // Only the Safe group (empty, or only caches and logs, nothing matches, untouched 30 days). Start menu folders are left to Broken shortcuts and
    // empty keys of this account to Empty program keys, which already offer them.
    private void ScanRemovedPrograms(List<CleanupItem> found, CancellationToken token)
    {
        var shortcutRoots = new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms }.Select(Environment.GetFolderPath).Where(path => path.Length > 0).ToList();
        foreach (var finding in RemovedPrograms!(token))
        {
            if (finding.Group != HuntGroup.Safe || finding.Item.Kind is LeftoverKind.File or LeftoverKind.RunValue) continue;
            if (finding.Item.Kind == LeftoverKind.Folder && shortcutRoots.Any(root => LeftoverPlaces.IsInside(finding.Item.Path, root))) continue;
            if (finding.Item.Kind == LeftoverKind.RegistryKey && finding.Item.Path.StartsWith(@"HKCU\Software\", StringComparison.OrdinalIgnoreCase)
                && finding.Item.Path.Count(c => c == '\\') == 2 && finding.Inside == "Empty") continue;
            bool locked = finding.Item.NeedsAdministrator && !Elevated;
            found.Add(new CleanupItem
            {
                Path = finding.Item.Path, Root = LeftoverRoot, Group = finding.Program, Kind = CleanupKind.SystemTool, CategoryId = LeftoverCategory,
                Bytes = finding.Item.Bytes, ItemCount = 1, ToolId = LeftoverToolId, Selected = false, Locked = locked,
                Detail = finding.Inside + " · " + finding.Item.Why + (locked ? " · needs administrator mode" : ""),
            });
        }
    }

    private void ScanSystemTools(List<CleanupItem> found, CancellationToken token)
    {
        try
        {
            foreach (var offer in systemTools!.Probe(token))
                found.Add(new CleanupItem { Path = offer.Title, Root = "Windows tool", Group = offer.Title, Kind = CleanupKind.SystemTool, CategoryId = offer.CategoryId,
                    Bytes = offer.Bytes, ItemCount = offer.ItemCount, ToolId = offer.ToolId, Detail = offer.Detail, Selected = offer.SelectedByDefault });
        }
        catch (Exception ex) when (IsFileError(ex) || ex is COMException or InvalidOperationException) { }
    }

    // Delete and read-attributes only, never read-data: opening a file for reading makes antivirus software scan it first (Microsoft Defender scans
    // on open), so every delete and every deletable-only probe paid for a scan of a file that is about to go (owner report, November 14, 2026:
    // "files are slowly getting deleted"). Shortcuts add read-data because their content is hashed. Share mode 0 keeps the open exclusive either way.
    internal const uint DeleteAccess = 0x00010080, ShortcutAccess = 0x80010080;

    // True when this user could open the file exclusively for deletion right now (the same open the delete uses).
    private static bool CanDelete(string path)
    {
        using SafeFileHandle handle = Native.CreateFile(path, DeleteAccess, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        return !handle.IsInvalid;
    }

    // Free bytes on every fixed drive, as Windows reports them. Measured before and after a clean to show what the disk really gained.
    internal static long FreeSpace()
    {
        long total = 0;
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
                if (drive.DriveType == DriveType.Fixed && drive.IsReady) total += drive.AvailableFreeSpace;
        }
        catch (Exception ex) when (IsFileError(ex)) { }
        return total;
    }

    private const string NotProcessed = "Not processed (stopped)";
    // Workers that delete files at the same time: half the logical processors (2 on a 4-thread i3), at most 4. Tests may set it.
    internal static int CleanWorkers = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
    // Asked once per process, not once per file that could not be opened.
    private static readonly Lazy<bool> elevated = new(WindowsSystemTools.IsElevated);
    private static bool Elevated => elevated.Value;

    private sealed class AuditLog(StreamWriter writer)
    {
        // A line holds the time, the path and a status. Intent lines are written, then flushed, before a batch is touched.
        // Phase 5 (3-4): an outcome line also names the item's review category, so Tools > Cleaning History can say what kind of item was freed
        // (older logs have no category; the history shows those as "Other").
        public void Write(string path, string status, long bytes = -1, string? category = null) =>
            writer.WriteLine($"{{\"utc\":\"{DateTime.UtcNow:O}\",\"path\":{JsonSerializer.Serialize(path)},\"status\":{JsonSerializer.Serialize(status)}{(bytes >= 0 ? $",\"bytes\":{bytes}" : "")}{(category != null ? $",\"category\":{JsonSerializer.Serialize(category)}" : "")}}}");
        public void Flush() => writer.Flush();
    }

    // note: a plain sentence for the "still working" state while one of Windows' own tools runs (they can take many minutes).
    internal CleanupResult Clean(IReadOnlyList<CleanupItem> items, IProgress<int>? progress, CancellationToken token, IProgress<string>? note = null)
    {
        // Open the audit log first: if it cannot be created, nothing is deleted.
        string logs = Path.Combine(dataDirectory, "Logs");
        Directory.CreateDirectory(logs);
        if (!SafePath(logs, dataDirectory)) throw new IOException("The Hush log directory must not be a link.");
        string logPath = Path.Combine(logs, $"cleanup-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.jsonl");
        using var stream = new FileStream(logPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1 << 16);
        var audit = new AuditLog(writer);
        long freeBefore = FreeSpace();
        int deleted = 0, skipped = 0;
        long bytes = 0;
        var reasons = new Dictionary<string, int>();
        var reportClock = Stopwatch.StartNew();
        var gate = new object(); // guards the audit log, the counters, the reasons and the progress clock
        string? registryBlock = null;
        if (BeforeRegistryChanges != null && items.Any(item => item.Kind == CleanupKind.Registry))
        {
            try { registryBlock = BeforeRegistryChanges(); }
            catch (Exception ex) when (IsFileError(ex) || ex is InvalidOperationException) { registryBlock = ex.Message; }
        }
        void Record(CleanupItem item, string outcome, string? reason)
        {
            item.Outcome = outcome;
            lock (gate)
            {
                if (reason == null) { deleted++; bytes += item.Bytes; }
                else { skipped++; reasons[reason] = reasons.GetValueOrDefault(reason) + 1; }
                audit.Write(item.Path, outcome, item.Bytes, ReviewCategory.CategoryFor(item));
                // Progress reaches the UI thread a few times a second, not once per file.
                if (deleted + skipped == 1 || reportClock.ElapsedMilliseconds >= 50) { progress?.Report(deleted + skipped); reportClock.Restart(); }
            }
        }
        void Process(List<CleanupItem> list, int from, int to, CleanContext context, char[] pathBuffer)
        {
            // Persist intent for the whole batch before any of it is performed (one flush per batch, not per file).
            lock (gate) { for (int index = from; index < to; index++) audit.Write(list[index].Path, "requested"); audit.Flush(); }
            for (int index = from; index < to; index++)
            {
                var item = list[index];
                if (token.IsCancellationRequested) break; // the rest is written as "not processed" below
                try
                {
                    if (item.Kind == CleanupKind.Registry)
                    {
                        if (registryBlock != null) throw new IOException("Left alone: the full registry backup before cleaning could not be made (" + registryBlock + ")");
                        DeleteRegistry(item);
                    }
                    else if (item.Kind == CleanupKind.RecycleBin) EmptyRecycleBin(item);
                    else if (item.Kind == CleanupKind.SystemTool) RunSystemTool(item, token, note);
                    else DeleteFile(item, item.Path, pathBuffer, context);
                    Record(item, "Deleted", null);
                }
                catch (Exception ex) when (IsFileError(ex) || ex is InvalidOperationException or System.Security.SecurityException or COMException or OperationCanceledException)
                {
                    Record(item, "Skipped: " + ex.Message, ex.Message);
                }
            }
            lock (gate) audit.Flush();
        }
        const int batchSize = 64;
        static bool Ordered(CleanupItem item) => item.Kind is CleanupKind.Registry or CleanupKind.RecycleBin or CleanupKind.SystemTool;
        // Registry entries, the Recycle Bin and Windows tools run one after another, in order, on this thread (each has its own backup or re-check).
        foreach (var item in items) if (item.Outcome.Length > 0) item.Outcome = ""; // an item skipped by an earlier clean starts fresh
        // Phase 5: the keep-list as it is now (it may have grown since the scan) and the person's own folders, checked again, are this clean's rules.
        var keep = Keep;
        var own = new Dictionary<string, Approved>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in OwnTargets())
            try { own.TryAdd(ApprovalKey(Path.GetFullPath(target.Root), target.Kind, target.Group), new(target, Patterns(target.Pattern))); }
            catch (ArgumentException) { }
        ownApproved = own;
        var work = items;
        if (!keep.IsEmpty)
        {
            var kept = items.Where(keep.Skips).ToHashSet();
            foreach (var item in kept) Record(item, "Skipped: on your Never clean list", "On your Never clean list");
            if (kept.Count > 0) work = items.Where(item => !kept.Contains(item)).ToList();
        }
        var ordered = work.Where(Ordered).ToList();
        var files = work.Where(item => !Ordered(item)).ToList();
        // Leftovers of removed programs (Phase 4C) go first, one backup per program: the hunt runs again and only what is still Safe is removed.
        var leftovers = ordered.Where(IsLeftover).ToList();
        if (leftovers.Count > 0 && !token.IsCancellationRequested)
        {
            ordered.RemoveAll(IsLeftover);
            lock (gate) { foreach (var item in leftovers) audit.Write(item.Path, "requested"); audit.Flush(); }
            Dictionary<string, HuntFinding> still;
            try { still = (RemovedPrograms?.Invoke(token) ?? []).Where(finding => finding.Group == HuntGroup.Safe).DistinctBy(finding => finding.Item.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(finding => finding.Item.Path, StringComparer.OrdinalIgnoreCase); }
            catch (Exception ex) when (IsFileError(ex) || ex is OperationCanceledException or InvalidOperationException) { still = []; }
            foreach (var program in leftovers.GroupBy(item => item.Group))
            {
                if (token.IsCancellationRequested) break;
                var chosen = new List<(CleanupItem Item, Leftover Leftover)>();
                foreach (var item in program)
                {
                    if (still.TryGetValue(item.Path, out var finding) && RemoveLeftovers != null && !(finding.Item.NeedsAdministrator && !Elevated)) chosen.Add((item, finding.Item));
                    else Record(item, "Skipped: no longer a leftover of a removed program; scan again", "no longer a leftover of a removed program; scan again");
                }
                if (chosen.Count == 0) continue;
                LeftoverReport report;
                try { report = RemoveLeftovers!(program.Key, chosen.Select(pair => pair.Leftover).ToList()); }
                catch (Exception ex) when (IsFileError(ex) || ex is InvalidOperationException) { foreach (var (item, _) in chosen) Record(item, "Skipped: " + ex.Message, ex.Message); continue; }
                foreach (var (item, leftover) in chosen)
                {
                    string? reason = report.Outcomes is { } outcomes && outcomes.TryGetValue(leftover.Path, out var why) ? why : "not removed";
                    if (reason == null) Record(item, "Deleted", null); else Record(item, "Skipped: " + reason, reason);
                }
            }
        }
        var mainContext = new CleanContext();
        var mainBuffer = new char[32768];
        for (int from = 0; from < ordered.Count && !token.IsCancellationRequested; from += batchSize)
            Process(ordered, from, Math.Min(ordered.Count, from + batchSize), mainContext, mainBuffer);
        // Files go to a few workers, a batch of 64 at a time (items arrive grouped by folder, so a batch mostly stays in one folder). Each worker has its
        // own folder-chain cache and path buffer; every per-file check is unchanged. Waiting on the disk and on antivirus overlaps instead of adding up.
        int nextBatch = -batchSize;
        void Worker()
        {
            var context = new CleanContext();
            var pathBuffer = new char[32768];
            while (!token.IsCancellationRequested)
            {
                int from = Interlocked.Add(ref nextBatch, batchSize);
                if (from >= files.Count) return;
                Process(files, from, Math.Min(files.Count, from + batchSize), context, pathBuffer);
            }
        }
        int workers = files.Count < batchSize * 2 ? 1 : CleanWorkers;
        if (workers <= 1) Worker();
        else
        {
            Exception? failure = null;
            var threads = Enumerable.Range(0, workers).Select(_ => new Thread(() =>
            {
                try { Worker(); }
                catch (Exception ex) { lock (gate) failure ??= ex; } // e.g. the audit log could not be written: the clean stops like it always did
            }) { IsBackground = true, Priority = Thread.CurrentThread.Priority }).ToArray();
            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join();
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
        // Phase 5: the folders this clean left empty, inside the Temp and cache locations it cleaned (a stop before this point skips it; a stop during it
        // ends it between two folders).
        int emptyFolders = RemoveEmptyFolders && !token.IsCancellationRequested ? RemoveEmptiedFolders(files, keep, audit, token) : 0;
        // A stop leaves the rest unprocessed, and the log says so for each item.
        if (token.IsCancellationRequested)
            foreach (var item in items) if (item.Outcome.Length == 0) { item.Outcome = NotProcessed; audit.Write(item.Path, NotProcessed); }
        progress?.Report(deleted + skipped);
        audit.Flush();
        return new(deleted, skipped, bytes, token.IsCancellationRequested, logPath, freeBefore, FreeSpace(), reasons, emptyFolders);
    }

    // Remove the folders a clean left empty (Phase 5, owner, December 5, 2026: "recommended features"). Only:
    // - folders that held a file this clean deleted, and their parents, up to but never including the location's own root;
    // - inside a location that is Temp or cache, recursive, not Risky and not system-protected (DeletableOnly), whose app is not running right now;
    // - never inside a kept or excluded folder, never through or at a link (the chain is checked, the folder is opened without following a link and its
    //   real path must equal the checked one), and only when it is empty right now (Windows itself refuses to delete a folder that is not).
    // Deepest first, so a parent emptied by its children goes too. Each removal is written to the clean's audit log (intent, then result).
    private int RemoveEmptiedFolders(List<CleanupItem> cleaned, KeepList keep, AuditLog audit, CancellationToken token)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var owners = new Dictionary<string, (Approved Entry, string Root)>(StringComparer.OrdinalIgnoreCase);
        var verdicts = new Dictionary<Approved, bool>(ReferenceEqualityComparer.Instance);
        // Items arrive grouped by folder and share one folder string, so the work below runs once per folder, not once per file.
        var entries = new Dictionary<(string Root, CleanupKind Kind, string Group), Approved?>();
        string? lastFolder = null;
        foreach (var item in cleaned)
        {
            if (item.Kind is not (CleanupKind.Temp or CleanupKind.Cache) || item.Outcome != "Deleted" || item.Folder is not { } itemFolder) continue;
            if (ReferenceEquals(itemFolder, lastFolder)) continue;
            lastFolder = itemFolder;
            var key = (item.Root, item.Kind, item.Group);
            if (!entries.TryGetValue(key, out var entry)) entries[key] = entry = approved.GetValueOrDefault(ApprovalKey(item.Root, item.Kind, item.Group));
            if (entry == null) continue;
            if (!verdicts.TryGetValue(entry, out bool allowed)) verdicts[entry] = allowed = EmptyFoldersAllowed(entry.Target);
            if (!allowed) continue;
            string root, folder;
            try { root = Normalize(entry.Target.Root); folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(itemFolder)); }
            catch (ArgumentException) { continue; }
            while (folder.Length > root.Length && UnderRoot(folder, root) && !folder.Equals(root, StringComparison.OrdinalIgnoreCase) && candidates.Add(folder))
            {
                owners[folder] = (entry, root);
                folder = Path.GetDirectoryName(folder) ?? "";
            }
        }
        if (candidates.Count == 0) return 0;
        int removed = 0;
        var context = new CleanContext();
        var buffer = new char[32768];
        foreach (string folder in candidates.OrderByDescending(path => path.Count(c => c == Path.DirectorySeparatorChar)).ThenBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            if (token.IsCancellationRequested) break;
            var (entry, root) = owners[folder];
            if (keep.Covers(folder) || Excluded(folder, root, entry.Target.ExcludeFolders)) continue;
            if (!FolderChainSafe(Path.GetDirectoryName(folder)!, context)) continue;
            try { if (Directory.EnumerateFileSystemEntries(folder).Any()) continue; }
            catch (Exception ex) when (IsFileError(ex)) { continue; }
            audit.Write(folder, "requested: remove empty folder");
            audit.Flush();
            string? refused = RemoveEmptyFolder(folder, buffer);
            audit.Write(folder, refused == null ? "Removed empty folder" : "Kept folder: " + refused);
            if (refused == null) removed++;
        }
        audit.Flush();
        return removed;

        static bool Excluded(string folder, string root, string[]? names) =>
            names != null && folder[(root.Length + 1)..].Split(Path.DirectorySeparatorChar).Any(part => names.Contains(part, StringComparer.OrdinalIgnoreCase));
    }

    // Safe and Review Temp/cache locations only (owner's recommended default); never a system-protected or Risky one, and not while its app runs.
    private bool EmptyFoldersAllowed(CleanupTarget target) =>
        target.Recursive && !target.DeletableOnly && target.Kind is (CleanupKind.Temp or CleanupKind.Cache)
        && ReviewCategory.SafetyOf(ReviewCategory.CategoryFor(target.Kind, target.Group, target.Category)) != SafetyLevel.Advanced
        && !BrowserRunning(target) && !AppOpen(target);

    // Opens the folder itself (never what a link points to) with nobody else holding it, checks it is a plain folder at exactly this path, and asks Windows
    // to delete it, which Windows refuses while anything is inside. Null = removed; otherwise why it stays.
    private static string? RemoveEmptyFolder(string folder, char[] pathBuffer)
    {
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        using SafeFileHandle handle = Native.CreateFile(folder, DeleteAccess, 0, IntPtr.Zero, 3, backupSemantics | openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) return "in use";
        if (!Native.GetFileInformationByHandle(handle, out var info)) return "cannot verify";
        if ((info.Attributes & (uint)FileAttributes.Directory) == 0
            || (info.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.ReadOnly)) != 0) return "a link or a protected folder";
        uint written = Native.GetFinalPathNameByHandle(handle, pathBuffer, (uint)pathBuffer.Length, 0);
        if (written == 0 || written >= pathBuffer.Length) return "cannot verify";
        string resolved = new(pathBuffer, 0, (int)written);
        if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal)) resolved = resolved[4..];
        if (!string.Equals(Path.TrimEndingDirectorySeparator(resolved), folder, StringComparison.OrdinalIgnoreCase)) return "its location changed";
        Native.Disposition disposition = new() { Delete = true };
        return Native.SetFileInformationByHandle(handle, 4, ref disposition, (uint)Marshal.SizeOf<Native.Disposition>()) ? null : "not empty";
    }

    // Per-clean caches: directory chains already proven free of links, and the approved target of each (root, kind, group).
    private sealed class CleanContext
    {
        public readonly Dictionary<string, long> VerifiedFolders = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<(string Root, CleanupKind Kind, string Group), Approved?> Targets = new();
    }

    // Emptying is all-or-nothing and permanent, so it only proceeds if the bin still matches exactly what the user reviewed.
    private void EmptyRecycleBin(CleanupItem item)
    {
        if (recycleBin == null) throw new IOException("Recycle Bin cleaning is not available.");
        var current = recycleBin.Query();
        if (current.Items != item.ItemCount || current.Bytes != item.Bytes) throw new IOException("The Recycle Bin changed after the scan; scan again.");
        recycleBin.Empty();
    }

    // Hush does the work itself (no Windows tool). It must still be offered by a fresh read-only probe, so a forged item cannot start anything.
    private void RunSystemTool(CleanupItem item, CancellationToken token, IProgress<string>? note = null)
    {
        if (systemTools == null || item.ToolId == null) throw new IOException("This Windows cleanup is not available.");
        if (!systemTools.Probe(token).Any(offer => offer.ToolId == item.ToolId)) throw new IOException("Windows no longer offers this cleanup; scan again.");
        note?.Report($"Removing \"{item.Group}\". This can take several minutes; Hush is still working…");
        systemTools.Run(item.ToolId, token);
    }

    private void DeleteFile(CleanupItem item, string itemPath, char[] pathBuffer, CleanContext context)
    {
        var key = (item.Root, item.Kind, item.Group);
        if (!context.Targets.TryGetValue(key, out var entry))
            context.Targets[key] = entry = approved.GetValueOrDefault(ApprovalKey(item.Root, item.Kind, item.Group))
                ?? ownApproved?.GetValueOrDefault(ApprovalKey(item.Root, item.Kind, item.Group));
        if (entry == null) throw new IOException("Outside approved cleanup locations.");
        var target = entry.Target;
        string full = Path.GetFullPath(itemPath);
        string root = Normalize(target.Root);
        if (!UnderRoot(full, root) || string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) throw new IOException("The path is unsafe or has changed.");
        if (!FolderChainSafe(Path.GetDirectoryName(full)!, context)) throw new IOException("The path is unsafe or has changed.");
        if (entry.Patterns != null && !Matches(entry.Patterns, Path.GetFileName(full)))
            throw new IOException("File is not an approved cleanup type.");
        if (BrowserRunning(target) || AppOpen(target)) throw new IOException("The browser is running.");

        // Hold an exclusive handle through metadata validation and deletion. Never follow a final symlink.
        using SafeFileHandle handle = Native.CreateFile(itemPath, item.Kind == CleanupKind.Shortcut ? ShortcutAccess : DeleteAccess, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException(Elevated ? "In use by a program right now" : "In use, or needs administrator rights");
        if (!Native.GetFileInformationByHandle(handle, out var info)) throw new IOException("Cannot verify file identity.");
        if ((info.Attributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.ReadOnly)) != 0
            || info.NumberOfLinks != 1) throw new IOException("Protected, linked, or read-only file.");
        uint written = Native.GetFinalPathNameByHandle(handle, pathBuffer, (uint)pathBuffer.Length, 0);
        if (written == 0 || written >= pathBuffer.Length) throw new IOException("Cannot verify final path.");
        string resolved = new(pathBuffer, 0, (int)written);
        if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal)) resolved = resolved[4..];
        // The handle's real path must equal the checked path: a link anywhere in the chain would make them differ.
        if (!string.Equals(full, resolved, StringComparison.OrdinalIgnoreCase)) throw new IOException("File location changed after scan.");
        long length = ((long)info.SizeHigh << 32) | info.SizeLow;
        DateTime modified = DateTime.FromFileTimeUtc(((long)info.WriteHigh << 32) | info.WriteLow);
        DateTime created = DateTime.FromFileTimeUtc(((long)info.CreationHigh << 32) | info.CreationLow);
        if (length != item.Bytes || modified != item.ModifiedUtc || created != item.CreatedUtc || !OldEnough(modified, created, target.MinimumAge))
            throw new IOException("Changed since the scan");
        if (item.Kind == CleanupKind.Shortcut)
        {
            if (item.ShortcutTarget == null || item.ShortcutHash == null || !IsOrphanExecutable(item.ShortcutTarget))
                throw new IOException("Shortcut target is no longer verified missing.");
            using var borrowed = new SafeFileHandle(handle.DangerousGetHandle(), false);
            using var content = new FileStream(borrowed, FileAccess.Read);
            if (!Convert.ToHexString(SHA256.HashData(content)).Equals(item.ShortcutHash, StringComparison.Ordinal))
                throw new IOException("Shortcut changed after scanning.");
        }
        Native.Disposition disposition = new() { Delete = true };
        if (!Native.SetFileInformationByHandle(handle, 4, ref disposition, (uint)Marshal.SizeOf<Native.Disposition>()))
            throw new IOException("Windows could not delete this file.");
    }

    // Folder chains are verified once per folder per clean (for ten seconds), not once per file; the per-file final-path check above
    // is what catches a link swapped in afterwards.
    private static bool FolderChainSafe(string folder, CleanContext context)
    {
        long now = Environment.TickCount64;
        if (context.VerifiedFolders.TryGetValue(folder, out long stamp) && now - stamp < 10000) return true;
        try
        {
            string? cursor = folder;
            while (cursor != null)
            {
                if ((File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0) return false;
                cursor = Path.GetDirectoryName(cursor);
            }
        }
        catch (Exception ex) when (IsFileError(ex)) { return false; }
        context.VerifiedFolders[folder] = now;
        return true;
    }

    // Shape check: a local, normal path strictly inside the root (no UNC, no alternate data stream, no short root).
    private static bool UnderRoot(string path, string root)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.IndexOf(':', 2) >= 0 || root.Length < 4) return false;
        return path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool SafePath(string path, string root)
    {
        try
        {
            path = Path.GetFullPath(path);
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (!UnderRoot(path, root)) return false;
            string? cursor = path;
            while (cursor != null)
            {
                if ((File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0) return false;
                cursor = Path.GetDirectoryName(cursor);
            }
            return true;
        }
        catch (Exception ex) when (IsFileError(ex)) { return false; }
    }

    private static bool OldEnough(DateTime modified, DateTime created, TimeSpan age) =>
        modified < DateTime.UtcNow - age && created < DateTime.UtcNow - age;

    // One process snapshot answers every "is the application running" question until it ages out: a scan asks about
    // dozens of cache folders and a clean about every file, so enumerating processes each time would dominate the run.
    // A scan reads one list for the whole scan (Phase 2: it used to read a new one every half second); a clean accepts two seconds of age, and a browser
    // that starts mid-clean is still protected by the exclusive file handle.
    // An app that keeps a lock file while it runs (Chromium's "lockfile") is open while that file exists. Answers are cached for two seconds per target
    // so a clean never stats the disk once per file.
    private readonly Dictionary<string, (long Tick, bool Open)> openApps = new(StringComparer.OrdinalIgnoreCase);
    internal static int AppOpenCacheMilliseconds = 2000; // tests set 0 so they need not wait
    private bool AppOpen(CleanupTarget target)
    {
        if (target.LockFiles == null) return false;
        lock (openApps)
        {
            long now = Environment.TickCount64;
            if (openApps.TryGetValue(target.Root, out var known) && now - known.Tick < AppOpenCacheMilliseconds) return known.Open;
            bool open = false;
            foreach (string file in target.LockFiles)
            {
                try { if (File.Exists(file)) { open = true; break; } }
                catch (Exception ex) when (IsFileError(ex)) { open = true; break; } // cannot tell: treat the app as open
            }
            openApps[target.Root] = (now, open);
            return open;
        }
    }

    private bool BrowserRunning(CleanupTarget target)
    {
        foreach (string name in target.Processes ?? [])
            if (processes.Running(name, 2000)) return true;
        return false;
    }

    // The scan's question: is one of the location's programs in the scan's own list of running programs? A list that could not be read counts as
    // "everything is running", so the location is left out rather than scanned while its program may be open.
    private static bool ProgramRunning(CleanupTarget target, Lazy<HashSet<string>?> running)
    {
        if (target.Processes is not { Length: > 0 } names) return false;
        var list = running.Value;
        if (list == null) return true;
        foreach (string name in names)
            if (list.Contains(name)) return true;
        return false;
    }

    private sealed class ProcessGate
    {
        private HashSet<string>? names;
        private long tick = long.MinValue;
        private readonly object gate = new();
        internal bool Running(string name, int maxAgeMilliseconds)
        {
            var list = Current(maxAgeMilliseconds);
            return list == null || list.Contains(name); // If processes cannot be listed, treat everything as running.
        }
        // The list (refreshed when older than maxAgeMilliseconds). A list is never changed once made, so callers may keep and read it on any thread.
        internal HashSet<string>? Current(int maxAgeMilliseconds)
        {
            lock (gate)
            {
                long now = Environment.TickCount64;
                if (now - tick > maxAgeMilliseconds || tick == long.MinValue) { names = Snapshot(); tick = now; }
                return names;
            }
        }
        private static HashSet<string>? Snapshot()
        {
            try
            {
                var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var process in Process.GetProcesses())
                {
                    try { result.Add(process.ProcessName); } catch { } finally { process.Dispose(); }
                }
                return result;
            }
            catch { return null; }
        }
    }

    private static void ScanRegistry(List<CleanupItem> found, CancellationToken token)
    {
        try
        {
            using RegistryKey? root = Registry.CurrentUser.OpenSubKey(AppPaths);
            if (root == null) return;
            foreach (string name in root.GetSubKeyNames())
            {
                if (token.IsCancellationRequested) break;
                try
                {
                    using var key = root.OpenSubKey(name);
                    if (key == null || key.SubKeyCount != 0 || name.IndexOfAny(['\r', '\n', '[', ']']) >= 0 || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                    if (key.GetValue("") is not string executable || !IsOrphanExecutable(executable)) continue;
                    string snapshot = ExportKey(key, AppPaths + "\\" + name);
                    found.Add(new CleanupItem { Path = @"HKCU\" + AppPaths + "\\" + name, Root = AppPaths,
                        Group = "App leftovers", Kind = CleanupKind.Registry, RegistryExecutable = executable,
                        RegistrySnapshot = snapshot, Selected = false });
                }
                catch (Exception ex) when (IsFileError(ex) || ex is System.Security.SecurityException or InvalidOperationException) { }
            }
        }
        catch (Exception ex) when (IsFileError(ex) || ex is System.Security.SecurityException) { }
    }

    internal static bool IsOrphanExecutable(string value)
    {
        try
        {
            string executable = Environment.ExpandEnvironmentVariables(value).Trim().Trim('"');
            if (!Path.IsPathFullyQualified(executable) || executable.StartsWith(@"\\", StringComparison.Ordinal) || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
            executable = Path.GetFullPath(executable);
            string[] roots = [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")];
            if (!roots.Any(root => root.Length > 3 && executable.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))) return false;
            var drive = new DriveInfo(Path.GetPathRoot(executable)!);
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed) return false;
            // Require BOTH the executable and its installation folder to be absent.
            string parent = Path.GetDirectoryName(executable)!;
            if (!DefinitelyMissing(executable) || !DefinitelyMissing(parent)) return false;
            string? ancestor = Path.GetDirectoryName(parent);
            while (ancestor != null && !Directory.Exists(ancestor)) ancestor = Path.GetDirectoryName(ancestor);
            return ancestor != null && SafePath(ancestor, roots.First(root => executable.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)));
        }
        catch { return false; }
    }

    private static bool DefinitelyMissing(string path)
    {
        try { File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch { return false; }
    }

    private void DeleteRegistry(CleanupItem item)
    {
        if (item.Root.StartsWith(RegistryTraces.RootPrefix, StringComparison.Ordinal))
        {
            if (!includeRegistry) throw new IOException("Not an approved registry entry.");
            Traces.Delete(item, Path.Combine(dataDirectory, "Registry backups"), dataDirectory);
            return;
        }
        string prefix = @"HKCU\" + AppPaths + "\\";
        if (!includeRegistry || item.Root != AppPaths || !item.Path.StartsWith(prefix, StringComparison.Ordinal)
            || item.RegistrySnapshot == null) throw new IOException("Not an approved registry entry.");
        string name = item.Path[prefix.Length..];
        if (name.IndexOfAny(['\\', '\r', '\n', '[', ']']) >= 0 || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) throw new IOException("Invalid app path key.");
        using var root = Registry.CurrentUser.OpenSubKey(AppPaths, true) ?? throw new IOException("Registry key no longer exists.");
        using (var key = root.OpenSubKey(name))
        {
            if (key == null || key.SubKeyCount != 0 || key.GetValue("") is not string executable
                || executable != item.RegistryExecutable || !IsOrphanExecutable(executable)
                || ExportKey(key, AppPaths + "\\" + name) != item.RegistrySnapshot) throw new IOException("Registry entry changed or is no longer orphaned.");
        }
        string backups = Path.Combine(dataDirectory, "Registry backups");
        Directory.CreateDirectory(backups);
        if (!SafePath(backups, dataDirectory)) throw new IOException("The backup directory must not be a link.");
        string backup = Path.Combine(backups, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.reg");
        using (var stream = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream, Encoding.Unicode))
        { writer.Write(item.RegistrySnapshot); writer.Flush(); stream.Flush(true); }
        using (var key = root.OpenSubKey(name))
        {
            if (key == null || key.SubKeyCount != 0 || ExportKey(key, AppPaths + "\\" + name) != item.RegistrySnapshot
                || !IsOrphanExecutable(item.RegistryExecutable!)) throw new IOException("Registry entry changed while backing up; left untouched.");
        }
        root.DeleteSubKey(name, true);
    }

    private static string ExportKey(RegistryKey key, string path)
    {
        StringBuilder result = new("Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\" + path + "]\r\n");
        foreach (string name in key.GetValueNames().Order(StringComparer.Ordinal))
        {
            string label = name.Length == 0 ? "@" : "\"" + Escape(name) + "\"";
            var kind = key.GetValueKind(name);
            object? value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            string encoded = kind switch
            {
                RegistryValueKind.String => "\"" + Escape((string)value!) + "\"",
                RegistryValueKind.ExpandString => "hex(2):" + Hex(Encoding.Unicode.GetBytes((string)value! + "\0")),
                RegistryValueKind.MultiString => "hex(7):" + Hex(Encoding.Unicode.GetBytes(string.Join('\0', (string[])value!) + "\0\0")),
                RegistryValueKind.DWord => "dword:" + unchecked((uint)(int)value!).ToString("x8", System.Globalization.CultureInfo.InvariantCulture),
                RegistryValueKind.QWord => "hex(b):" + Hex(BitConverter.GetBytes((long)value!)),
                RegistryValueKind.Binary => "hex:" + Hex((byte[])value!),
                _ => throw new IOException("Unsupported registry value; left untouched.")
            };
            result.Append(label).Append('=').Append(encoded).Append("\r\n");
        }
        return result.ToString();
    }

    private static string Escape(string value)
    {
        if (value.Contains('\r', StringComparison.Ordinal) || value.Contains('\n', StringComparison.Ordinal) || value.Contains('\0', StringComparison.Ordinal)) throw new IOException("Unusual registry value; left untouched.");
        return value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
    }
    private static string Hex(byte[] bytes) => string.Join(',', bytes.Select(b => b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));
    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct FileInformation
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            VolumeSerialNumber, SizeHigh, SizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Disposition { [MarshalAs(UnmanagedType.Bool)] public bool Delete; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, [Out] char[] path, uint size, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern uint GetLongPathName(string shortPath, [Out] char[] longPath, uint size);
    // The seek-penalty question for a volume (is it a spinning disk?), read once per process by the scan.
    [StructLayout(LayoutKind.Sequential)]
    internal struct StoragePropertyQuery { public int PropertyId, QueryType; public byte AdditionalParameters; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct SeekPenaltyDescriptor { public uint Version, Size; public byte IncursSeekPenalty; }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref StoragePropertyQuery input, int inputSize, out SeekPenaltyDescriptor output, int outputSize,
        out int returned, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetFileInformationByHandle(SafeFileHandle handle, int type, ref Disposition info, uint size);
}
