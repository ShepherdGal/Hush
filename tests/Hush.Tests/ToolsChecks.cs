using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Hush;

// Tools (owner, November 19, 2026; Pro only): programs and their leftovers, backups and restore, Store apps, browser extensions, shredder and free-space wipe.
// Fixtures only: temp folders and a fixture registry key under HKCU\Software\Hush.TestFixtures. No real program is uninstalled, no real extension removed,
// no real drive filled.
internal static class ToolsChecks
{
    internal sealed class FakePrograms : IProgramSystem
    {
        public readonly List<InstalledProgram> Installed = [];
        public int Runs;
        public bool HandsOver;   // the uninstaller "returns at once" and the program is still listed until Continue
        public IReadOnlyList<InstalledProgram> List() => Installed.ToList();
        public Task<UninstallRun> RunUninstallerAsync(InstalledProgram program, CancellationToken token)
        {
            Runs++;
            if (!HandsOver) Installed.RemoveAll(p => p.Id == program.Id);
            return Task.FromResult(new UninstallRun(true, null));
        }
        public bool StillInstalled(InstalledProgram program) => Installed.Any(p => p.Id == program.Id);
    }

    internal sealed class FakeStoreApps : IStoreAppSystem
    {
        public readonly List<StoreApp> Apps = [new("Contoso.Notes_1.0.0.0_x64__abc", "Contoso Notes", "Contoso", "1.0.0.0", @"C:\Program Files\WindowsApps\Contoso.Notes")];
        public readonly List<string> Calls = [];
        public IReadOnlyList<StoreApp> List() => Apps.ToList();
        public Task<string?> UninstallAsync(StoreApp app) { Calls.Add("uninstall " + app.Name); Apps.Remove(app); return Task.FromResult<string?>(null); }
        public Task<string?> ResetAsync(StoreApp app) { Calls.Add("reset " + app.Name); return Task.FromResult<string?>(null); }
        public string? End(StoreApp app) { Calls.Add("end " + app.Name); return null; }
        public readonly HashSet<string> Running = [];
        public IReadOnlySet<string> RunningNow(IReadOnlyList<StoreApp> apps) => Running.ToHashSet();
    }

