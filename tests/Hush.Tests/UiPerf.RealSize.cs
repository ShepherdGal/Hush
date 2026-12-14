using System.IO;
using System.Windows;
using System.Windows.Controls;
using Hush;

// Phase 7 (December 14, 2026): `--ui-perf` with lists as long as a real PC's. The small test fakes (three programs, one Store app, two updates) hid what the
// person feels: a long list arriving, a search box that rebuilds the list on every letter, a sub-tab change. Everything here is made up and lives in the run's
// own throw-away fixture folder; nothing on this PC is read, changed, uninstalled or updated.
internal static partial class UiPerf
{
    internal const int ManyPrograms = 300, ManyRemoved = 200, ManyStoreApps = 80, ManyServices = 80, ManyUpdates = 40, ManyExtensions = 30, ManyCleans = 120;

    private static readonly string[] FirstWords = ["Amber", "Birch", "Cedar", "Delta", "Ember", "Fjord", "Grove", "Harbor", "Indigo", "Juniper", "Kestrel", "Lumen", "Meadow", "Nimbus", "Orchard", "Pebble", "Quartz", "Rowan", "Summit", "Tundra"];
    private static readonly string[] SecondWords = ["Notes", "Player", "Studio", "Viewer", "Sync", "Mail", "Editor", "Capture", "Reader", "Backup", "Launcher", "Monitor", "Converter", "Recorder", "Toolkit"];
    private static string MadeUpName(int index) => $"{FirstWords[index % FirstWords.Length]} {SecondWords[index / FirstWords.Length % SecondWords.Length]}" + (index >= 300 ? " " + (index / 300 + 1) : "");

    private sealed class ManyUpdatesFake : ISoftwareUpdater
    {
        public bool Available => true;
        public Task<IReadOnlyList<AppUpdate>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<AppUpdate>>(
            Enumerable.Range(0, ManyUpdates).Select(i => new AppUpdate(MadeUpName(i * 7), "Fixture." + i, $"{1 + i % 5}.{i % 10}", $"{1 + i % 5}.{i % 10 + 1}", "winget")).ToList());
        public Task<UpdateResult> UpdateAsync(AppUpdate update, CancellationToken token) => Task.FromResult(new UpdateResult(true, "Updated to " + update.Available + "."));
    }

