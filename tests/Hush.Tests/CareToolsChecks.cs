using System.IO;
using Hush;

// Old driver versions, browser database compaction, orphaned installer files and the new tweaks (owner, November 28, 2026). Fixtures only:
// no real driver, browser profile or Windows\Installer file is ever touched.
internal static class CareToolsChecks
{
    // One left-behind helper; End records the order of events.
    private sealed class HelperFake : IProcessManager
    {
        internal readonly List<string> Ended = [];
        internal Action? OnEnd;
        public IReadOnlyList<AppProcess> List() => [];
        public IReadOnlyList<AppProcess> ListBackground() => [new("OldHelper", @"C:\Gone\helper.exe", 1 << 20, [(999999, DateTime.UtcNow)], false, ProcessKind.LeftBehind, "its app was closed")];
        public EndOutcome End(AppProcess app, CancellationToken token) { OnEnd?.Invoke(); Ended.Add(app.Name); return new(1, 0, 0); }
    }

    // Usage now without measuring this PC: three programs.
    internal sealed class FakeUsage : IUsageSystem
    {
        public Task<IReadOnlyList<UsageRow>> SampleAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<UsageRow>>(
        [
            new(11, "Busy", @"C:\Apps\busy.exe", 42.5, 300L << 20, 1000, 2, DateTime.UtcNow, false),
            new(12, "Big", @"C:\Apps\big.exe", 1.0, 2L << 30, 0, 0, DateTime.UtcNow, false),
            new(4, "System", null, 3.0, 1L << 20, 5L << 20, 0, null, true),
        ]);
    }