    // Phase 4G: no test reads a real icon. The fake reader gives one small frozen picture for any spec that names "fixture-icon" and nothing for the rest;
    // the fake places answer only what a check gives them.
    internal static readonly System.Windows.Media.ImageSource FixtureIcon = MakeFixtureIcon();
    private static System.Windows.Media.ImageSource MakeFixtureIcon()
    {
        var image = new System.Windows.Media.Imaging.WriteableBitmap(2, 2, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
        image.WritePixels(new Int32Rect(0, 0, 2, 2), Enumerable.Repeat(new byte[] { 0x7F, 0xB8, 0x3F, 0xFF }, 4).SelectMany(pixel => pixel).ToArray(), 8, 0);   // a plain teal square: visible in previews
        image.Freeze();
        return image;
    }
    internal static readonly List<string> IconSpecsAsked = [];
    internal static System.Windows.Media.ImageSource? FakeIconLoader(string spec)
    {
        lock (IconSpecsAsked) IconSpecsAsked.Add(spec);
        return spec.Contains("fixture-icon", StringComparison.OrdinalIgnoreCase) ? FixtureIcon : null;
    }

    internal sealed class FakeIconPlaces : IIconPlaces
    {
        public readonly Dictionary<string, List<(string Path, long Bytes)>> Exes = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> Installer = new(StringComparer.OrdinalIgnoreCase), Shortcuts = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<(string Path, long Bytes)> ExeFiles(string folder) => Exes.TryGetValue(folder, out var list) ? list : [];
        public string? InstallerIcon(string productCode) => Installer.GetValueOrDefault(productCode);
        public string? StartMenuShortcut(string name) => Shortcuts.GetValueOrDefault(name);
    }

    // A small PC made of temp folders and a fixture key.
    internal sealed class Pc : IDisposable
    {
        public readonly string KeyPath = @"Software\Hush.TestFixtures\" + Guid.NewGuid().ToString("N");
        public readonly string Root, ProgramFiles, AppData, Local, StartMenu, Documents;
        public string Hk => @"HKCU\" + KeyPath;
        public LeftoverPlaces Places => new([ProgramFiles, AppData, Local], [StartMenu], [Hk + @"\Software"], [Hk + @"\Run"], [ProgramFiles, AppData, Local, StartMenu, Documents]);
        public Pc(string fixture, string name)
        {
            Root = Path.Combine(fixture, "tools-" + name);
            ProgramFiles = Path.Combine(Root, "Program Files"); AppData = Path.Combine(Root, "Roaming"); Local = Path.Combine(Root, "Local"); StartMenu = Path.Combine(Root, "Start Menu"); Documents = Path.Combine(Root, "Documents");
            foreach (var folder in new[] { ProgramFiles, AppData, Local, StartMenu, Documents }) Directory.CreateDirectory(folder);
        }
        public void Set(string sub, string name, object value) { using var key = Registry.CurrentUser.CreateSubKey(KeyPath + "\\" + sub); key.SetValue(name, value); }
        public bool KeyExists(string sub) { using var key = Registry.CurrentUser.OpenSubKey(KeyPath + "\\" + sub); return key != null; }
        public object? Get(string sub, string name) { using var key = Registry.CurrentUser.OpenSubKey(KeyPath + "\\" + sub); return key?.GetValue(name); }
        public static void Write(string path, string text = "data") { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
        public void Dispose() { try { Registry.CurrentUser.DeleteSubKeyTree(KeyPath, false); } catch { } }

        // "Foo App" by "Foo Software, Inc." installed in Program Files, with settings, a cache, a shortcut, a start-up entry, registry keys; "Other App" stays installed.
        public (InstalledProgram Foo, InstalledProgram Other) Populate()
        {
            Write(Path.Combine(ProgramFiles, "Foo App", "foo.exe"), "program");
            Write(Path.Combine(AppData, "Foo App", "settings.ini"), "theme=dark");
            Write(Path.Combine(Local, "Foo Software", "Foo App", "cache.bin"), new string('x', 4096));
            Write(Path.Combine(Local, "FooAppUpdater", "log.txt"));                // only a partial match: Deep
            Write(Path.Combine(ProgramFiles, "Other App", "other.exe"));          // another installed program: never
            Write(Path.Combine(StartMenu, "Foo App.lnk"), "link");
            Write(Path.Combine(Documents, "Foo App notes.txt"), "mine");           // personal: never
            Set(@"Software\Foo Software\Foo App", "Window", "1");
            Set(@"Software\FooAppHelper", "x", "1");                             // only a partial match: Deep
            Set(@"Software\Other Vendor\Other App", "x", "1");
            Set("Run", "FooTray", "\"" + Path.Combine(ProgramFiles, "Foo App", "tray.exe") + "\"");
            Set("Run", "OtherTray", "\"" + Path.Combine(ProgramFiles, "Other App", "other.exe") + "\"");
            Set(@"Uninstall\FooApp_is1", "DisplayName", "Foo App 2.1 (x64)");
            var foo = new InstalledProgram(Hk + @"\Uninstall\FooApp_is1", "FooApp_is1", "Foo App 2.1 (x64)", "Foo Software, Inc.", "2.1", 0, null, Path.Combine(ProgramFiles, "Foo App"), "\"" + Path.Combine(ProgramFiles, "Foo App", "unins000.exe") + "\"", false, false);
            var other = new InstalledProgram(Hk + @"\Uninstall\Other", "Other", "Other App", "Other Vendor", "1.0", 0, null, Path.Combine(ProgramFiles, "Other App"), "other.exe /uninstall", false, false);
            return (foo, other);
        }
    }

    // Phase 4C: the hunt for what programs removed outside Hush left. A made-up world says what is installed; fixture folders and a fixture key hold the
    // traces. Checks: grouping and proof, nothing alive offered, the 30-day rule, the name search, removal with backup and Restore, and the scan group.
    internal static void RunHunt(string fixture, Action<bool, string> check)
    {
        using var pc = new Pc(fixture, "hunt");
        string common = Path.Combine(pc.Root, "Common Files"), gone = Path.Combine(pc.Root, "gone");
        Directory.CreateDirectory(common);
        var places = new LeftoverPlaces([pc.ProgramFiles, pc.AppData, pc.Local, common], [pc.StartMenu], [pc.Hk + @"\Software"], [pc.Hk + @"\Run"], [pc.ProgramFiles, pc.AppData, pc.Local, common, pc.StartMenu, pc.Documents]);
        // Removed "Tonewave": presets (Check first), a cache and logs (Safe), an empty install folder (Safe), settings (Check first), a shared plug-in (Check first).
        Pc.Write(Path.Combine(pc.AppData, "Tonewave", "presets", "warm.preset"), "p");
        Pc.Write(Path.Combine(pc.Local, "Tonewave", "Cache", "a.bin"), new string('c', 2048));
        Pc.Write(Path.Combine(pc.Local, "Tonewave", "run.log"), "l");
        Directory.CreateDirectory(Path.Combine(pc.ProgramFiles, "Tonewave"));
        Pc.Write(Path.Combine(common, "Tonewave", "plug.dll"), "d");
        pc.Set(@"Software\Tonewave", "Theme", "dark");
        using (Registry.CurrentUser.CreateSubKey(pc.KeyPath + @"\Software\Quietgone")) { }   // an empty key of another removed program
        pc.Set("Run", "TonewaveHelper", "\"" + Path.Combine(gone, "helper.exe") + "\"");
        // Alive: an installed program (by name and folder), a publisher with a program here, and Windows' own names.
        Pc.Write(Path.Combine(pc.ProgramFiles, "Other App", "other.exe"));
        Pc.Write(Path.Combine(pc.AppData, "OtherApp", "s.ini"));
        Pc.Write(Path.Combine(pc.AppData, "Northwind", "x.ini"));
        Pc.Write(Path.Combine(pc.AppData, "Microsoft", "x.ini"));
        pc.Set(@"Software\Other App", "x", "1");
        var world = new HuntWorld(["Other App", "Player Nine"], ["Northwind"], [Path.Combine(pc.ProgramFiles, "Other App")]);
        TaskInfo[] tasks = [new(@"\Pocketsync Update", true, "\"" + Path.Combine(gone, "ps.exe") + "\" /check", false, false), new(@"\Microsoft\Windows\Thing", true, "\"" + Path.Combine(gone, "w.exe") + "\"", false, false)];

        var now = new LeftoverHunt(places, world, tasks, DateTime.UtcNow).Find(CancellationToken.None);
        check(now.All(f => f.Group == HuntGroup.Leave || f.Item.Kind == LeftoverKind.Task), $"Nothing changed in the last 30 days is offered ({string.Join(" | ", now.Where(f => f.Group != HuntGroup.Leave).Select(f => f.Item.Path))})");

        var hunt = new LeftoverHunt(places, world, tasks, DateTime.UtcNow.AddDays(60));
        var found = hunt.Find(CancellationToken.None);
        HuntFinding? At(string path) => found.FirstOrDefault(f => f.Item.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        check(At(Path.Combine(pc.Local, "Tonewave"))?.Group == HuntGroup.Safe && At(Path.Combine(pc.ProgramFiles, "Tonewave"))?.Group == HuntGroup.Safe
            && At(Path.Combine(pc.AppData, "Tonewave"))?.Group == HuntGroup.First && At(Path.Combine(common, "Tonewave"))?.Group == HuntGroup.First
            && At(pc.Hk + @"\Software\Tonewave")?.Group == HuntGroup.First && At(pc.Hk + @"\Software\Quietgone")?.Group == HuntGroup.Safe,
            $"Grouped by the written rule: caches/logs and empty = Safe, presets, settings and shared files = Check first ({string.Join(" | ", found.Select(f => f.Group + ":" + f.Item.Path))})");
        check(At(Path.Combine(pc.AppData, "Northwind"))?.Group == HuntGroup.Leave, "A folder of a publisher that still has a program installed is Leave alone");
        check(!found.Any(f => f.Item.Path.Contains("Other App", StringComparison.OrdinalIgnoreCase) || f.Item.Path.Contains("OtherApp", StringComparison.OrdinalIgnoreCase) || f.Item.Path.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) || f.Item.Path.Contains("Documents", StringComparison.OrdinalIgnoreCase)),
            "Never offered: an installed program's folder or key, Windows' own names, personal files");
        check(found.Any(f => f.Item.Kind == LeftoverKind.Task && f.Item.Path == @"\Pocketsync Update" && f.Group == HuntGroup.Safe) && !found.Any(f => f.Item.Path.StartsWith(@"\Microsoft\", StringComparison.Ordinal)),
            "A task outside Windows' folder whose program is gone is found; Windows' own tasks never");
        check(found.Where(f => f.Item.Path.Contains("Tonewave", StringComparison.OrdinalIgnoreCase)).Select(f => f.Program).Distinct().Count() == 1 && found.All(f => f.Inside.Length > 0 && f.Item.Why.Length > 0),
            "One program per name, and every row says what is inside and why");

        var search = hunt.Search("tonewave", CancellationToken.None);
        check(search.Any(f => f.Item.Kind == LeftoverKind.RunValue && f.Group == HuntGroup.Safe) && search.Count(f => f.Item.Kind == LeftoverKind.Folder) == 4 && search.Any(f => f.Item.Kind == LeftoverKind.RegistryKey),
            $"The search by name gathers folders, keys and the broken start-up entry ({search.Count})");
        check(hunt.Search("other app", CancellationToken.None).Where(f => f.Item.Kind == LeftoverKind.Folder).All(f => f.Group == HuntGroup.Leave), "Searching an installed program's name only shows Leave alone rows");
        check(hunt.Search("to", CancellationToken.None).Count == 0, "A search needs at least three letters");

        // Removal: backup first, the task through Windows' tool (a fake here), then Restore brings everything back.
        var calls = new List<string>();
        var oldTool = LeftoverRemover.TaskTool; var oldFile = LeftoverRemover.TaskFile;
        bool taskThere = true;
        string taskFile = Path.Combine(pc.Root, "Tasks", "Pocketsync Update");
        Pc.Write(taskFile, "<Task/>");
        LeftoverRemover.TaskTool = arguments => { calls.Add(string.Join(" ", arguments)); if (arguments[0] == "/Query") return taskThere ? 0 : 1; if (arguments[0] == "/Delete") taskThere = false; if (arguments[0] == "/Create") taskThere = true; return 0; };
        LeftoverRemover.TaskFile = _ => taskFile;
        try
        {
            var remover = new LeftoverRemover(Path.Combine(pc.Root, "Uninstall backups"), Path.Combine(pc.Root, "Logs", "uninstall.jsonl"), places, elevated: false);
            var chosen = found.Where(f => f.Group == HuntGroup.Safe).Select(f => f.Item).ToList();
            var report = remover.Remove("Tonewave", chosen);
            check(report.Failed == 0 && !Directory.Exists(Path.Combine(pc.Local, "Tonewave")) && !pc.KeyExists(@"Software\Quietgone") && !taskThere && Directory.Exists(Path.Combine(pc.AppData, "Tonewave"))
                && report.Outcomes is { } outcomes && chosen.All(item => outcomes.TryGetValue(item.Path, out var why) && why == null),
                $"Safe ones are removed (task too), each with its outcome; Check first ones stay ({report.Text} {string.Join("; ", report.Problems)})");
            var restored = remover.Restore(remover.Backups()[0].Folder);
            check(restored.Failed == 0 && File.Exists(Path.Combine(pc.Local, "Tonewave", "Cache", "a.bin")) && pc.KeyExists(@"Software\Quietgone") && taskThere && calls.Any(call => call.StartsWith("/Create", StringComparison.Ordinal)),
                $"Restore brings back folders, keys and the task ({string.Join("; ", restored.Problems)})");

            // The scan group: only Safe ones, never ticked; the clean hunts again and removes through the remover.
            var engine = new CleanupEngine([], dataDirectory: Path.Combine(pc.Root, "data"))
            {
                RemovedPrograms = token => new LeftoverHunt(places, world, [], DateTime.UtcNow.AddDays(60)).Find(token),
                RemoveLeftovers = (program, items) => remover.Remove(program, items),
            };
            var scan = engine.Scan(null, CancellationToken.None);
            var offered = scan.Items.Where(CleanupEngine.IsLeftover).ToList();
            check(offered.Count > 0 && offered.All(item => item.CategoryId == "RemovedPrograms" && !item.Selected) && !offered.Any(item => item.Path.Equals(Path.Combine(pc.AppData, "Tonewave"), StringComparison.OrdinalIgnoreCase))
                && ReviewCategory.SafetyOf("RemovedPrograms") == SafetyLevel.Advanced,
                $"The Risky scan group offers only the Safe ones, none ticked ({string.Join(" | ", offered.Select(item => item.Path))})");
            var result = engine.Clean(offered, null, CancellationToken.None);
            check(result.Deleted == offered.Count && !Directory.Exists(Path.Combine(pc.Local, "Tonewave")) && offered.All(item => item.Outcome == "Deleted"), $"Cleaning them removes them through the backup-first remover ({result.Deleted}/{offered.Count}: {string.Join(" | ", offered.Select(item => item.Path + " = " + item.Outcome))})");
        }
        finally { LeftoverRemover.TaskTool = oldTool; LeftoverRemover.TaskFile = oldFile; }
    }

    // Phase 4G: the one icon source and its choices, Store app groups. Fixtures only: no real icon, package or browser is read.
    internal static void RunIcons(string fixture, Action<bool, string> check)
    {
        string code = "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}";
        var places = new FakeIconPlaces();
        places.Exes[@"C:\Fx\Foo App"] = [(@"C:\Fx\Foo App\unins000.exe", 900), (@"C:\Fx\Foo App\crashhelper.exe", 800), (@"C:\Fx\Foo App\foo.exe", 10), (@"C:\Fx\Foo App\tool.exe", 50)];
        places.Installer[code] = @"C:\Windows\Installer\" + code + @"\product.ico";
        places.Shortcuts["Foo App"] = @"C:\Start\fixture-icon\Foo App.lnk";
        var foo = new InstalledProgram("k", code, "Foo App", "Foo", "1", 1, null, @"C:\Fx\Foo App", "\"C:\\Fx\\Foo App\\unins000.exe\" /S", false, false);
        var specs = ProgramIcons.ProgramSpecs(foo, places).ToList();
        check(specs.SequenceEqual([@"C:\Fx\Foo App\foo.exe,0", @"C:\Fx\Foo App\unins000.exe,0", places.Installer[code], places.Shortcuts["Foo App"]]),
            $"A program's icon is looked for in order: its main program file, its uninstaller, Windows Installer's saved icon, a Start menu shortcut ({string.Join(" | ", specs)})");
        check(ProgramIcons.ProgramSpecs(foo with { DisplayIcon = @"C:\Fx\listed.ico" }, places).First() == @"C:\Fx\listed.ico"
            && !ProgramIcons.ProgramSpecs(foo with { UninstallCommand = "MsiExec.exe /X" + code }, places).Any(spec => spec.Contains("MsiExec", StringComparison.OrdinalIgnoreCase)),
            "The icon it lists comes first; Windows' own uninstall helper never stands in for the program's icon");
        var oldPlaces = ProgramIcons.Places;
        ProgramIcons.Places = places;
        try { check(ReferenceEquals(ProgramIcons.ForProgram(foo), FixtureIcon) && ProgramIcons.ForProgram(foo with { Name = "Bar" }) == null, "The first spec that gives an icon wins; without one the letter tile stays"); }
        finally { ProgramIcons.Places = oldPlaces; }
        check(RealIconPlaces.Packed("{12345678-ABCD-EF01-2345-6789ABCDEF01}") == "87654321DCBA10FE32547698BADCFE10", "Windows Installer's packed product code is built group by group");

        // Store logos: the file nearest the tile, the unplated one first; high-contrast and light-theme copies are skipped.
        string[] files = ["Square44x44Logo.scale-100.png", "Square44x44Logo.scale-200.png", "Square44x44Logo.targetsize-48.png", "Square44x44Logo.targetsize-48_altform-unplated.png",
            "Square44x44Logo.targetsize-48_altform-lightunplated.png", "Square44x44Logo.scale-100_contrast-black.png", "Other.png"];
        check(Path.GetFileName(ProgramIcons.BestStoreLogo(@"C:\App", @"Assets\Square44x44Logo.png", 44, 48, files)) == "Square44x44Logo.targetsize-48_altform-unplated.png"
            && Path.GetFileName(ProgramIcons.BestStoreLogo(@"C:\App", @"Assets\Square44x44Logo.png", 44, 48, ["Square44x44Logo.scale-100.png", "Square44x44Logo.scale-200.png", "Square44x44Logo.scale-400.png"])) == "Square44x44Logo.scale-100.png"
            && ProgramIcons.BestStoreLogo(@"C:\App", @"Assets\Square44x44Logo.png", 44, 48, ["Other.png"]) == null,
            "A Store app's logo is the manifest's file nearest the tile's size, unplated first");

        // Extensions: the size nearest the tile (the larger of two as near), from the folder (Chromium) or inside the .xpi (Firefox family).
        using (var icons = System.Text.Json.JsonDocument.Parse("{\"16\":\"a.png\",\"48\":\"icons/b.png\",\"128\":\"c.png\"}"))
        using (var even = System.Text.Json.JsonDocument.Parse("{\"32\":\"x.png\",\"64\":\"y.png\"}"))
            check(ProgramIcons.BestExtensionIcon(icons.RootElement) == "icons/b.png" && ProgramIcons.BestExtensionIcon(even.RootElement) == "y.png", "An extension's icon is the size nearest the tile");
        string root = Path.Combine(fixture, "icons-" + Guid.NewGuid().ToString("N"));
        string chrome = Path.Combine(root, "User Data"), fox = Path.Combine(root, "Profiles");
        Pc.Write(Path.Combine(chrome, "Default", "Preferences"), "{}");
        string version = Path.Combine(chrome, "Default", "Extensions", new string('f', 32), "2.0_0");
        Pc.Write(Path.Combine(version, "manifest.json"), "{\"name\":\"Shiny\",\"version\":\"2.0\",\"icons\":{\"48\":\"img/48.png\",\"128\":\"img/128.png\"}}");
        string xpi = Path.Combine(fox, "p.default", "extensions", "shiny@example.xpi");
        Directory.CreateDirectory(Path.GetDirectoryName(xpi)!);
        using (var zip = System.IO.Compression.ZipFile.Open(xpi, System.IO.Compression.ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open())) writer.Write("{\"icons\":{\"32\":\"icons/i32.png\",\"48\":\"icons/i48.png\"}}");
        Pc.Write(Path.Combine(fox, "p.default", "extensions.json"), "{\"addons\":[{\"id\":\"shiny@example\",\"type\":\"extension\",\"location\":\"app-profile\",\"version\":\"1\",\"path\":" + System.Text.Json.JsonSerializer.Serialize(xpi) + ",\"defaultLocale\":{\"name\":\"Fox Shiny\"}}]}");
        var found = new BrowserExtensionFinder([new("Chrome", chrome, true, "chrome", null), new("Firefox", fox, false, "firefox", null)]).List();
        check(found.Single(e => e.Name == "Shiny").IconSpec == Path.Combine(version, "img", "48.png") && found.Single(e => e.Name == "Fox Shiny").IconSpec == "zip|" + xpi + "|icons/i48.png",
            $"An extension's own icon is found in its folder or inside its .xpi ({string.Join(" | ", found.Select(e => e.IconSpec))})");

        // Store app groups: Leave alone = your organization, Windows' own Store parts, or needed by another app; Check first = the rest; nothing is ticked.
        check(StoreAppRules.LeaveReason("Contoso.Notes_abc", false, false) == null && StoreAppRules.LeaveReason("Contoso.Notes_abc", true, false) == "Your organization installed it"
            && StoreAppRules.LeaveReason("Microsoft.DesktopAppInstaller_8wekyb3d8bbwe", false, false) is { } part && part.Contains("install") && StoreAppRules.LeaveReason("Contoso.Core_abc", false, true) == "Another app needs it",
            "A Store app is Leave alone only by the written rule");
        // Round 2 (owner's pick A): extras Windows puts on a new PC can be removed, everything else not left alone is "you may want to keep".
        check(StoreAppRules.GroupOf(new("Microsoft.BingWeather_4.0.0.0_x64__8wekyb3d8bbwe", "Weather", "", "", "")) == StoreGroup.Extra
            && StoreAppRules.GroupOf(new("Contoso.Notes_1.0.0.0_x64__abc", "Notes", "", "", "")) == StoreGroup.Keep
            && StoreAppRules.GroupOf(new("Microsoft.BingWeather_4.0.0.0_x64__8wekyb3d8bbwe", "Weather", "", "", "", LeaveReason: "Your organization installed it")) == StoreGroup.Leave,
            "Store app groups: the written extras list, then keep, and Leave alone always wins");
    }

    internal static void RunEngine(string fixture, Action<bool, string> check)
    {
        // Uninstall command lines are read the way Windows runs them.
        check(UninstallCommand.Split("\"C:\\Program Files\\Foo\\unins000.exe\" /SILENT") is { Exe: @"C:\Program Files\Foo\unins000.exe", Arguments: "/SILENT" }, "A quoted uninstall command splits into program and arguments");
        check(UninstallCommand.Split(@"C:\Program Files\Foo Bar\uninstall.exe --remove") is { Exe: @"C:\Program Files\Foo Bar\uninstall.exe", Arguments: "--remove" }, "An unquoted command with spaces ends at .exe");
        check(UninstallCommand.ForUninstall("MsiExec.exe", "/I{12345678-1234-1234-1234-123456789012}").Arguments == "/X{12345678-1234-1234-1234-123456789012}", "A Windows Installer entry is run as a removal (/X), like Settings > Apps");

        using var pc = new Pc(fixture, "engine");
        var (foo, other) = pc.Populate();

        // The programs list: Windows components, updates and Hush itself are never offered; a missing uninstaller is recognized.
        pc.Set(@"Uninstall\Visible", "DisplayName", "Visible App"); pc.Set(@"Uninstall\Visible", "UninstallString", Path.Combine(pc.Root, "gone", "unins.exe"));
        pc.Set(@"Uninstall\Visible", "Publisher", "Vis"); pc.Set(@"Uninstall\Visible", "EstimatedSize", 2048); pc.Set(@"Uninstall\Visible", "InstallDate", "20261101");
        pc.Set(@"Uninstall\Component", "DisplayName", "Windows Part"); pc.Set(@"Uninstall\Component", "SystemComponent", 1);
        pc.Set(@"Uninstall\Patch", "DisplayName", "Update for X"); pc.Set(@"Uninstall\Patch", "ParentKeyName", "X");
        pc.Set(@"Uninstall\Hush", "DisplayName", "Hush");
        pc.Set(@"Uninstall\{12345678-1234-1234-1234-123456789012}", "DisplayName", "Msi Thing"); pc.Set(@"Uninstall\{12345678-1234-1234-1234-123456789012}", "UninstallString", "MsiExec.exe /I{12345678-1234-1234-1234-123456789012}");
        var listed = new RegistryProgramSystem([pc.Hk + @"\Uninstall"]).List();
        var names = listed.Select(p => p.Name).ToHashSet();
        check(names.SetEquals(["Foo App 2.1 (x64)", "Visible App", "Msi Thing"]), $"Installed programs: components, updates and Hush itself are left out ({string.Join(", ", names)})");
        var visible = listed.Single(p => p.Name == "Visible App");
        check(visible.UninstallerMissing && visible.Bytes == 2048 * 1024 && visible.Installed == new DateTime(2026, 11, 1), "A program whose uninstaller file is gone is marked, with its size and date");
        check(!listed.Single(p => p.Name == "Msi Thing").UninstallerMissing, "A Windows Installer entry is never 'missing' (msiexec is Windows' own)");

        // Leftovers: Safe, Moderate and Deep find more and more; nothing another program uses, no personal file, no protected folder.
        var finder = new LeftoverFinder(pc.Places);
        var safe = finder.Find(foo, LeftoverDepth.Safe, [other], uninstallEntryLeft: false);
        var safePaths = safe.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        check(safePaths.SetEquals([Path.Combine(pc.ProgramFiles, "Foo App"), Path.Combine(pc.AppData, "Foo App"), Path.Combine(pc.Local, "Foo Software", "Foo App"), Path.Combine(pc.StartMenu, "Foo App.lnk")]) && safe.All(item => item.Safe),
            $"Safe finds its install folder, folders named like it, its publisher's folder for it and its shortcut ({string.Join(" | ", safePaths)})");
        var moderate = finder.Find(foo, LeftoverDepth.Moderate, [other], uninstallEntryLeft: false);
        var moderatePaths = moderate.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        check(moderatePaths.Contains(pc.Hk + @"\Software\Foo Software\Foo App") && moderatePaths.Contains(pc.Hk + @"\Software\Foo Software") && moderatePaths.Contains(pc.Hk + @"\Run|FooTray")
            && !moderatePaths.Contains(pc.Hk + @"\Run|OtherTray") && moderate.Where(item => !safePaths.Contains(item.Path)).All(item => !item.Safe),
            "Moderate adds its registry settings, its publisher's key (nothing else of that publisher is installed) and its broken start-up entry, none of them ticked");
        var deep = finder.Find(foo, LeftoverDepth.Deep, [other], uninstallEntryLeft: true);
        var deepPaths = deep.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        check(deepPaths.Contains(pc.Hk + @"\Software\FooAppHelper") && deepPaths.Contains(Path.Combine(pc.Local, "FooAppUpdater")) && deepPaths.Contains(foo.Id), "Deep adds partial name matches; a leftover Uninstall entry is offered");
        check(!deepPaths.Any(path => path.Contains("Other App", StringComparison.OrdinalIgnoreCase) || path.Contains("Other Vendor", StringComparison.OrdinalIgnoreCase) || path.Contains("Documents", StringComparison.OrdinalIgnoreCase))
            && !deepPaths.Contains(pc.ProgramFiles) && !deepPaths.Contains(pc.AppData) && !deepPaths.Contains(pc.Hk + @"\Software"),
            "Never offered: another installed program's folder or keys, personal files, the place roots themselves");
        // The publisher's folder/key is never offered while another program of that publisher is installed.
        var sibling = other with { Publisher = "Foo Software, Inc.", Id = "x" };
        check(!finder.Find(foo, LeftoverDepth.Moderate, [sibling], false).Any(item => item.Path.EndsWith(@"\Foo Software", StringComparison.OrdinalIgnoreCase)), "A publisher's folder or key stays while another of its programs is installed");

        // Remove with a backup, then restore it exactly.
        string backups = Path.Combine(pc.Root, "Uninstall backups"), log = Path.Combine(pc.Root, "Logs", "uninstall.jsonl");
        var remover = new LeftoverRemover(backups, log, pc.Places, elevated: false);
        var chosen = moderate.Where(item => !item.Path.EndsWith(@"\Foo Software", StringComparison.OrdinalIgnoreCase) || item.Kind != LeftoverKind.RegistryKey).ToList();
        var report = remover.Remove("Foo App", chosen);
        check(report.Failed == 0 && report.Removed == chosen.Count && !Directory.Exists(Path.Combine(pc.ProgramFiles, "Foo App")) && !Directory.Exists(Path.Combine(pc.AppData, "Foo App"))
            && !pc.KeyExists(@"Software\Foo Software\Foo App") && pc.Get("Run", "FooTray") == null && pc.Get("Run", "OtherTray") != null && File.Exists(Path.Combine(pc.Documents, "Foo App notes.txt")),
            $"Chosen leftovers are removed, nothing else ({report.Text} {string.Join("; ", report.Problems)})");
        check(report.BackupFolder is { } folder && File.Exists(Path.Combine(folder, "files.zip")) && File.Exists(Path.Combine(folder, "manifest.json")) && File.ReadAllLines(log).Length == chosen.Count, "Everything removed was backed up first and each item is logged");
        var kept = remover.Backups();
        check(kept.Count == 1 && kept[0].Program == "Foo App" && !kept[0].Restored, "The backup is listed for restoring");
        var restored = remover.Restore(kept[0].Folder);
        check(restored.Failed == 0 && File.ReadAllText(Path.Combine(pc.AppData, "Foo App", "settings.ini")) == "theme=dark" && File.Exists(Path.Combine(pc.ProgramFiles, "Foo App", "foo.exe"))
            && pc.Get(@"Software\Foo Software\Foo App", "Window") as string == "1" && (pc.Get("Run", "FooTray") as string ?? "").Contains("tray.exe"),
            $"Restore puts back files, registry settings and start-up entries ({string.Join("; ", restored.Problems)})");
        check(remover.Backups()[0].Restored, "A restored backup says so");
        bool refused = false;
        try { remover.Restore(pc.Root); } catch (IOException) { refused = true; }
        check(refused, "Restore refuses a folder that is not one of Hush's backups");
        remover.DeleteBackup(kept[0].Folder);
        check(remover.Backups().Count == 0, "A backup can be deleted");

        // Shredder: overwrite and delete; refuse drive roots and protected folders; wipe free space leaves no file.
        string secret = Path.Combine(pc.Root, "shred", "secret.txt");
        Pc.Write(secret, new string('s', 300_000));
        Pc.Write(Path.Combine(pc.Root, "shred", "sub", "b.txt"), "b");
        var shred = Shredder.Shred([Path.Combine(pc.Root, "shred"), Path.GetPathRoot(pc.Root)!, pc.Documents], [pc.Documents], null, CancellationToken.None);
        check(shred.Files == 2 && shred.Failed == 0 && !Directory.Exists(Path.Combine(pc.Root, "shred")) && shred.Problems.Count == 2 && Directory.Exists(pc.Documents),
            $"Shred overwrites and deletes the chosen folder and refuses a whole drive and a protected folder ({string.Join("; ", shred.Problems)})");
        string wipe = Path.Combine(pc.Root, "wipe");
        long written = Shredder.WipeFreeSpace(wipe, null, CancellationToken.None, limit: 3 << 20);
        check(written == 3 << 20 && Directory.GetFiles(wipe).Length == 0, "Wipe free space writes, then leaves no file behind");

        // Browser extensions: a Chromium profile (store, component, policy) and a Firefox profile (user, built-in).
        string chrome = Path.Combine(pc.Root, "Chrome", "User Data"), profile = Path.Combine(chrome, "Default");
        string idA = new('a', 32), idB = new('b', 32), idC = new('c', 32);
        Pc.Write(Path.Combine(profile, "Preferences"), "{\"extensions\":{\"settings\":{\"" + idB + "\":{\"location\":5},\"" + idC + "\":{\"location\":6}}}}");
        Pc.Write(Path.Combine(profile, "Extensions", idA, "1.2_0", "manifest.json"), "{\"name\":\"__MSG_appName__\",\"version\":\"1.2\",\"default_locale\":\"en\"}");
        Pc.Write(Path.Combine(profile, "Extensions", idA, "1.2_0", "_locales", "en", "messages.json"), "{\"appName\":{\"message\":\"Tab Tidy\"}}");
        Pc.Write(Path.Combine(profile, "Extensions", idB, "1.0", "manifest.json"), "{\"name\":\"Built In\",\"version\":\"1.0\"}");
        Pc.Write(Path.Combine(profile, "Extensions", idC, "2.0", "manifest.json"), "{\"name\":\"Company Tool\",\"version\":\"2.0\"}");
        string fox = Path.Combine(pc.Root, "Firefox", "Profiles"), foxProfile = Path.Combine(fox, "abc.default-release"), xpi = Path.Combine(foxProfile, "extensions", "block@example.xpi");
        Pc.Write(xpi, "zip");
        Pc.Write(Path.Combine(foxProfile, "extensions.json"), "{\"addons\":[{\"id\":\"block@example\",\"type\":\"extension\",\"location\":\"app-profile\",\"version\":\"3.0\",\"path\":" + System.Text.Json.JsonSerializer.Serialize(xpi) + ",\"defaultLocale\":{\"name\":\"Blocker\"}},"
            + "{\"id\":\"builtin@mozilla\",\"type\":\"extension\",\"location\":\"app-system-defaults\",\"version\":\"1\",\"path\":\"x\",\"defaultLocale\":{\"name\":\"Built In Fox\"}}]}");
        var extensions = new BrowserExtensionFinder([new("Chrome", chrome, true, "chrome", null), new("Firefox", fox, false, "firefox", null)]).List();
        check(extensions.Select(e => e.Name).ToHashSet().SetEquals(["Tab Tidy", "Company Tool", "Blocker"]) && extensions.Single(e => e.Name == "Company Tool").ByPolicy && extensions.Single(e => e.Name == "Blocker").Profile == "default-release",
            $"Extensions per browser and profile: names from their locale, the browser's own components left out, policy ones marked ({string.Join(", ", extensions.Select(e => e.Name))})");
        var blocker = extensions.Single(e => e.Name == "Blocker");
        string extensionBackups = Path.Combine(pc.Root, "Extension backups");
        check(BrowserExtensionFinder.Remove(blocker, extensionBackups, _ => true) is { } open && open.Contains("open") && File.Exists(xpi), "A Firefox extension is never removed while the browser is open");
        check(BrowserExtensionFinder.Remove(blocker, extensionBackups, _ => false) == null && !File.Exists(xpi) && Directory.GetFiles(extensionBackups, "*.xpi", SearchOption.AllDirectories).Length == 1, "With the browser closed it is removed and a copy is kept");
        check(BrowserExtensionFinder.Remove(extensions.Single(e => e.Name == "Tab Tidy"), extensionBackups, _ => false) != null, "Hush never deletes a Chromium extension's files (the browser's own page does it)");
    }

    internal static void RunUi(CleanupEngine engine, string fixture, Action<bool, string> check)
    {
        using var pc = new Pc(fixture, "ui");
        var (foo, other) = pc.Populate();
        var programs = new FakePrograms(); programs.Installed.AddRange([foo, other, new("x2", "x2", "Zed Editor", "Zed", "0.9", 50 << 20, DateTime.Today, null, null, false, true)]);
        var store = new FakeStoreApps();
        var oldPrograms = MainWindow.ProgramSystemFactory; var oldPlaces = MainWindow.LeftoverPlacesFactory; var oldStore = MainWindow.StoreAppSystemFactory;
        MainWindow.ProgramSystemFactory = () => programs; MainWindow.LeftoverPlacesFactory = () => pc.Places; MainWindow.StoreAppSystemFactory = () => store;
        var window = new MainWindow(engine, preferencesPath: Path.Combine(pc.Root, "data", "preferences.json")) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var root = (FrameworkElement)window.Content;
            T Find<T>(string name) where T : class => (T)window.FindName(name);
            void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            check(Find<Button>("ToolsButton").IsVisible, "Pro mode shows the Tools icon in the header");
            Click("ToolsButton");
            UiLayoutChecks.PumpUntil(() => !window.IsPageTransitioning); UiLayoutChecks.Wait(300);
            // One screen (owner, November 21, 2026): the rail (Overview first, then the ten tools) is always on the left; Tools opens on the Overview, which names
            // at most three things worth a look and reads nothing; the window keeps its one 920 size.
            var card = Find<Expander>("ToolsProgramsSection");
            var tiles = Find<ItemsControl>("ToolTiles");
            check(window.ToolsHomeShown && tiles.IsVisible && tiles.Items.Count == 7 && window.ToolRail[0].Key == "Overview" && window.ToolRail[0].Open
                && Find<FrameworkElement>("ToolsOverview").IsVisible && window.ToolSuggestions.Count is > 0 and <= 3 && !card.IsVisible
                && window.ProgramRows.Count == 0 && window.StoreAppRows.Count == 0 && window.MaxWidth <= 921,
                $"Tools opens on the Overview with the rail at the left ({tiles.Items.Count} entries, {window.ToolSuggestions.Count} suggestions) and reads nothing");
            var programsSuggestion = UiLayoutChecks.Descendants<Button>(Find<ItemsControl>("ToolsSuggestions")).Single(button => (button.Tag as Suggestion)?.Key == "Programs");
            programsSuggestion.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            UiLayoutChecks.PumpUntil(() => window.ProgramRows.Count == 3);
            check(Find<Grid>("ToolsPage").IsVisible && card.IsVisible && window.OpenTool == "Programs" && !Find<FrameworkElement>("ToolsOverview").IsVisible && window.MaxWidth <= 921
                && window.ToolRail.Single(entry => entry.Open).Key == "Apps" && !Find<Expander>("ToolsStoreSection").IsVisible && window.StoreAppRows.Count == 0,
                "A suggestion opens its tool in the card beside the rail (only it is read), Programs is marked, and the window stays 920 wide");
            // Round 3 (owner's pick "Follow", December 14, 2026): one glass bar with two levels. Each category tab is as wide as its icon and name plus equal
            // padding, the open one sits on the pill with the underline, and its tools sit in the slim row centred right under it (kept inside the bar);
            // the tool's own views and sorting are small menus, so only these two levels show as bars.
            {
                UiLayoutChecks.Wait(700); UiLayoutChecks.Layout(root, new Size(920, 820));   // the spring (600 ms) has landed
                var bar = UiLayoutChecks.Descendants<FollowBar>(Find<Border>("ToolsBar")).Single();
                var strips = UiLayoutChecks.Descendants<StretchTabs>(bar).ToList();
                var tabs = strips[0]; var row = Find<FrameworkElement>("ToolsSubRow");
                var slot = tabs.SelectedSlot ?? Rect.Empty;
                double tabCentre = tabs.TranslatePoint(new Point(slot.X + slot.Width / 2, 0), bar).X;
                double rowCentre = bar.RowOffset + row.ActualWidth / 2;
                bool centred = Math.Abs(rowCentre - tabCentre) < 1 || Math.Abs(bar.RowOffset) < 0.5 || Math.Abs(bar.RowOffset + row.ActualWidth - bar.ActualWidth) < 0.5;
                var cells = UiLayoutChecks.Descendants<ContentPresenter>(tabs).Where(cell => System.Windows.Media.VisualTreeHelper.GetParent(cell) == tabs).ToList();
                bool equalPadding = cells.All(cell => cell.ActualWidth - ((FrameworkElement)((Button)System.Windows.Media.VisualTreeHelper.GetChild(cell, 0)).Content).ActualWidth is double room && Math.Abs(room - 2 * tabs.UsedPadding) < 1)
                    && tabs.UsedPadding == 18 && cells.Select(cell => cell.ActualWidth).Distinct().Count() > 2;
                int bars = UiLayoutChecks.Descendants<SegmentPanel>(Find<Grid>("ToolsPage")).Count(panel => panel.IsVisible) + strips.Count(strip => strip.IsVisible);
                string viewShown = Find<ChoiceMenu>("ProgramsViewTabs").Value, sortShown = Find<ChoiceMenu>("ProgramsSortBar").Value;
                check(tabs.SelectedIndex == 1 && Math.Abs(tabs.PillLeft - slot.X) < 0.5 && Math.Abs(tabs.PillRight - slot.Right) < 0.5
                    && centred && equalPadding && tabs.ActualHeight == 32 && Find<Border>("ToolSubTrack").ActualHeight == Find<Border>("ModePill").ActualHeight
                    && window.ToolSubTabsShown.Select(sub => sub.Key).SequenceEqual(["Programs", "Store", "Extensions", "Updates"]) && Find<ItemsControl>("ToolSubTabs").IsVisible
                    && viewShown.StartsWith("Installed", StringComparison.Ordinal) && sortShown == "Size" && bars == 2,
                    $"Apps sits on the header's pill (32 DIP, no underline), its four tools in the slim row under it (tab centre {tabCentre:0.#}, row centre {rowCentre:0.#}), every tab is its text plus {tabs.UsedPadding:0.#} DIP each side, Programs' views and sort are menus ({bars} bars; {viewShown} / {sortShown})");
                // One selection look (owner, December 15, 2026: "all selection bars the same as the top selection bar"; owner's pick A, two capsules): each
                // level is its own capsule and is compared with its twin in the header: level one with the tab bar, level two with Simple | Expert. Same track
                // (fill, edge, padding, corner), same pill brushes, same pill height, same text size, concentric corners, one icon kind at 1.5 stroke.
                {
                    var header = Find<Border>("TabBar"); var headerPill = Find<Border>("TabPill"); var mode = Find<Border>("ModePill"); var modePill = Find<Border>("ModeThumb");
                    var sub = strips[1];
                    static bool Concentric(Border track, double pill) => Math.Abs(track.CornerRadius.TopLeft - (pill / 2 + track.Padding.Left + track.BorderThickness.Left)) < 0.01;
                    static bool SameTrack(Border track, Border twin) => track.Background == twin.Background && track.BorderBrush == twin.BorderBrush && track.BorderThickness == twin.BorderThickness
                        && track.Padding == twin.Padding && track.CornerRadius == twin.CornerRadius;
                    System.Windows.Shapes.Path IconOf(StretchTabs strip) => UiLayoutChecks.Descendants<System.Windows.Shapes.Path>(strip).First(path => path.Name == "Icon" && path.IsVisible);
                    TextBlock LabelOf(StretchTabs strip) => UiLayoutChecks.Descendants<TextBlock>(strip).First(text => text.Name == "Label");
                    var fails = new List<string>();
                    if (!Concentric(header, headerPill.Height) || !Concentric(mode, modePill.Height)) fails.Add("the header's own corners");
                    foreach (var (track, twin) in new[] { (Find<Border>("ToolsTabsTrack"), header), (Find<Border>("TweaksTabsTrack"), header), (Find<Border>("ToolSubTrack"), mode), (Find<Border>("StartupTabsBar"), mode) })
                        if (!SameTrack(track, twin)) fails.Add(track.Name + " is not the same track as " + twin.Name);
                    if (tabs.ActualHeight != headerPill.Height || sub.ActualHeight != modePill.Height) fails.Add($"pill heights {tabs.ActualHeight}/{sub.ActualHeight}, header {headerPill.Height}/{modePill.Height}");
                    if (tabs.PillBrush != headerPill.Background || tabs.PillEdge != headerPill.BorderBrush || sub.PillBrush != modePill.Background || sub.PillEdge != modePill.BorderBrush) fails.Add("pill colours differ from the header's");
                    if (!Concentric(Find<Border>("ToolsTabsTrack"), tabs.ActualHeight) || !Concentric(Find<Border>("ToolSubTrack"), sub.ActualHeight)) fails.Add("corners not concentric");
                    if (LabelOf(tabs).FontSize != Find<Button>("HomeTabButton").FontSize || LabelOf(sub).FontSize != Find<Button>("SimpleModeButton").FontSize) fails.Add("text sizes");
                    if (tabs.Moving || sub.Moving) fails.Add("a resting pill is still drawn in pieces (the header's is one shape)");
                    var bigIcon = IconOf(tabs); var smallIcon = IconOf(sub);
                    if (bigIcon.StrokeThickness != smallIcon.StrokeThickness || bigIcon.Stretch != System.Windows.Media.Stretch.Uniform || smallIcon.Stretch != System.Windows.Media.Stretch.Uniform) fails.Add("icons differ in kind or stroke");
                    check(fails.Count == 0, "Each bar level is its header twin (tab bar, Simple | Expert): track, pill, colours, corners, text, icons: " + (fails.Count == 0 ? "all match" : string.Join("; ", fails)));
                }
                // At 800 wide the longest row of tools (Performance) still fits inside the bar.
                window.ShowTool("Performance"); UiLayoutChecks.Layout(root, new Size(800, 820)); UiLayoutChecks.Wait(700);
                check(row.ActualWidth <= bar.ActualWidth + 0.5 && bar.RowOffset >= -0.5 && bar.RowOffset + row.ActualWidth <= bar.ActualWidth + 0.5 && bar.ActualWidth <= 800,
                    $"At 800 wide the bar ({bar.ActualWidth:0} DIP, padding {tabs.UsedPadding:0.#}) and Performance's five tools ({row.ActualWidth:0} DIP at {bar.RowOffset:0.#}) fit");
                if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string barShots)
                    foreach (string tool in new[] { "Disk", "RamLeaks" })
                    {
                        window.ShowTool(tool); UiLayoutChecks.Wait(700);
                        for (int theme = 0; theme < 2; theme++)
                        {
                            UiLayoutChecks.Layout(root, new Size(920, 820)); UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(barShots, $"follow-tools-{tool}-{(theme == 0 ? "evening" : "morning")}.png"));
                            window.ToggleTheme(); UiLayoutChecks.Wait(600);
                        }
                    }
                window.ShowTool("Programs"); UiLayoutChecks.Layout(root, new Size(920, 820)); UiLayoutChecks.Wait(700);
            }
            check(Find<TextBlock>("ProgramsSummary").Text.StartsWith("3 programs installed") && window.ProgramRows.Single(r => r.Name == "Zed Editor").ActionLabel == "Remove leftovers",
                "Opening Programs lists them; one whose uninstaller is gone offers Remove leftovers");
            // Owner's pick: largest first, with a switch to name or date installed.
            var list = Find<ItemsControl>("ProgramsList");
            var bySize = list.Items.Cast<ProgramRow>().Select(row => row.Program.Bytes).ToList();
            check(window.ProgramsSort == "size" && bySize.SequenceEqual(bySize.OrderByDescending(bytes => bytes)) && list.Items.Cast<ProgramRow>().First().Share == 1,
                "Programs are listed largest first, the largest with a full size bar");
            Click("SortByNameButton");
            var names = list.Items.Cast<ProgramRow>().Select(row => row.Name).ToList();
            check(window.ProgramsSort == "name" && names.SequenceEqual(names.OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)), "The sort switch orders them by name");
            Click("SortBySizeButton");
            check(window.ProgramRows.All(row => !row.HasIcon && row.TileBrush is System.Windows.Media.SolidColorBrush) && ReferenceEquals(ProgramIcons.TileFor("Zed Editor"), ProgramIcons.TileFor("Zed Editor")),
                "A program without a readable icon gets a letter tile in a color that always follows its name");
            // Phase 4C: the Removed programs tab (icon tabs, owner's pick A) reads only when opened; one row per removed program, closed, nothing ticked.
            Pc.Write(Path.Combine(pc.Local, "Gonething", "Cache", "x.bin"), "c");
            Pc.Write(Path.Combine(pc.AppData, "Gonething", "presets.dat"), "p");
            var oldHunt = MainWindow.LeftoverHuntFactory;
            MainWindow.LeftoverHuntFactory = _ => new LeftoverHunt(new LeftoverPlaces([pc.Local, pc.AppData], [], [], [], [pc.Local, pc.AppData]), new HuntWorld(["Foo App", "Other App", "Zed Editor", "Foo Software"], [], []), [], DateTime.UtcNow.AddDays(60));
            try
            {
                check(window.ProgramsView == "installed" && Find<ItemsControl>("ProgramsViewTabs").Items.Count == 2 && window.HuntRows.Count == 0, "Programs opens on Installed; Removed programs reads nothing yet");
                window.ShowProgramsView("removed");
                UiLayoutChecks.PumpUntil(() => window.HuntRows.Count > 0 && !window.HuntBusy);
                var gonething = window.HuntRows.SingleOrDefault(row => row.Name == "Gonething");
                check(Find<FrameworkElement>("ProgramsRemovedView").IsVisible && !Find<FrameworkElement>("ProgramsInstalledView").IsVisible && gonething is { IsOpen: false, Checked: false } && gonething.Rows.Count == 2
                    && Find<SummaryCard>("HuntSummaryCard").Summary is { Safe.Count: 1, First.Count: 1 } && !Find<Button>("HuntRemoveButton").IsEnabled,
                    $"Removed programs shows one closed, unticked row per removed program and the summary ({string.Join(", ", window.HuntRows.Select(row => row.Name))})");
                Find<SummaryCard>("HuntSummaryCard").PressTick();
                check(gonething!.Checked == null && Find<Button>("HuntRemoveButton").IsEnabled && (string)Find<Button>("HuntRemoveButton").Content == "Remove 1 selected", "Tick the safe ones ticks only the Safe trace and enables Remove");
                if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string huntShots)
                {
                    gonething.IsOpen = true; UiLayoutChecks.Wait(700); Find<ScrollViewer>("ToolsScroll").ScrollToVerticalOffset(330); UiLayoutChecks.Wait(400);
                    UiLayoutChecks.Layout(root, new Size(920, 820)); UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(huntShots, "tools-removed-dark.png"));
                    window.ToggleTheme(); UiLayoutChecks.Wait(600);
                    UiLayoutChecks.Layout(root, new Size(920, 820)); UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(huntShots, "tools-removed-light.png"));
                    window.ToggleTheme(); UiLayoutChecks.Wait(500); gonething.IsOpen = false;
                }
                gonething.Checked = false;
                window.ShowProgramsView("installed");
            }
            finally { MainWindow.LeftoverHuntFactory = oldHunt; }
            // The 6-category pill bar swaps its category into the card, sub-tabs swap tools, and the choice is remembered for the next visit.
            // Phase 4G: Store apps in the Software Updates row style: own logo, size, a badge, Size / Name / Date, the summary card, one More menu.
            store.Apps.Add(new("Fabrikam.Paint_2.0.0.0_x64__xyz", "Fabrikam Paint", "Fabrikam", "2.0.0.0", @"C:\Program Files\WindowsApps\Fabrikam.Paint", 900L << 20, new DateTime(2026, 3, 1), @"C:\fixture-icon\Paint.targetsize-48.png"));
            store.Apps.Add(new("Contoso.Core_1.0.0.0_x64__abc", "Contoso Core", "Contoso", "1.0.0.0", @"C:\Program Files\WindowsApps\Contoso.Core", 20L << 20, new DateTime(2026, 11, 1), null, "Another app needs it"));
            store.Apps.Add(new("Microsoft.BingWeather_4.0.0.0_x64__8wekyb3d8bbwe", "Weather", "", "4.0.0.0", @"C:\Program Files\WindowsApps\Weather", 30L << 20));
            store.Apps.Add(new("Microsoft.WindowsMaps_1.0.0.0_x64__8wekyb3d8bbwe", "Maps", "", "1.0.0.0", @"C:\Program Files\WindowsApps\Maps", 60L << 20));
            store.Running.Add("Fabrikam.Paint_2.0.0.0_x64__xyz"); store.Running.Add("Contoso.Core_1.0.0.0_x64__abc");
            window.ShowTool("Store");
            UiLayoutChecks.PumpUntil(() => window.StoreAppRows.Count == 5);
            UiLayoutChecks.PumpUntil(() => window.StoreAppRows.Any(row => row.HasIcon));
            var storeList = Find<ItemsControl>("StoreAppsList");
            string Order() => string.Join(", ", storeList.Items.Cast<object>().Select(item => item is StoreGroupHead head ? "[" + head.Title + "]" : ((StoreAppRow)item).Name));
            check(window.StoreSort == "size" && Order() == "[You can remove these], Maps, Weather, [You may want to keep these], Fabrikam Paint, Contoso Notes, [Leave these alone], Contoso Core"
                && Find<FrameworkElement>("StoreSortBar").Visibility == Visibility.Visible && Find<FrameworkElement>("StoreLegend").IsVisible && window.FindName("StoreSummaryCard") == null
                && window.StoreAppRows.Single(row => row.Name == "Fabrikam Paint") is { HasIcon: true, Running: true } && !window.StoreAppRows.Single(row => row.Name == "Contoso Notes").HasIcon
                && storeList.Items.OfType<StoreGroupHead>().Single(head => head.Group == StoreGroup.Extra).RemoveAllVisibility == Visibility.Visible,
                $"Store apps (round 2, pick A): the three boxes, groups under plain labels, largest first inside each, own logo, running dot, nothing ticked ({Order()})");
            Click("StoreSortDateButton");
            check(Order().Contains("[You may want to keep these], Fabrikam Paint", StringComparison.Ordinal) && Order().EndsWith("[Leave these alone], Contoso Core", StringComparison.Ordinal), "The Date installed sort orders inside each group");
            Click("StoreSortSizeButton");
            var locked = window.StoreAppRows.Single(row => row.Name == "Contoso Core");
            var paint = window.StoreAppRows.Single(row => row.Name == "Fabrikam Paint");
            check(locked is { ChangeVisibility: Visibility.Collapsed, LockVisibility: Visibility.Visible, RunningVisibility: Visibility.Visible } && paint.ChangeVisibility == Visibility.Visible
                && window.StoreAppRows.Single(row => row.Name == "Contoso Notes").RunningVisibility == Visibility.Collapsed,
                "A Leave alone app shows its lock and reason and offers only Close; Close shows only while an app runs");
            _ = window.UninstallStoreAppAsync(locked); _ = window.ResetStoreAppAsync(locked);
            bool lockedRefused = store.Calls.Count == 0;
            UiLayoutChecks.Layout(root, new Size(920, 820)); UiLayoutChecks.Wait(200);
            var closeButton = UiLayoutChecks.Descendants<Button>(storeList).First(button => ReferenceEquals(button.Tag, paint) && (string)button.Content == "Close");
            closeButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible);
            bool askedClose = lockedRefused && Find<TextBlock>("ConsentTitle").Text == "Close Fabrikam Paint?" && store.Calls.Count == 0;
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => store.Calls.Count == 1);
            UiLayoutChecks.PumpUntil(() => !paint.Running);
            check(askedClose && store.Calls.SequenceEqual(["end Fabrikam Paint"]), "Close asks first, then closes only that app (through the fake)");
            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string storeShots)
            {
                UiLayoutChecks.Wait(600); Find<ScrollViewer>("ToolsScroll").ScrollToVerticalOffset(330); UiLayoutChecks.Wait(400);
                UiLayoutChecks.Layout(root, new Size(920, 820)); UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(storeShots, "tools-store-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(600);
                UiLayoutChecks.Layout(root, new Size(920, 820)); UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(storeShots, "tools-store-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }
            UiLayoutChecks.Layout(root, new Size(920, 820)); UiLayoutChecks.Wait(200);
            var removeAll = UiLayoutChecks.Descendants<Button>(storeList).First(button => button.Tag is StoreGroupHead { Group: StoreGroup.Extra });
            removeAll.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible); UiLayoutChecks.Wait(340);
            bool listed = Find<TextBlock>("ConsentTitle").Text == "Remove 2 apps?" && store.Calls.Count == 1;
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => Find<TextBlock>("StoreAppsStatus").Text.StartsWith("Removed", StringComparison.Ordinal));
            check(listed && store.Calls.Skip(1).Order().SequenceEqual(["uninstall Maps", "uninstall Weather"]) && Find<TextBlock>("StoreAppsStatus").Text == "Removed 2 of 2 apps."
                && window.StoreAppRows.Count == 3, "Remove all asks once, naming the extras, removes only them (through the fake) and says how many");
            check(Find<Expander>("ToolsStoreSection").IsVisible && !card.IsVisible && window.ToolRail.Single(entry => entry.Open).Key == "Apps"
                && window.ToolSubTabsShown.Single(sub => sub.Open).Key == "Store"
                && Preferences.Load(Path.Combine(pc.Root, "data", "preferences.json")).LastTool == "Store",
                "A tool opens its parent category pill and sub-tab, and the choice is remembered");
            // Owner, November 21, 2026: the highlight lands exactly on the entry even when the click arrives during the button's press shrink (Phase 11: the
            // connected bar's folder tab lands on the Registry cell, the fifth of seven).
            var railPanel = UiLayoutChecks.Descendants<StretchTabs>(tiles).Single();
            var registryButton = UiLayoutChecks.Descendants<Button>(tiles).Single(button => (button.Tag as TweaksTab)?.Key == "Registry");
            registryButton.RenderTransformOrigin = new Point(0.5, 0.5);
            registryButton.RenderTransform = new System.Windows.Media.ScaleTransform(0.9, 0.9);
            window.ShowTool("Registry");
            UiLayoutChecks.Wait(700);
            var registrySlot = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot((FrameworkElement)System.Windows.Media.VisualTreeHelper.GetParent(registryButton));
            check(railPanel.SelectedIndex == 4 && Math.Abs(railPanel.PillLeft - registrySlot.X) < 0.5 && Math.Abs(railPanel.PillRight - registrySlot.Right) < 0.5,
                $"The pill lands exactly on the entry even while its button is pressed ({railPanel.PillLeft:0.#}-{railPanel.PillRight:0.#} vs {registrySlot.X:0.#}-{registrySlot.Right:0.#})");
            registryButton.RenderTransform = System.Windows.Media.Transform.Identity;
            // Browser extensions (owner, November 20, 2026: the Software Updates layout): one icon tab per browser with its count; a tab shows only its browser.
            string uiChrome = Path.Combine(pc.Root, "UiChrome", "User Data"), uiFox = Path.Combine(pc.Root, "UiFirefox", "Profiles"), uiXpi = Path.Combine(uiFox, "p.default", "extensions", "saver@example.xpi");
            Pc.Write(Path.Combine(uiChrome, "Default", "Preferences"), "{}");
            Pc.Write(Path.Combine(uiChrome, "Default", "Extensions", new string('d', 32), "1.0_0", "manifest.json"), "{\"name\":\"Page Saver\",\"version\":\"1.0\"}");
            Pc.Write(Path.Combine(uiChrome, "Default", "Extensions", new string('e', 32), "1.0_0", "manifest.json"), "{\"name\":\"Dark Pages\",\"version\":\"1.0\"}");
            Pc.Write(uiXpi, "zip");
            Pc.Write(Path.Combine(uiFox, "p.default", "extensions.json"), "{\"addons\":[{\"id\":\"saver@example\",\"type\":\"extension\",\"location\":\"app-profile\",\"version\":\"1\",\"path\":" + System.Text.Json.JsonSerializer.Serialize(uiXpi) + ",\"defaultLocale\":{\"name\":\"Fox Saver\"}}]}");
            var oldRoots = MainWindow.BrowserRootsFactory;
            MainWindow.BrowserRootsFactory = () => [new("Chrome", uiChrome, true, "chrome", null), new("Firefox", uiFox, false, "firefox", null)];
            try
            {
                window.ShowTool("Extensions");
                UiLayoutChecks.PumpUntil(() => window.ExtensionRows.Count == 3);
                var extensionView = (System.ComponentModel.ICollectionView)Find<ItemsControl>("ExtensionsList").ItemsSource;
                string firstBrowser = window.ExtensionTabs.FirstOrDefault()?.Key ?? "";
                check(window.ExtensionTabs.Select(tab => tab.Key).ToHashSet().SetEquals(["Chrome", "Firefox"]) && window.OpenExtensionTab == firstBrowser
                    && window.ExtensionTabs.Sum(tab => int.Parse(tab.Count)) == 3 && window.ExtensionTabs.All(tab => tab.IconGeometry != null)
                    && extensionView.Cast<ExtensionRow>().All(row => row.Extension.Browser == firstBrowser) && Find<FrameworkElement>("ExtensionTabsBar").Visibility == Visibility.Visible,
                    $"Browser extensions have an icon tab per browser with its count, and the open tab lists only that browser ({string.Join(", ", window.ExtensionTabs.Select(tab => tab.Key + " " + tab.Count))})");
                window.ShowExtensionTab(firstBrowser == "Chrome" ? "Firefox" : "Chrome");
                check(extensionView.Cast<ExtensionRow>().All(row => row.Extension.Browser == window.OpenExtensionTab) && extensionView.Cast<object>().Any(),
                    "Another tab shows that browser's extensions");
            }
            finally { MainWindow.BrowserRootsFactory = oldRoots; }
            var overviewEntry = UiLayoutChecks.Descendants<Button>(tiles).Single(button => (button.Tag as TweaksTab)?.Key == "Overview");
            overviewEntry.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            check(window.ToolsHomeShown && Find<FrameworkElement>("ToolsOverview").IsVisible && !Find<Expander>("ToolsExtensionsSection").IsVisible && Find<FrameworkElement>("ToolsTrayLine").IsVisible
                && window.ToolRail.Select(entry => entry.Key).SequenceEqual(["Overview", "Apps", "Storage", "Performance", "Registry", "Repair", "History"]),
                "The 7-category bar's Overview entry returns to the Overview, its tray showing its one plain line");
            Click("ToolsButton");
            check(window.ToolsHomeShown, "The Tools tab while on the Overview stays there");
            window.ShowTool("Programs"); Click("ToolsButton");
            check(window.ToolsHomeShown, "The Tools tab while a tool is open returns to the Overview");
            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string homeShots)
            {
                UiLayoutChecks.Wait(800); UiLayoutChecks.Layout(root, new Size(920, 820)); UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(homeShots, "tools-home-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(homeShots, "tools-home-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }
            window.ShowTool("Programs");
            UiLayoutChecks.Layout(root, new Size(920, 820));
            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string shots)
            {
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(shots, "tools-page-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(shots, "tools-page-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }

            // Uninstall Foo App: Prepare → its own uninstaller → leftovers (Moderate) → grouped review → remove with backup.
            window.OpenUninstall([foo]);
            UiLayoutChecks.Wait(400);
            check(window.UninstallPopupOpen && Find<TextBlock>("UninstallTitle").Text == "Uninstall Foo App 2.1 (x64)?" && Find<Button>("DepthModerateButton").Tag as string == "On"
                && Find<Button>("UninstallActionButton").Content as string == "Uninstall" && Find<Button>("UninstallCancelButton").Content as string == "Cancel", "The popup opens on Prepare, Moderate chosen, action left and Cancel right");
            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string prepareShots) UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(prepareShots, "uninstall-prepare-dark.png"));
            _ = window.PressUninstallAction();
            UiLayoutChecks.PumpUntil(() => window.LeftoverGroupRows.Count > 0);
            UiLayoutChecks.Wait(200);
            var groups = window.LeftoverGroupRows;
            check(programs.Runs == 1 && groups.Select(g => g.Name).SequenceEqual(["Files and folders", "Registry keys", "Startup entries"]) && groups.All(g => !g.IsOpen),
                $"After its uninstaller, leftovers are grouped by kind, closed ({string.Join(", ", groups.Select(g => g.Name))})");
            check(groups[0].Rows.All(r => r.Checked == r.Item.Safe) && groups[0].Checked == null && groups[1].Checked == false && groups[2].Checked == false,
                "Only clear matches start ticked: its own folders and shortcut yes, its publisher's folder, registry and start-up entries no (so Files is mixed)");
            groups[1].Checked = true;
            check(groups[1].Rows.All(r => r.Checked) && groups[1].Checked == true, "A group's own tick ticks its whole group");
            groups[1].Rows[0].Checked = false;
            check(groups[1].Checked == null, "Clearing one row makes the group's tick mixed");
            groups[0].IsOpen = true; UiLayoutChecks.Wait(400);
            check(Find<Button>("UninstallActionButton").Content as string == "Remove selected" && Find<Button>("UninstallCancelButton").Content as string == "Keep them", "Review: Remove selected (left), Keep them (right)");
            UiLayoutChecks.Layout(root, new Size(920, 820));
            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string reviewShots)
            {
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(reviewShots, "uninstall-review-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(reviewShots, "uninstall-review-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }
            _ = window.PressUninstallAction();
            UiLayoutChecks.PumpUntil(() => Find<Button>("UninstallActionButton").Content as string == "Done");
            check(!Directory.Exists(Path.Combine(pc.ProgramFiles, "Foo App")) && Directory.Exists(Path.Combine(pc.ProgramFiles, "Other App")) && window.UninstallStatusText.StartsWith("Removed"),
                $"Remove takes only what was ticked and reports it ({window.UninstallStatusText})");
            check(Find<StackPanel>("BackupsPanel").Visibility == Visibility.Visible && Directory.Exists(Path.Combine(pc.Root, "data", "Uninstall backups")), "The backup shows up under the Programs card");
            _ = window.PressUninstallAction();
            UiLayoutChecks.PumpUntil(() => !window.UninstallPopupOpen);

            // An uninstaller that hands over to another window: Hush waits for Continue, and never looks for leftovers of a program that is still installed.
            programs.HandsOver = true;
            window.OpenUninstall([other]);
            UiLayoutChecks.Wait(300);
            _ = window.PressUninstallAction();
            UiLayoutChecks.PumpUntil(() => Find<Button>("UninstallActionButton").Content as string == "Continue");
            _ = window.PressUninstallAction();
            UiLayoutChecks.PumpUntil(() => Find<Button>("UninstallActionButton").Content as string == "Done");
            check(window.UninstallStatusText.Contains("still installed") && Directory.Exists(Path.Combine(pc.ProgramFiles, "Other App")), "Still installed after Continue: nothing is searched or offered");
            _ = window.PressUninstallAction();
            UiLayoutChecks.PumpUntil(() => !window.UninstallPopupOpen);

            // Simple mode hides Tools and leaves the page.
            window.SetProMode(false);
            UiLayoutChecks.PumpUntil(() => !window.IsPageTransitioning); UiLayoutChecks.Wait(300);
            check(!Find<Button>("ToolsButton").IsVisible && !Find<Grid>("ToolsPage").IsVisible, "Simple mode hides the Tools icon and leaves the Tools page");
            window.SetProMode(true);
        }
        finally
        {
            window.Close();
            MainWindow.ProgramSystemFactory = oldPrograms; MainWindow.LeftoverPlacesFactory = oldPlaces; MainWindow.StoreAppSystemFactory = oldStore;
        }
    }
}