    private static void InstallRealSizeLists(string fixture)
    {
        // 300 installed programs: two in three with their own icon (the fixture picture), sizes from 1 MB to 4 GB, a few with a missing uninstaller.
        var programs = new ToolsChecks.FakePrograms();
        for (int i = 0; i < ManyPrograms; i++)
            programs.Installed.Add(new($@"HKLM\SOFTWARE\Fixture\Uninstall\P{i}", "P" + i, MadeUpName(i), FirstWords[i % FirstWords.Length] + " Software", $"{1 + i % 9}.{i % 10}.{i % 7}",
                (i * 7919L % 4000 + 1) << 20, new DateTime(2024, 1, 1).AddDays(i * 3), null, "fixture", i % 2 == 0, i % 37 == 0, i % 3 != 0 ? @"C:\fixture-icon\program.ico" : null));
        MainWindow.ProgramSystemFactory = () => programs;

        var store = new ToolsChecks.FakeStoreApps();
        store.Apps.Clear();
        for (int i = 0; i < ManyStoreApps; i++)
            store.Apps.Add(new($"Fixture.App{i}_1.0.0.0_x64__abc", MadeUpName(i * 3 + 1) + " App", FirstWords[i % FirstWords.Length] + " Apps", $"{1 + i % 4}.{i % 10}.0.0", @"C:\Program Files\WindowsApps\Fixture.App" + i,
                (i * 104729L % 900 + 1) << 20, new DateTime(2025, 1, 1).AddDays(i * 5), i % 4 != 0 ? @"C:\fixture-icon\App.targetsize-48.png" : null, i % 9 == 0 ? "Another app needs it" : null));
        MainWindow.StoreAppSystemFactory = () => store;

        // 80 services: every service of the curated list, filled up with services whose program file is gone (the "left behind" kind).
        var services = ServiceChecks.BigPc();
        for (int i = 0; services.All.Count < ManyServices; i++)
        {
            string gone = $@"C:\Program Files\Removed Vendor {i}\agent{i}.exe";
            services.Missing.Add(gone);
            services.All.Add(new("FixtureOldSvc" + i, MadeUpName(i * 11) + " Agent", 0x10, 2, false, "\"" + gone + "\" --service", false, 0));
        }
        MainWindow.ServiceSystemFactory = () => services;
        var tasks = TaskChecks.BigPc();
        MainWindow.TaskSystemFactory = () => tasks;

        MainWindow.SoftwareUpdaterFactory = () => new ManyUpdatesFake();

        // 200 removed programs: one fixture folder each, some with a second one, read by the real hunt with nothing installed and a clock 60 days ahead.
        string local = Path.Combine(fixture, "lists", "Local"), roaming = Path.Combine(fixture, "lists", "Roaming");
        for (int i = 0; i < ManyRemoved; i++)
        {
            string name = MadeUpName(i) + " Gone";
            Directory.CreateDirectory(Path.Combine(local, name, i % 3 == 0 ? "Cache" : "Data"));
            File.WriteAllText(Path.Combine(local, name, i % 3 == 0 ? "Cache" : "Data", i % 3 == 0 ? "cache.bin" : "settings.dat"), new string('x', 64 + i * 13));
            if (i % 4 == 0) { Directory.CreateDirectory(Path.Combine(roaming, name)); File.WriteAllText(Path.Combine(roaming, name, "presets.dat"), "p"); }
        }
        var places = new LeftoverPlaces([local, roaming], [], [], [], [local, roaming]);
        MainWindow.LeftoverPlacesFactory = () => places;
        MainWindow.LeftoverHuntFactory = _ => new LeftoverHunt(places, new HuntWorld([], [], []), [], DateTime.UtcNow.AddDays(60));

        // 30 browser extensions in one made-up browser profile.
        string browser = Path.Combine(fixture, "lists", "Browser"), profile = Path.Combine(browser, "Default");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "Preferences"), "{}");
        for (int i = 0; i < ManyExtensions; i++)
        {
            string id = new string((char)('a' + i % 16), 30) + (char)('a' + i / 16) + "b";
            string version = Path.Combine(profile, "Extensions", id, "1.0_0");
            Directory.CreateDirectory(version);
            File.WriteAllText(Path.Combine(version, "manifest.json"), $"{{\"name\":\"{MadeUpName(i * 5 + 2)} Helper\",\"version\":\"1.{i}\"}}");
        }
        MainWindow.BrowserRootsFactory = () => [new BrowserRoot("Web browser", browser, true, "hush-fixture-browser", null)];

        // 120 clean logs (the most Cleaning History reads), a dozen deleted items each.
        string logs = Path.Combine(fixture, "Logs");
        Directory.CreateDirectory(logs);
        var categories = ReviewCategory.Definitions.Select(definition => definition.Id).Take(9).ToList();
        for (int i = 0; i < ManyCleans; i++)
        {
            var lines = Enumerable.Range(0, 12).Select(n => $"{{\"status\":\"Deleted\",\"bytes\":{(i + 1) * 4096L * (n + 1)},\"category\":\"{categories[(i + n) % categories.Count]}\"}}");
            File.WriteAllLines(Path.Combine(logs, $"cleanup-{new DateTime(2026, 6, 1).AddDays(i):yyyyMMdd}-120000-{Guid.NewGuid():N}.jsonl"), lines);
        }
    }

    private static readonly string[] EveryTool = ["Programs", "Store", "Extensions", "Updates", "Disk", "SpaceMap", "Duplicates", "Trim", "Shredder", "RamLeaks", "GpuShaders", "CpuPower", "UsageNow", "GameSession",
        "Registry", "RegistrySize", "ContextMenu", "SystemHealth", "Repair", "Network", "Changes", "CleanHistory"];

    private static void Wheel(ScrollViewer viewer, int delta) =>
        viewer.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent, Source = viewer });

    private static void Type(TextBox box, string text, int gap = 140)
    {
        for (int length = 1; length <= text.Length; length++) { box.Text = text[..length]; Pump(gap); }
        Pump(250);
        box.Text = ""; Pump(350);
    }

    // What the person does on the Tools and Tweaks pages with real-size lists. Each line is one action; "worst" is the longest gap between two drawn frames.
    private static void MeasureRealSize(MainWindow window)
    {
        Console.WriteLine($"--- Real-size lists: {ManyPrograms} programs, {ManyRemoved} removed programs, {ManyStoreApps} Store apps, {ManyServices} services, {ManyUpdates} updates, {ManyExtensions} extensions, {ManyCleans} cleans ---");
        T Find<T>(string name) where T : class => (T)window.FindName(name);
        var toolsScroll = Find<ScrollViewer>("ToolsScroll");
        int Built(string list) => UiLayoutChecks.Descendants<ContentPresenter>(Find<ItemsControl>(list)).Count(presenter => ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(presenter), Find<ItemsControl>(list)));

        Measure("Open Tools page", () => Click(window, "ToolsButton"), 900);
        // Every tool, opened for the first time (its list arrives from the fake a moment later).
        foreach (string tool in EveryTool)
        {
            Measure($"Tools: open {tool} (first time)", () => window.ShowTool(tool), 1300);
            if (tool == "Programs") Console.WriteLine($"   ({window.ProgramRows.Count} programs listed, {Built("ProgramsList")} rows built)");
            if (tool == "Store") Console.WriteLine($"   ({window.StoreAppRows.Count} Store apps listed, {Built("StoreAppsList")} rows built)");
            if (tool == "Updates") Console.WriteLine($"   ({Find<ItemsControl>("UpdatesList").Items.Count} updates listed)");
            if (tool == "CleanHistory") Console.WriteLine($"   ({window.CleanRunsShown.Count} cleans listed, {Built("CleanHistoryRuns")} rows built)");
        }
        // Sub-tabs and category pills once everything has been open before.
        Measure("Tools: sub-tabs Programs, Store, Extensions, Updates", () => { foreach (string tool in new[] { "Programs", "Store", "Extensions", "Updates", "Programs" }) { window.ShowTool(tool); Pump(450); } }, 300);
        Measure("Tools: category pills, one after another", () => { foreach (string category in new[] { "Storage", "Performance", "Registry", "Repair", "History", "Apps" }) { window.ShowTool(category); Pump(450); } }, 300);

        // Programs: the long list.
        window.ShowTool("Programs"); Pump(600);
        Measure("Programs: read again (300 arrive)", () => { _ = window.RefreshProgramsAsync(); }, 1300);
        Measure("Programs: type 4 letters in the search box", () => Type(Find<TextBox>("ProgramsSearch"), "note"), 100);
        Measure("Programs: sort by Name, Date, Last used, Size", () => { foreach (string button in new[] { "SortByNameButton", "SortByDateButton", "SortByUsedButton", "SortBySizeButton" }) { Click(window, button); Pump(500); } }, 200);
        Console.WriteLine($"   (the Programs page is {toolsScroll.ExtentHeight:0} DIP tall in a {toolsScroll.ViewportHeight:0} DIP card; {Built("ProgramsList")} rows built)");
        Measure("Programs: wheel-scroll down, 30 notches", () => { for (int i = 0; i < 30; i++) { Wheel(toolsScroll, -120); Pump(70); } Pump(600); }, 10);
        Measure("Programs: wheel-scroll up, 30 notches", () => { for (int i = 0; i < 30; i++) { Wheel(toolsScroll, 120); Pump(70); } Pump(600); }, 10);
        Measure("Programs: wheel-scroll down and up again", () => { for (int i = 0; i < 30; i++) { Wheel(toolsScroll, -120); Pump(70); } Pump(400); for (int i = 0; i < 30; i++) { Wheel(toolsScroll, 120); Pump(70); } Pump(600); }, 10);
        Measure("Programs open: open About popup", () => Click(window, "AboutButton"), 900);
        Measure("Programs open: close About popup", () => Click(window, "CloseAboutButton"), 900);
        foreach (string toTheme in new[] { "Morning", "Evening" }) Measure($"Programs open: switch to {toTheme}", window.ToggleTheme, 900);

        // Removed programs: 200 rows arrive after the (fixture) hunt; each opens to its traces.
        Measure("Programs: open Removed programs (200 arrive)", () => { window.ShowProgramsView("removed"); PumpUntil(() => window.HuntRows.Count > 0 && !window.HuntBusy, 20000); }, 900);
        Console.WriteLine($"   ({window.HuntRows.Count} removed programs listed, {Built("HuntList")} rows built; the page is {toolsScroll.ExtentHeight:0} DIP tall)");
        Measure("Removed programs: open five rows", () => { foreach (var row in window.HuntRows.Take(5)) { row.IsOpen = true; Pump(200); } }, 500);
        Measure("Removed programs: wheel-scroll down, 30 notches", () => { for (int i = 0; i < 30; i++) { Wheel(toolsScroll, -120); Pump(70); } Pump(600); }, 10);
        Measure("Removed programs: wheel-scroll up, 30 notches", () => { for (int i = 0; i < 30; i++) { Wheel(toolsScroll, 120); Pump(70); } Pump(600); }, 10);
        Measure("Programs: back to Installed", () => window.ShowProgramsView("installed"), 700);

        // Store apps and Software Updates: search, sort and tabs.
        window.ShowTool("Store"); Pump(600);
        Measure("Store apps: type 3 letters in the search box", () => Type(Find<TextBox>("StoreAppsSearch"), "app"), 100);
        Measure("Store apps: sort by Name, Date, Size", () => { foreach (string button in new[] { "StoreSortNameButton", "StoreSortDateButton", "StoreSortSizeButton" }) { Click(window, button); Pump(500); } }, 200);
        window.ShowTool("Updates"); Pump(600);
        Measure("Software Updates: scroll the list to the end and back", () => { var scroll = Find<ScrollViewer>("ToolsScroll"); scroll.ScrollToEnd(); Pump(450); scroll.ScrollToHome(); Pump(450); }, 200);
        Measure("Software Updates: check again (40 arrive)", () => { _ = window.RefreshAppUpdatesAsync(); }, 1500);
        window.ShowTool("CleanHistory"); Pump(600);
        Measure("Cleaning History: sort Largest, Newest", () => { Click(window, "CleanHistoryLargestButton"); Pump(500); Click(window, "CleanHistoryNewestButton"); Pump(500); }, 200);
        window.ShowToolsHome(); Pump(400);

        // Tweaks with 80 services: the entry, every topic open, and the page search (which opens every topic while it is typed).
        Measure("Tweaks page with real-size lists", () => Click(window, "TweaksTabButton"), 900);
        Pump(1200);
        Measure("Tweaks: Services entry (80 services)", () => window.ShowTweaksTab("Services"), 1100);
        Measure("Tweaks: open every Services topic", () => window.SetAllTopicsExpanded(true), 1200);
        var tweaksScroll = Find<ScrollViewer>("TweaksScroll");
        Measure("Tweaks: wheel-scroll Services down, 15 notches", () => { for (int i = 0; i < 15; i++) { Wheel(tweaksScroll, -120); Pump(80); } Pump(600); }, 10);
        Measure("Tweaks: wheel-scroll Services up, 15 notches", () => { for (int i = 0; i < 15; i++) { Wheel(tweaksScroll, 120); Pump(80); } Pump(600); }, 10);
        window.SetAllTopicsExpanded(false); Pump(600);
        Measure("Tweaks: type 4 letters in the page search", () => Type(Find<TextBox>("SettingsSearch"), "serv"), 100);
        Measure("Tweaks: Tasks entry", () => window.ShowTweaksTab("Tasks"), 1100);
        window.ShowTweaksTab("Overview"); Pump(500);
        Click(window, "SettingsBackButton"); Pump(700);
    }
}
