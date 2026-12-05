using System.IO;
using Hush;

// Phase 5 (owner, December 5, 2026: "recommended features"): folders a clean left empty are removed only inside the locations it cleaned (never the root,
// never a link, never a folder that still holds something); the person's keep-list is skipped by scan and clean; their own folders pass the root guard
// (personal, protected and system folders refused with a plain reason) and are found as Review (opt-in) items. Fixtures only.
internal static class OwnRulesChecks
{
    internal static void Run(string fixture, Action<bool, string> check)
    {
        string Make(string folder, string name, bool old = true)
        {
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, name);
            File.WriteAllText(path, "synthetic test data");
            if (old) { File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-40)); File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-40)); }
            return path;
        }
        string AuditText(CleanupResult result) => File.ReadAllText(result.LogPath);

        // ----- Empty folders after a clean -----
        string root = Path.Combine(fixture, "empty-root");
        Make(Path.Combine(root, "a", "b"), "old.tmp");                       // a\b and then a become empty: both go, deepest first
        Make(Path.Combine(root, "busy"), "old.tmp"); Make(Path.Combine(root, "busy"), "fresh.tmp", old: false);   // still holds a fresh file: stays
        Directory.CreateDirectory(Path.Combine(root, "was-empty"));           // empty before, held nothing this clean removed: stays
        Make(root, "top.tmp");                                               // the root itself becomes empty: never removed
        string outside = Path.Combine(fixture, "empty-outside"); Directory.CreateDirectory(outside);
        string parent = Path.Combine(root, "p"); Make(parent, "old.tmp");
        string junction = Path.Combine(parent, "link");
        using (var command = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") { Arguments = $"/c mklink /J \"{junction}\" \"{outside}\"", CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true }))
        { command!.WaitForExit(); check(command.ExitCode == 0, "Empty-folder junction fixture created"); }
        var engine = new CleanupEngine([new(root, "Fixture temp", CleanupKind.Temp, TimeSpan.FromDays(2), Category: "Temp")], dataDirectory: Path.Combine(fixture, "audit-empty"));
        var scan = engine.Scan(null, CancellationToken.None);
        var result = engine.Clean(scan.Items, null, CancellationToken.None);
        check(result.Deleted == 4 && result.EmptyFolders == 2 && !Directory.Exists(Path.Combine(root, "a")) && Directory.Exists(root),
            "A clean removes the folders it left empty (deepest first) and never the location's own root");
        check(Directory.Exists(Path.Combine(root, "busy")) && Directory.Exists(Path.Combine(root, "was-empty")),
            "A folder that still holds a file, or held nothing this clean removed, stays");
        check(Directory.Exists(parent) && Directory.Exists(junction) && Directory.Exists(outside), "A link is never entered or removed, and the folder holding it stays");
        string audit = AuditText(result);
        check(audit.Contains("Removed empty folder") && audit.Contains(JsonEscaped(Path.Combine(root, "a", "b"))), "Each removed folder is written to the clean's audit log");

        // Only inside a location that was cleaned: a Risky or system-protected location, the switch off, or a stopped clean removes no folder.
        string risky = Path.Combine(fixture, "empty-risky"); Make(Path.Combine(risky, "x"), "old.tmp");
        var riskyEngine = new CleanupEngine([new(risky, "Fixture risky", CleanupKind.Cache, TimeSpan.FromDays(2), Category: "WebsiteIcons")], dataDirectory: Path.Combine(fixture, "audit-empty2"));
        var riskyResult = riskyEngine.Clean(riskyEngine.Scan(null, CancellationToken.None).Items, null, CancellationToken.None);
        string off = Path.Combine(fixture, "empty-off"); Make(Path.Combine(off, "x"), "old.tmp");
        var offEngine = new CleanupEngine([new(off, "Fixture temp", CleanupKind.Temp, TimeSpan.FromDays(2), Category: "Temp")], dataDirectory: Path.Combine(fixture, "audit-empty3")) { RemoveEmptyFolders = false };
        var offResult = offEngine.Clean(offEngine.Scan(null, CancellationToken.None).Items, null, CancellationToken.None);
        check(riskyResult.Deleted == 1 && riskyResult.EmptyFolders == 0 && Directory.Exists(Path.Combine(risky, "x"))
            && offResult.Deleted == 1 && offResult.EmptyFolders == 0 && Directory.Exists(Path.Combine(off, "x")),
            "Risky locations and a clean with the switch off leave emptied folders alone");
        string stopped = Path.Combine(fixture, "empty-stop"); Make(Path.Combine(stopped, "x"), "old.tmp");
        var stopEngine = new CleanupEngine([new(stopped, "Fixture temp", CleanupKind.Temp, TimeSpan.FromDays(2), Category: "Temp")], dataDirectory: Path.Combine(fixture, "audit-empty4"));
        var stopItems = stopEngine.Scan(null, CancellationToken.None).Items;
        using (var stop = new CancellationTokenSource())
        {
            stop.Cancel();
            var stopResult = stopEngine.Clean(stopItems, null, stop.Token);
            check(stopResult.Stopped && stopResult.EmptyFolders == 0 && Directory.Exists(Path.Combine(stopped, "x")), "A stopped clean removes no folder");
        }

        // ----- Never clean these -----
        string kept = Path.Combine(fixture, "keep-root");
        string keptFile = Make(kept, "keep-me.tmp"), other = Make(kept, "other.tmp");
        string keptFolderFile = Make(Path.Combine(kept, "kept-folder"), "inside.tmp");
        var keepEngine = new CleanupEngine([new(kept, "Fixture temp", CleanupKind.Temp, TimeSpan.FromDays(2), Category: "Temp")], dataDirectory: Path.Combine(fixture, "audit-keep"));
        var before = keepEngine.Scan(null, CancellationToken.None).Items;
        keepEngine.Keep = new KeepList([keptFile], [Path.Combine(kept, "kept-folder")], []);
        var keptScan = keepEngine.Scan(null, CancellationToken.None);
        check(before.Count == 3 && keptScan.Items.Count == 1 && keptScan.Items[0].Path == other, "A scan never lists a kept file or anything in a kept folder");
        var keepResult = keepEngine.Clean(before, null, CancellationToken.None);   // results from before the keep-list grew
        check(keepResult.Deleted == 1 && keepResult.Skipped == 2 && File.Exists(keptFile) && File.Exists(keptFolderFile) && !File.Exists(other)
            && keepResult.SkipSummary.Contains("never clean list", StringComparison.OrdinalIgnoreCase) && Directory.Exists(Path.Combine(kept, "kept-folder")),
            "A clean skips kept items even from an older scan, says why, and never removes a kept folder");
        string kind = Path.Combine(fixture, "keep-kind"); Make(kind, "old.tmp");
        var kindEngine = new CleanupEngine([new(kind, "Fixture temp", CleanupKind.Temp, TimeSpan.FromDays(2), Category: "Temp")], dataDirectory: Path.Combine(fixture, "audit-keep2"));
        var kindItems = kindEngine.Scan(null, CancellationToken.None).Items;
        kindEngine.Keep = new KeepList([], [], ["Temp"]);
        check(kindEngine.Scan(null, CancellationToken.None).Items.Count == 0 && kindEngine.Scan(null, CancellationToken.None, new(Include: _ => true)).Items.Count == 0
            && kindEngine.Clean(kindItems, null, CancellationToken.None).Deleted == 0 && Directory.EnumerateFiles(kind).Any(),
            "A kept kind of item is left out of every scan (a Safe-only scan too) and every clean");

        // ----- Also clean these folders -----
        string personal = Path.Combine(fixture, "own-personal"), container = Path.Combine(fixture, "own-container", "AppData"), sealedFolder = Path.Combine(fixture, "own-windows");
        foreach (string folder in new[] { personal, container, sealedFolder }) Directory.CreateDirectory(folder);
        var rules = new CleanupEngine.RootRules([personal], [container], [sealedFolder]);
        bool Refused(string path, string expected) => !OwnFolders.Check(new OwnFolder { Path = path }, rules, out string reason) && reason.Contains(expected, StringComparison.OrdinalIgnoreCase);
        check(Refused(Path.GetPathRoot(fixture)!, "whole drive") && Refused(personal, "personal") && Refused(Path.Combine(personal, "sub"), "personal")
            && Refused(Path.Combine(fixture, "own-container"), "Windows, program or profile") && Refused(Path.Combine(sealedFolder, "x"), "inside Windows")
            && Refused(@"\\server\share\x", "network") && Refused(Path.Combine(fixture, "own-missing"), "doesn't exist") && Refused(junction, "link"),
            "Your own folders refuse a drive, personal folders, folders holding protected ones, Windows/Program Files, network places, missing folders and links, each with a plain reason");
        var real = CleanupEngine.CurrentRootRules();
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        check(!OwnFolders.Check(new OwnFolder { Path = documents }, real, out _) && !OwnFolders.Check(new OwnFolder { Path = Environment.GetFolderPath(Environment.SpecialFolder.Windows) }, real, out _)
            && !OwnFolders.Check(new OwnFolder { Path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) }, real, out _)
            && !OwnFolders.Check(new OwnFolder { Path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Common Files") }, real, out _),
            "With this PC's real rules, Documents, Windows, the profile and Program Files are refused");
        string own = Path.Combine(fixture, "own-folder");
        string match = Make(own, "render.cache"), young = Make(own, "young.cache", old: false), unrelated = Make(own, "notes.txt");
        Make(Path.Combine(own, "sub"), "deep.cache");
        check(OwnFolders.Check(new OwnFolder { Path = own, Pattern = "*.cache", Days = 30 }, rules, out _) && !OwnFolders.Check(new OwnFolder { Path = own, Pattern = @"..\*" }, rules, out _),
            "An ordinary folder is accepted; a pattern holding a path is refused");
        var ownEngine = new CleanupEngine([], dataDirectory: Path.Combine(fixture, "audit-own"))
        { OwnFolderRules = rules, OwnFolders = [new OwnFolder { Path = own, Pattern = "*.cache", Days = 30 }, new OwnFolder { Path = personal, Pattern = "*" }] };
        var ownScan = ownEngine.Scan(null, CancellationToken.None);
        check(ownScan.Items.Count == 2 && ownScan.Items.All(item => ReviewCategory.CategoryFor(item) == OwnFolders.CategoryId && item.Safety == SafetyLevel.Review && !item.Selected)
            && ownScan.Items.All(item => item.Path != young && item.Path != unrelated && !item.Path.StartsWith(personal, StringComparison.OrdinalIgnoreCase)),
            "Your own folder is found as Review, unticked, by its pattern and age; a refused one is never scanned");
        check(ownEngine.Scan(null, CancellationToken.None, new(Include: target => ReviewCategory.SafetyOf(ReviewCategory.CategoryFor(target.Kind, target.Group, target.Category)) == SafetyLevel.Safe)).Items.Count == 0,
            "A Safe-only scan (Quick Boost, Automatic clean) never includes your own folders");
        foreach (var item in ownScan.Items) item.Selected = true;
        var ownItems = ownScan.Items.ToList();
        ownEngine.OwnFolders = [];   // taken off the list after the scan: no longer an approved place
        var gone = ownEngine.Clean(ownItems, null, CancellationToken.None);
        check(gone.Deleted == 0 && File.Exists(match), "A folder taken off your list since the scan is no longer cleaned");
        ownEngine.OwnFolders = [new OwnFolder { Path = own, Pattern = "*.cache", Days = 30 }];
        var ownResult = ownEngine.Clean(ownItems, null, CancellationToken.None);
        check(ownResult.Deleted == 2 && !File.Exists(match) && File.Exists(young) && File.Exists(unrelated) && ownResult.EmptyFolders == 0 && Directory.Exists(Path.Combine(own, "sub")),
            "Cleaning your own folder removes only the matching old files and keeps its folders");
        Directory.Delete(junction);   // the link only; its target stays
    }

    private static string JsonEscaped(string path) => System.Text.Json.JsonSerializer.Serialize(path)[1..^1];
}