    internal static void Run(string fixture, Action<bool, string> check)
    {
        string root = Path.Combine(fixture, "care-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        CareTools.LogDirectory = Path.Combine(root, "logs");
        try
        {
            // 1. Old driver versions: only a package with a newer sibling and no device; the newest is never offered, even when no device uses it.
            const string xml = """
                <?xml version="1.0" encoding="utf-8"?>
                <PnpUtil>
                  <Driver DriverName="oem10.inf"><OriginalName>gpu.inf</OriginalName><ProviderName>Maker</ProviderName><ClassName>Display</ClassName><DriverVersion>01/02/2024 31.0.1.1</DriverVersion></Driver>
                  <Driver DriverName="oem11.inf"><OriginalName>gpu.inf</OriginalName><ProviderName>Maker</ProviderName><ClassName>Display</ClassName><DriverVersion>05/06/2025 32.0.1.1</DriverVersion><Devices><Device InstanceId="X"/></Devices></Driver>
                  <Driver DriverName="oem12.inf"><OriginalName>gpu.inf</OriginalName><ProviderName>Maker</ProviderName><ClassName>Display</ClassName><DriverVersion>03/04/2023 30.0.1.1</DriverVersion><Devices><Device InstanceId="Y"/></Devices></Driver>
                  <Driver DriverName="oem20.inf"><OriginalName>pad.inf</OriginalName><ProviderName>Other</ProviderName><ClassName>HID</ClassName><DriverVersion>01/01/2020 1.0.0.0</DriverVersion></Driver>
                  <Driver DriverName="oem21.inf"><OriginalName>pad.inf</OriginalName><ProviderName>Other</ProviderName><ClassName>HID</ClassName><DriverVersion>01/01/2021 1.0.0.0</DriverVersion></Driver>
                  <Driver DriverName="oem30.inf"><OriginalName>solo.inf</OriginalName><ProviderName>Solo</ProviderName><ClassName>Net</ClassName><DriverVersion>01/01/2019 1.0.0.0</DriverVersion></Driver>
                </PnpUtil>
                """;
            var old = DriverStoreCleanup.Old(DriverStoreCleanup.Parse(xml)).Select(p => p.PublishedName).OrderBy(n => n).ToList();
            check(old.SequenceEqual(["oem10.inf", "oem20.inf"]),
                "Old driver versions: an unused older package is offered; the one in use, the newest of each family and a lone package never are");
            string store = Path.Combine(root, "store"), inf = Path.Combine(root, "inf");
            Directory.CreateDirectory(Path.Combine(store, "gpu.inf_amd64_aaa")); Directory.CreateDirectory(Path.Combine(store, "gpu.inf_amd64_bbb")); Directory.CreateDirectory(inf);
            File.WriteAllText(Path.Combine(store, "gpu.inf_amd64_aaa", "gpu.inf"), "version A"); File.WriteAllText(Path.Combine(store, "gpu.inf_amd64_bbb", "gpu.inf"), "version B");
            File.WriteAllText(Path.Combine(inf, "oem10.inf"), "version B");
            check(DriverStoreCleanup.FolderOf(DriverStoreCleanup.Parse(xml).First(p => p.PublishedName == "oem10.inf"), store, inf)?.EndsWith("gpu.inf_amd64_bbb") == true
                && DriverStoreCleanup.Parse("<not xml").Count == 0,
                "A published driver is matched to its store folder by identical INF contents; unreadable output offers nothing");

            // 2. Browser compaction: the header's free-page count is the saving; compacting removes no row and only runs while the browser is closed.
            string profile = Path.Combine(root, "Chrome", "Default");
            Directory.CreateDirectory(profile);
            string history = Path.Combine(profile, "History");
            bool built = BrowserCompaction.Execute(history, "CREATE TABLE urls(id INTEGER PRIMARY KEY, data BLOB); WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < 600) INSERT INTO urls(data) SELECT randomblob(8000) FROM n; DELETE FROM urls WHERE id > 5;");
            long unused = BrowserCompaction.UnusedBytes(history), before = new FileInfo(history).Length;
            var found = new List<BrowserCompaction.Database> { new("Chrome", "chrome", history, unused) };
            var whileOpen = BrowserCompaction.Compact(found, _ => true, CancellationToken.None);
            var closed = BrowserCompaction.Compact(found, _ => false, CancellationToken.None);
            bool rowsKept = BrowserCompaction.Execute(history, "CREATE TABLE check_rows AS SELECT count(*) AS c FROM urls;");
            check(built && unused >= BrowserCompaction.MinimumSaving && whileOpen.Compacted == 0 && whileOpen.Skipped.Contains("Chrome is open")
                && closed.Compacted == 1 && new FileInfo(history).Length < before - BrowserCompaction.MinimumSaving && BrowserCompaction.UnusedBytes(history) == 0 && rowsKept,
                "Browser compaction measures the unused space, leaves an open browser alone, and shrinks a closed one's database without losing rows");
            check(BrowserCompaction.UnusedBytes(Path.Combine(root, "missing")) == 0 && File.Exists(Path.Combine(root, "logs", "care-tools.jsonl")),
                "A missing database reports nothing to gain, and every compaction is logged");

            // 3. Orphaned installer files: only top-level .msi/.msp files Windows Installer does not list; nothing at all when its list is unreadable.
            string installer = Path.Combine(root, "Installer");
            Directory.CreateDirectory(Path.Combine(installer, "$PatchCache$"));
            File.WriteAllText(Path.Combine(installer, "used.msi"), "x"); File.WriteAllText(Path.Combine(installer, "gone.msi"), "xx"); File.WriteAllText(Path.Combine(installer, "gone.msp"), "xxx");
            File.WriteAllText(Path.Combine(installer, "note.txt"), "x"); File.WriteAllText(Path.Combine(installer, "$PatchCache$", "cached.msi"), "x");
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(Path.Combine(installer, "used.msi")).ToLowerInvariant() };
            var orphans = InstallerOrphans.Orphans(installer, used).Select(o => Path.GetFileName(o.Path)).OrderBy(n => n).ToList();
            check(orphans.SequenceEqual(["gone.msi", "gone.msp"]) && InstallerOrphans.Orphans(installer, null).Count == 0
                && InstallerOrphans.Orphans(installer, new HashSet<string>()).Count == 0,
                "Orphaned installer files: only unlisted top-level .msi/.msp files; never a sub-folder, never when Windows Installer's list is unreadable or empty");

            // 5. Game session: the way back is saved before a service is stopped; ending starts each one again; a forged name is never started.
            var services = ServiceChecks.Pc();
            string sessionDir = Path.Combine(root, "session");
            var helpers = new HelperFake();
            var session = new GameSession(new ServiceTuning(services, sessionDir), services, helpers, sessionDir);
            var pausable = session.PausableServices();
            bool savedFirst = false;
            if (pausable.Count > 0)
            {
                string name = pausable[0].Name;
                helpers.OnEnd = () => savedFirst = File.Exists(Path.Combine(sessionDir, "game-session.json"));
                var started = session.Start([name, "WinDefend"], helpers.ListBackground(), CancellationToken.None);
                bool paused = services.Read(name)?.Running == false && session.Active && !services.Calls.Any(c => c.Contains("WinDefend"));
                var ended = session.End(CancellationToken.None);
                check(savedFirst && paused && helpers.Ended.SequenceEqual(["OldHelper"]) && started.Problems.Count == 0
                    && services.Read(name)?.Running == true && !session.Active && ended.Problems.Count == 0,
                    "Game session: the list is saved before anything stops, only offered services pause (never a protected one), helpers end, and ending starts every service again");
                File.WriteAllText(Path.Combine(sessionDir, "game-session.json"), """{"StartedUtc":"2026-11-28T00:00:00Z","Services":["WinDefend","NotAService"]}""");
                services.Calls.Clear();
                session.End(CancellationToken.None);
                check(!services.Calls.Any(c => c.StartsWith("start", StringComparison.Ordinal)), "A forged game-session file never starts a service Hush does not offer");
            }
            else check(false, "The fake PC offers a running service to pause");

            // 6. Last used: the newest start Windows recorded inside the program's folder; updaters and uninstallers do not count; no folder, no answer.
            var t1 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc); var t2 = t1.AddDays(30); var t3 = t1.AddDays(90);
            var program = new InstalledProgram("id", "key", "Foo", "Foo Inc", "1", 0, null, @"C:\Apps\Foo", null, false, false);
            var when = ProgramUsage.LastUsed(program, [(@"C:\Apps\Foo\foo.exe", t1), (@"C:\Apps\Foo\updater.exe", t3), (@"C:\Apps\Foobar\foo.exe", t3)],
                [("FOO.EXE", t2), ("OTHER.EXE", t3)], _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "foo.exe", "updater.exe" });
            check(when == t2 && ProgramUsage.LastUsed(program with { InstallLocation = null }, [], [], _ => []) == null
                && ProgramUsage.Rot13(ProgramUsage.Rot13("C:\\App.exe")) == "C:\\App.exe"
                && ProgramUsage.Resolve("{6D809377-6AF0-444B-8957-A3773F02200E}\\App\\app.exe").StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase),
                "Last used: the newest real start inside the program's own folder (never an updater, never a neighbour folder), from UserAssist and Prefetch");

            // 7. Slow starts: the worst delay Windows measured per program file.
            var slow = SlowStarts.ByExe([new("app.exe", "App", TimeSpan.FromSeconds(1), t1), new("APP.EXE", "App", TimeSpan.FromSeconds(4), t2), new("b.exe", "B", TimeSpan.FromSeconds(2), t1)]);
            check(slow.Count == 2 && slow["app.exe"].Delay == TimeSpan.FromSeconds(4), "Slow starts keep the worst measured delay for each program");

            // 4. The categories are in the catalog at the levels the owner chose.
            check(ReviewCategory.SafetyOf("OldDrivers") == SafetyLevel.Advanced && ReviewCategory.SafetyOf("InstallerOrphans") == SafetyLevel.Advanced
                && ReviewCategory.SafetyOf("WebsiteIcons") == SafetyLevel.Advanced && ReviewCategory.SafetyOf("BrowserCompact") == SafetyLevel.Review,
                "Old drivers, installer files and website icons are Risky; browser compaction is Review");
        }
        finally
        {
            CareTools.LogDirectory = null;
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal static void RunUi(CleanupEngine engine, string fixture, Action<bool, string> check)
    {
        string folder = Path.Combine(fixture, "care-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var window = new MainWindow(engine, preferencesPath: Path.Combine(folder, "preferences.json")) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var root = (System.Windows.FrameworkElement)window.Content;
            T Find<T>(string name) where T : class => (T)window.FindName(name);
            void Click(string name) => Find<System.Windows.Controls.Button>(name).RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Click("ToolsButton");
            UiLayoutChecks.PumpUntil(() => !window.IsPageTransitioning);

            window.ShowTool("UsageNow");
            UiLayoutChecks.PumpUntil(() => window.UsageShown.Count == 3);
            bool cpuFirst = window.UsageShown[0].Name == "Busy" && window.UsageShown[1].Name == "System" && window.UsageShown.Single(r => r.Name == "System").EndVisibility == System.Windows.Visibility.Collapsed;
            Click("UsageByMemoryButton");
            check(window.OpenToolCategory == "Performance" && cpuFirst && window.UsageShown[0].Name == "Big" && window.UsageShown[0].Figure == "2.0 GB",
                "Usage Now measures on opening, lists the busiest first, re-sorts by memory, and never offers End for Windows' own programs"
                + (cpuFirst && window.UsageShown.Count > 0 && window.UsageShown[0].Name == "Big" ? "" : $" (saw {window.OpenToolCategory}, {window.UsageShown.Count} rows, first {window.UsageShown.FirstOrDefault()?.Name} {window.UsageShown.FirstOrDefault()?.Figure}, cpuFirst {cpuFirst})"));

            window.ShowTool("GameSession");
            UiLayoutChecks.PumpUntil(() => Find<System.Windows.Controls.TextBlock>("GameSummary").Text != "Pause what you do not need while you play");
            check(window.GameRows.All(row => !row.Checked) && !Find<System.Windows.Controls.Button>("GameStartButton").IsEnabled && !window.GameSessionActive,
                "Game Session lists what could be paused with nothing ticked, and cannot start until something is chosen");
            if (window.GameRows.Count > 0)
            {
                window.GameRows[0].Checked = true;
                check(Find<System.Windows.Controls.Button>("GameStartButton").IsEnabled, "Ticking one row enables Start game session");
            }
            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string shots)
            {
                window.ShowTool("UsageNow"); UiLayoutChecks.Wait(900);
                UiLayoutChecks.Layout(root, new System.Windows.Size(920, 820)); UiLayoutChecks.Save(root, new System.Windows.Size(920, 820), Path.Combine(shots, "tools-usage-dark.png"));
                window.ShowTool("GameSession"); UiLayoutChecks.Wait(900);
                UiLayoutChecks.Layout(root, new System.Windows.Size(920, 820)); UiLayoutChecks.Save(root, new System.Windows.Size(920, 820), Path.Combine(shots, "tools-game-dark.png"));
                window.ShowTool("Programs"); UiLayoutChecks.Wait(900); window.ToggleTheme(); UiLayoutChecks.Wait(600);
                UiLayoutChecks.Layout(root, new System.Windows.Size(920, 820)); UiLayoutChecks.Save(root, new System.Windows.Size(920, 820), Path.Combine(shots, "tools-programs-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }
        }
        finally
        {
            window.Close();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }
}
