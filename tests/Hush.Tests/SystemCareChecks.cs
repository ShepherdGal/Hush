using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Hush;

// Phase C (owner, November 19, 2026): software updates, duplicate and large files, disk check, registry size, new junk categories and the new tweaks.
// Fakes for winget, the disk check, the registry measurement and the Recycle Bin; temp folders only.
internal static class SystemCareChecks
{
    // Phase 8: a small catalog. Two programs with updates, one held back (pinned), one up to date, and one the installer cannot match (found by name).
    // Stuck: the installer says it finished but the version stays (a failed update must look like one). Refuse: the program is open.
    internal sealed class FakeUpdater : ISoftwareUpdater
    {
        public readonly List<string> Updated = [];
        public readonly Dictionary<string, string> Versions = new() { ["Contoso.Editor"] = "1.0", ["Fabrikam.Player"] = "3.1", ["Woodgrove.Sync"] = "4.2", ["Tailspin.Clock"] = "1.0", ["Litware.Shell"] = "1.0" };
        private static readonly Dictionary<string, (string Name, string Newest)> Catalog = new()
        {
            ["Contoso.Editor"] = ("Contoso Editor", "2.0"), ["Fabrikam.Player"] = ("Fabrikam Player", "3.2"), ["Woodgrove.Sync"] = ("Woodgrove Sync", "5.0"), ["Tailspin.Clock"] = ("Tailspin Clock", "1.5"),
        };
        public readonly HashSet<string> Stuck = [], Refuse = [];
        public int Lists, Lookups;
        public bool Available => true;
        public Task<IReadOnlyList<AppUpdate>> ListAsync(CancellationToken token)
        {
            Lists++;
            return Task.FromResult<IReadOnlyList<AppUpdate>>([.. Catalog.Where(entry => entry.Key != "Woodgrove.Sync" && UpdateWords.Compare(Versions[entry.Key], entry.Value.Newest) < 0)
                .Select(entry => new AppUpdate(entry.Value.Name, entry.Key, Versions[entry.Key], entry.Value.Newest, "winget", entry.Key == "Tailspin.Clock" ? UpdateKind.HeldBack : UpdateKind.Ready))]);
        }
        public Task<IReadOnlyList<InstalledApp>> InstalledAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<InstalledApp>>(
            [new("Northwind Notes", "Northwind.Notes", "4.0", "", "winget"), new("Litware Shell", "Litware.Shell", Versions["Litware.Shell"], "", "winget"), new("Woodgrove Sync " + Versions["Woodgrove.Sync"], @"ARP\Machine\X64\Woodgrove", Versions["Woodgrove.Sync"], "", "")]);
        // The maker's newer release, installed through the (fake) app installer: the program is then on that version.
        public readonly List<string> MakerUpdated = [];
        public Task<UpdateResult> UpdateFromMakerAsync(AppUpdate update, MakerReleases source, string newTag, CancellationToken token)
        {
            MakerUpdated.Add(update.Id + "@" + newTag);
            Versions[update.Id] = source.VersionOf(newTag) ?? update.Available;
            return Task.FromResult(new UpdateResult(true, "Updated to " + Versions[update.Id] + " from the maker's release."));
        }
        // The maker's own release page: Contoso and Litware publish there (Northwind too); only Litware's maker has something newer than the catalog.
        public Task<MakerReleases?> MakerReleasesAsync(string id, CancellationToken token) => Task.FromResult<MakerReleases?>(id switch
        {
            "Contoso.Editor" => new("contoso", "editor", "v", "", "2.0"),
            "Litware.Shell" => new("litware", "shell", "shell-", "", "1.0"),
            "Northwind.Notes" => new("northwind", "notes", "", "", "4.0"),
            _ => null,
        });
        public Task<AppUpdate?> FindByNameAsync(InstalledApp app, CancellationToken token)
        {
            Lookups++;
            return Task.FromResult(UpdateWords.BareName(app.Name) == "Woodgrove Sync" && UpdateWords.Compare(app.Version, "5.0") < 0
                ? new AppUpdate(app.Name, "Woodgrove.Sync", app.Version, "5.0", "winget", UpdateKind.ByName) : null);
        }
        public Task<UpdateNotes?> NotesAsync(AppUpdate update, CancellationToken token) =>
            Task.FromResult<UpdateNotes?>(new(update.Id == "Contoso.Editor" ? ["Opens newer files.", "Fixes a rare crash."] : []));
        public Task<string?> VersionNowAsync(AppUpdate update, CancellationToken token) => Task.FromResult<string?>(Versions.GetValueOrDefault(update.Id));
        // Hold: a test keeps an update running until it lets go (to see the row's progress bar mid-update).
        public TaskCompletionSource? Hold;
        public async Task<UpdateResult> UpdateAsync(AppUpdate update, CancellationToken token)
        {
            if (Hold != null) await Hold.Task;
            Updated.Add(update.Id);
            if (Refuse.Contains(update.Id)) return new(false, UpdateWords.Of(UpdateWords.InUse));
            if (!Stuck.Contains(update.Id)) Versions[update.Id] = update.Available;
            return new(true, "Updated to " + update.Available + ".");
        }
    }

    // The makers' pages as a test says they are: never a real web request.
    internal sealed class FakeMakerReleases : IMakerReleaseReader
    {
        public readonly Dictionary<string, string> Latest = new(StringComparer.OrdinalIgnoreCase) { ["contoso/editor"] = "v2.0", ["litware/shell"] = "shell-1.2", ["northwind/notes"] = "4.0" };
        public int Reads;
        public Task<string?> LatestTagAsync(MakerReleases source, CancellationToken token) { Reads++; return Task.FromResult(Latest.GetValueOrDefault(source.Owner + "/" + source.Repo)); }
    }

    // Administrator mode as a test says it is; launching never happens (no permission prompt in a test).
    private sealed class FixedElevation(bool elevated) : IElevation
    {
        public bool IsElevated => elevated;
        public bool IsSignedInUser => true;
        public bool Launch(string exe, string arguments, bool wait, out int exitCode) { exitCode = 0; return false; }
    }

    // Driver updates: a Bluetooth driver with a known installed version and a graphics driver without one; nothing real is searched or installed.
    internal sealed class FakeDrivers : IDriverUpdates
    {
        public readonly List<string> Installed = [];
        public readonly HashSet<string> WithErrors = [];   // Windows Update says "succeeded with errors" for these
        public bool UpdateOff;
        public TaskCompletionSource? SearchHold;           // keeps the driver search running (programs must show first)
        public async Task<IReadOnlyList<DriverUpdate>> SearchAsync(CancellationToken token)
        {
            if (SearchHold != null) await SearchHold.Task.WaitAsync(token);
            if (UpdateOff) throw new WindowsUpdateOffException();
            return [
                new("bt-1", "Contoso - Bluetooth - 23.40.0.2", "Contoso Wireless Bluetooth", "Bluetooth", "Contoso", "23.40.0.2", "22.150.0.6", new DateTime(2026, 10, 3), 12_400_000),
                new("gpu-1", "Fabrikam - Display - 32.0.101.6", "Fabrikam Graphics", "Graphics", "Fabrikam", "32.0.101.6", null, new DateTime(2026, 9, 18), 640_000_000),
            ];
        }
        public TaskCompletionSource? Hold;   // keeps an install running (Phase 4A: a driver install that has started must finish)
        public async Task<DriverInstallResult> InstallAsync(IReadOnlyList<DriverUpdate> chosen, IProgress<string>? progress, CancellationToken token)
        {
            if (Hold != null) await Hold.Task;
            Installed.AddRange(chosen.Select(driver => driver.UpdateId));
            int bad = chosen.Count(driver => WithErrors.Contains(driver.UpdateId));
            return new DriverInstallResult(chosen.Count - bad, bad, true, chosen.ToDictionary(driver => driver.UpdateId, driver => WindowsDriverUpdates.DriverOutcome(WithErrors.Contains(driver.UpdateId) ? 3 : 2, 0)));
        }
    }

    internal sealed class FakeDisk : IDiskCheck
    {
        public readonly List<string> Repairs = [];
        public Task<DiskCheckResult> CheckAsync(string drive, CancellationToken token) => Task.FromResult(new DiskCheckResult(true, true, "Windows found problems on this drive. A repair at the next restart can fix them.", ""));
        public Task<string?> ScheduleRepairAsync(string drive) { Repairs.Add(drive); return Task.FromResult<string?>(null); }
        public Task<IReadOnlyList<DriveHealth>> HealthAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<DriveHealth>>([new("Test SSD", "SSD", "Healthy", Letters: "Z")]);
    }

    internal sealed class FakeCompactor : IRegistryCompactor
    {
        public Task<IReadOnlyList<HiveSize>> MeasureAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<HiveSize>>([new("This account", 8 << 20, 6 << 20)]);
    }

    internal static void RunEngine(string fixture, Action<bool, string> check)
    {
        // Owner, November 20, 2026 (Codex CLI: "the requested operation is not permitted"): an update refused with 0x8A15007D in an elevated Hush is run again as
        // the person; fakes only, nothing is updated.
        var oldRunner = WingetUpdater.Runner; var oldUser = WingetUpdater.UserRunner; var oldElevated = WingetUpdater.IsElevated;
        try
        {
            var asUser = new List<string>();
            WingetUpdater.Runner = (args, _, _) => Task.FromResult((WingetUpdater.AdminContextRefused, "The requested operation is not permitted"));
            WingetUpdater.UserRunner = (exe, args, _, _) => { asUser.Add(args); return Task.FromResult((0, "Successfully installed")); };
            WingetUpdater.IsElevated = () => true;
            var winget = new WingetUpdater();
            if (winget.Available)
            {
                var (ok, message, _) = winget.UpdateAsync(new AppUpdate("Codex CLI", "OpenAI.Codex", "0.161.0", "0.171.0", "winget"), CancellationToken.None).GetAwaiter().GetResult();
                check(ok && asUser.Count == 1 && asUser[0].Contains("--id \"OpenAI.Codex\""), "An update Windows refuses from administrator mode (a program installed for your account) is run again as you: " + message);
                WingetUpdater.IsElevated = () => false; asUser.Clear();
                var (notOk, refused, _) = winget.UpdateAsync(new AppUpdate("Codex CLI", "OpenAI.Codex", "0.161.0", "0.171.0", "winget"), CancellationToken.None).GetAwaiter().GetResult();
                check(!notOk && asUser.Count == 0 && refused.Contains("8A15007D"), "Without administrator mode there is nothing to retry: the refusal is reported as it is");
            }
        }
        finally { WingetUpdater.Runner = oldRunner; WingetUpdater.UserRunner = oldUser; WingetUpdater.IsElevated = oldElevated; }

        // winget's table.
        string table = "Name              Id                 Version  Available Source\r\n----------------------------------------------------------------\r\nContoso Editor    Contoso.Editor     1.0      2.0       winget\r\nFabrikam Player   Fabrikam.Player    3.1.4    3.2       winget\r\n2 upgrades available.\r\n";
        var parsed = WingetUpdater.ParseTable("   - \r\n" + table);
        check(parsed.Count == 2 && parsed[0] is { Name: "Contoso Editor", Id: "Contoso.Editor", Version: "1.0", Available: "2.0", Source: "winget" } && parsed[1].Version == "3.1.4",
            $"winget's update table is read into name, id, versions and source ({parsed.Count})");
        check(WingetUpdater.ParseTable("No installed package found matching input criteria.").Count == 0, "No table means no updates");

        // Phase 8: read everything the app installer prints. The second table (programs that "require explicit targeting") is kept as "updates itself".
        string twoTables = table.Replace("2 upgrades available.\r\n", "") + "\r\nThe following packages have an upgrade available, but require explicit targeting for upgrade:\r\n"
            + "Name           Id               Version Available Source\r\n------------------------------------------------------\r\nTailspin Chat  Tailspin.Chat    1.2     1.4       winget\r\n";
        var both = WingetUpdater.ParseTable(twoTables);
        check(both.Count == 3 && both[2] is { Id: "Tailspin.Chat", Available: "1.4", Kind: UpdateKind.OwnUpdater } && both[0].Kind == UpdateKind.Ready,
            "The second table (programs that need explicit targeting) is read too, as programs that normally update themselves");
        // What's new comes only from the catalog's own release notes: headings, bullets and links are cleaned; nothing is made up when there are none.
        var notes = WingetUpdater.ParseNotes("Found X [X.X]\nVersion: 2.0\nRelease Notes:\n  Remarks\n  - Opens [newer files](https://example.invalid/n).\n  - Fixes a crash.\nRelease Notes Url: https://example.invalid\nTags:\n  a\n");
        check(notes.Lines.SequenceEqual(["Opens newer files.", "Fixes a crash."]) && notes.First == "Opens newer files." && WingetUpdater.ParseNotes("Found X\nVersion: 2.0\nTags:\n  a").Lines.Count == 0,
            "Release notes are read from the catalog only (cleaned of headings, bullets and links); a program without notes gets none: " + string.Join(" | ", notes.Lines));
        // Owner's pick (December 15, 2026): the maker's own release page is read only when the catalog downloads from it, and a release counts only when its
        // tag is shaped like the catalog's (same text around the version), so another product released on the same page never gives a wrong version.
        var maker = MakerReleases.Parse("Found Tool [X]\nVersion: 0.174.0\nRelease Notes:\n  Version: 9.9\nRelease Notes Url: https://github.com/acme/tool/releases/tag/rust-v0.174.0\nInstaller:\n  Installer Url: https://github.com/acme/tool/releases/download/rust-v0.174.0/tool.zip\n");
        check(maker is { Owner: "acme", Repo: "tool", TagPrefix: "rust-v", TagSuffix: "", CatalogVersion: "0.174.0" } && maker.VersionOf("rust-v0.177.4") == "0.177.4" && maker.VersionOf("cli-v0.180.0") == null
            && maker.VersionOf("rust-v0.179.0-alpha.4") == null && maker.Page == "https://github.com/acme/tool/releases/latest"
            && MakerReleases.Parse("Version: 5.3.1\n  Installer Url: https://download.example.invalid/tool-5.3.1.msi\n") == null
            && WebMakerReleaseReader.TagFrom(maker, new Uri("https://github.com/acme/tool/releases/tag/rust-v0.177.4")) == "rust-v0.177.4"
            && WebMakerReleaseReader.TagFrom(maker, new Uri("https://github.com/login?return_to=x")) == null,
            "The maker's own release page is found from the catalog's download address; only tags shaped like the catalog's count, a test release does not");
        // Installing the maker's newer release (owner's pick "Through Windows' installer"): the catalog's recipe is carried over only where it is certain.
        string recipe = "PackageIdentifier: Acme.Tool\nPackageVersion: 0.174.0\nInstallerType: zip\nNestedInstallerType: portable\nReleaseDate: 2026-12-04\nInstallers:\n- Architecture: x64\n"
            + "  NestedInstallerFiles:\n  - RelativeFilePath: tool-x64.exe\n    PortableCommandAlias: tool\n  InstallerUrl: https://github.com/acme/tool/releases/download/rust-v0.174.0/tool-x64.zip\n"
            + "  InstallerSha256: 7B56889F601A17391CBF18DBD7D6BA72DF02390147E038594F3F9EDA34BB554A\nManifestType: installer\nManifestVersion: 1.12.0\n";
        string newSum = new string('A', 64);
        var released = MakerInstall.ParseAssets("{\"assets\":[{\"name\":\"tool-x64.zip\",\"digest\":\"sha256:" + newSum.ToLowerInvariant() + "\"},{\"name\":\"notes.txt\",\"digest\":null}]}");
        string? carried = MakerInstall.RewriteInstaller(recipe, maker!, "rust-v0.177.4", released, out string noRefusal);
        string? missing = MakerInstall.RewriteInstaller(recipe, maker!, "rust-v0.177.4", new Dictionary<string, string>(), out string missingReason);
        string? coded = MakerInstall.RewriteInstaller(recipe.Replace("ManifestType", "  ProductCode: '{X}'\nManifestType"), maker!, "rust-v0.177.4", released, out string codeReason);
        check(released.Count == 1 && carried != null && noRefusal.Length == 0 && carried.Contains("PackageVersion: 0.177.4") && !carried.Contains("ReleaseDate")
            && carried.Contains("https://github.com/acme/tool/releases/download/rust-v0.177.4/tool-x64.zip") && carried.Contains("InstallerSha256: " + newSum) && !carried.Contains("0.174.0")
            && missing == null && missingReason.Contains("same file") && coded == null && codeReason.Contains("product code")
            && MakerInstall.CatalogFolder("Acme.Tool", "0.174.0").EndsWith("/manifests/a/Acme/Tool/0.174.0/", StringComparison.Ordinal)
            && MakerInstall.LocalRecipesAllowed("{\"adminSettings\":{\"LocalManifestFiles\":false}}") == false && MakerInstall.LocalRecipesAllowed("no settings") == null,
            "The catalog's recipe is carried over to the maker's release (version, file, checksum) and refused when a file is missing or it records a product code: " + missingReason + " / " + codeReason);
        // Matched by name: exactly one catalog program with the same name (without version or architecture) and a newer version.
        var arp = new InstalledApp("Woodgrove Sync 4.2 (x64)", @"ARP\Machine\X64\Woodgrove", "4.2", "", "");
        var found = WingetUpdater.ParseTables("Name            Id              Version\n------------------------------------------\nWoodgrove Sync  Woodgrove.Sync  5.0\nWoodgrove Sync Beta  Woodgrove.Beta  6.0\n");
        var twins = WingetUpdater.ParseTables("Name            Id              Version\n------------------------------------------\nWoodgrove Sync  Woodgrove.Sync  5.0\nWoodgrove Sync  Other.Sync      5.1\n");
        check(!arp.Matched && WingetUpdater.PickByName(arp, found) is { Id: "Woodgrove.Sync", Version: "4.2", Available: "5.0", Kind: UpdateKind.ByName }
            && WingetUpdater.PickByName(arp, twins) == null && WingetUpdater.PickByName(arp with { Version = "5.0" }, found) == null,
            "A program the installer could not match is matched by its bare name only when exactly one catalog program has it, and only with a newer version");
        check(UpdateWords.Compare("1.21.442", "1.22.0") < 0 && UpdateWords.Compare("2.0", "2.0.0") == 0 && UpdateWords.Compare("07 OCT 2026", "1.0") == null && UpdateWords.BareName("Guitar version 4.0.1") == "Guitar",
            "Versions compare by their numbers; a date or a word is never compared");
        // One plain line per known outcome; "succeeded with errors" is not shown as installed.
        check(UpdateWords.Of(UpdateWords.InUse).Contains("is open") && UpdateWords.Of(UpdateWords.RestartToFinish).StartsWith("Restart") && UpdateWords.Of(UpdateWords.NotApplicable).Contains("already the newest")
            && UpdateWords.Of(UpdateWords.OtherInstaller).Contains("different kind of installer") && UpdateWords.Of(UpdateWords.Cancelled).Contains("needs you") && UpdateWords.Of(-1).Contains("installer failed")
            && WindowsDriverUpdates.DriverOutcome(2, 0) == "Installed" && WindowsDriverUpdates.DriverOutcome(3, 0).StartsWith("Not fully installed") && WindowsDriverUpdates.DriverOutcome(4, unchecked((int)0x80240016)).Contains("another install"),
            "Each known outcome has one plain line; a driver that installed with errors is not called installed");

        // Programs are grouped by what they are, not by the first letter (owner, November 20, 2026).
        var kinds = new (string Name, string Id, string Kind)[]
        {
            ("Google Chrome", "Google.Chrome", ProgramKinds.Browsers), ("Mozilla Firefox", "Mozilla.Firefox", ProgramKinds.Browsers), ("Microsoft Edge", "Microsoft.Edge", ProgramKinds.Browsers),
            ("Discord", "Discord.Discord", ProgramKinds.Chat), ("Zoom Workplace", "Zoom.Zoom", ProgramKinds.Chat), ("VLC media player", "VideoLAN.VLC", ProgramKinds.Media),
            ("Spotify", "Spotify.Spotify", ProgramKinds.Media), ("Steam", "Valve.Steam", ProgramKinds.Games), ("Visual Studio Code", "Microsoft.VisualStudioCode", ProgramKinds.Developer),
            ("Git", "Git.Git", ProgramKinds.Developer), ("7-Zip", "7zip.7zip", ProgramKinds.Utilities), ("Contoso Editor", "Contoso.Editor", ProgramKinds.Other),
            ("Barcode Tool", "Acme.Barcode", ProgramKinds.Other),   // "code" inside another word is not a developer tool
        };
        var wrongKinds = kinds.Where(k => ProgramKinds.Of(k.Name, k.Id) != k.Kind).Select(k => $"{k.Name} is {ProgramKinds.Of(k.Name, k.Id)}").ToList();
        check(wrongKinds.Count == 0 && UpdateIcons.Of("Bluetooth") != null && UpdateIcons.Of("Graphics") != null && UpdateIcons.Of("Audio") != null && UpdateIcons.Of("Network") != null
            && UpdateIcons.Of("Other devices") != null && ProgramKinds.Order.All(kind => UpdateIcons.Of(kind) != null) && DriverCategories.Order.All(category => UpdateIcons.Of(category) != null),
            "Programs are recognized by kind and every device type and kind has an icon" + (wrongKinds.Count > 0 ? ": " + string.Join(", ", wrongKinds) : ""));

        // Duplicates: equal content in two folders, a same-size different file, a large file.
        string root = Path.Combine(fixture, "systemcare");
        string a = Path.Combine(root, "a"), b = Path.Combine(root, "b");
        Directory.CreateDirectory(a); Directory.CreateDirectory(b);
        var data = new byte[200_000]; new Random(5).NextBytes(data);
        File.WriteAllBytes(Path.Combine(a, "photo.jpg"), data); File.WriteAllBytes(Path.Combine(b, "photo copy.jpg"), data); File.WriteAllBytes(Path.Combine(b, "third.jpg"), data);
        var other = (byte[])data.Clone(); other[^1] ^= 1; File.WriteAllBytes(Path.Combine(b, "almost.jpg"), other);
        File.WriteAllBytes(Path.Combine(a, "big.bin"), new byte[600_000]);
        var result = FileFinder.Search([a, b], minimumDuplicate: 100_000, largeFile: 500_000, null, CancellationToken.None);
        check(result.Duplicates.Count == 1 && result.Duplicates[0].Files.Count == 3 && result.Duplicates[0].Wasted == 400_000 && result.Large.Single().Path.EndsWith("big.bin"),
            $"Exact copies are found by content (a same-size different file is not); the large file is listed ({result.Duplicates.Count} sets)");
        var set = new List<FoundFileRow>();
        foreach (var file in result.Duplicates[0].Files) set.Add(new FoundFileRow(file, set));
        set[0].Checked = true; set[1].Checked = true; set[2].Checked = true;
        check(set.Count(row => row.Checked) == 2 && !set[2].Checked, "Every copy but one can be ticked: the last copy always stays");
        var recycled = new List<string>();
        var (moved, problems) = FileFinder.Recycle([Path.Combine(b, "third.jpg"), Path.Combine(b, "nope.jpg")], path => { recycled.Add(path); File.Delete(path); return true; });
        check(moved == 1 && problems.Count == 1 && recycled.Count == 1, "Removing goes through the Recycle Bin path and reports a missing file");
        check(FileFinder.Skipped(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) && FileFinder.Skipped(Path.Combine(Path.GetPathRoot(root)!, "$Recycle.Bin")) && !FileFinder.Skipped(a), "Windows and system folders are skipped, chosen folders are not");

        // New categories and tweaks.
        check(ReviewCategory.SafetyOf("FontCache") == SafetyLevel.Advanced && ReviewCategory.SafetyOf("ExplorerCaches") == SafetyLevel.Advanced && ReviewCategory.SafetyOf("DnsCache") == SafetyLevel.Review,
            "The font cache and Explorer caches are Advanced, the DNS cache is Review");
        check(RegistryTraces.Lists.Count(rule => rule.Category == "ExplorerCaches") == 5, "Five Explorer caches are offered as registry lists");
        check(WindowsTweaks.Catalog.Count(t => t.Topic == WindowsTweaks.TopicPerformance) == 5 && WindowsTweaks.Catalog.Count(t => t.Topic == WindowsTweaks.TopicNetwork) == 5
            && new[] { "faster-shutdown", "foreground-priority", "no-failed-dns-cache", "no-autoplay" }.All(id => WindowsTweaks.Catalog.Any(t => t.Id == id))
            && WindowsTweaks.Catalog.Single(t => t.Id == "foreground-priority").Values.Single().Off is 2
            && WindowsTweaks.Catalog.All(t => !System.Text.RegularExpressions.Regex.IsMatch(t.Help, @"(?i)\b(speeds? up|boost|faster pc|% faster)\b")),
            "Five performance and five gaming/network tweaks, the four from the research included, each switching back to Windows' own default and none promising speed");
    }

    internal static void RunUi(CleanupEngine engine, string fixture, Action<bool, string> check)
    {
        var updater = new FakeUpdater(); var disk = new FakeDisk(); var drivers = new FakeDrivers();
        var oldUpdater = MainWindow.SoftwareUpdaterFactory; var oldDisk = MainWindow.DiskCheckFactory; var oldDrives = MainWindow.DiskDrivesFactory; var oldMin = MainWindow.DuplicateMinimumBytes; var oldRecycle = MainWindow.RecycleForTests; var oldDrivers = MainWindow.DriverUpdatesFactory; var oldElevation = AdminMode.Elevation;
        MainWindow.SoftwareUpdaterFactory = () => updater; MainWindow.DriverUpdatesFactory = () => drivers; MainWindow.DiskCheckFactory = () => disk; MainWindow.DiskDrivesFactory = () => [new("Z:\\", "Z: Test")]; MainWindow.DuplicateMinimumBytes = 1000;
        MainWindow.RecycleForTests = path => { File.Delete(path); return true; };
        string folder = Path.Combine(fixture, "systemcare-ui", "files");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "one.txt"), new string('x', 5000)); File.WriteAllText(Path.Combine(folder, "two.txt"), new string('x', 5000));
        var window = new MainWindow(engine, preferencesPath: Path.Combine(fixture, "systemcare-ui", "preferences.json")) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var root = (FrameworkElement)window.Content;
            T Find<T>(string name) where T : class => (T)window.FindName(name);
            void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            string Text(string name) => Find<TextBlock>(name).Text;
            Click("ToolsButton");
            UiLayoutChecks.PumpUntil(() => !window.IsPageTransitioning); UiLayoutChecks.Wait(300);
            // The four system-care tools live under Apps, Storage, and Registry categories, not yet read, and nothing has run.
            var tileKeys = window.ToolRail.Select(entry => entry.Key).ToList();
            check(window.ToolsHomeShown && new[] { "Apps", "Storage", "Registry" }.All(tileKeys.Contains)
                && new[] { "ToolsUpdatesSection", "ToolsDuplicatesSection", "ToolsDiskSection", "ToolsRegistrySizeSection" }.All(name => Find<Expander>(name) is { IsVisible: false, IsExpanded: false }) && updater.Updated.Count == 0,
                "The four system-care tools are in the categories, not yet read, and nothing has run");

            // Owner, November 21, 2026: update rows show the program's own icon, matched by name from the installed programs (a longer installed name counts,
            // a name shorter than four letters never matches, and a program without a readable icon keeps its letter tile).
            var installedFake = new ToolsChecks.FakePrograms();
            installedFake.Installed.Add(new InstalledProgram("k1", "k1", "Mozilla Firefox (x64 en-US)", "Mozilla", "1", 300, null, null, "u", false, false, "C:\\fx.exe,0"));
            installedFake.Installed.Add(new InstalledProgram("k2", "k2", "Zed", "Zed", "1", 10, null, null, "u", false, false, "C:\\zed.exe"));
            var iconImage = new System.Windows.Media.DrawingImage(); iconImage.Freeze();
            var matched = MainWindow.MatchInstalled(installedFake, ["Mozilla Firefox", "Zed", "Unknown Tool"], program => program.DisplayIcon?.StartsWith("C:\\fx.exe") == true ? iconImage : null);
            check(matched.TryGetValue("Mozilla Firefox", out var fox) && ReferenceEquals(fox.Icon, iconImage) && fox.Bytes == 300 && !matched.ContainsKey("Zed") && !matched.ContainsKey("Unknown Tool"),
                "An update finds its installed program's own icon and size by name; short or unknown names keep the letter tile");

            // Software Updates (Phase 8, owner's pick, December 14, 2026): the calm hybrid inside the one card; programs first, drivers later; matched by name;
            // an update counts only when its version changed; the list and Home's tile follow a run. All on fakes.
            var restorePoints = new FakeRestorePoints(); var oldRestore = MainWindow.RestorePoints; MainWindow.RestorePoints = restorePoints;
            string prefsPath = Path.Combine(fixture, "systemcare-ui", "preferences.json");
            UpdateRow Row(string name) => window.AppUpdateRows.Cast<UpdateRow>().Concat(window.DriverUpdateRows).Concat(window.UpdatedNowRows).First(row => row.Name.StartsWith(name, StringComparison.Ordinal));
            List<string> Heads() => window.UpdateLines.OfType<UpdateGroupHead>().Select(head => head.Title).ToList();
            List<object> GroupOf(string title) => window.UpdateLines.SkipWhile(line => line is not UpdateGroupHead head || head.Title != title).Skip(1).TakeWhile(line => line is not UpdateGroupHead).ToList();
            try
            {
                AdminMode.Elevation = new FixedElevation(true);
                drivers.SearchHold = new();
                window.ShowTool("Updates"); Find<Expander>("ToolsUpdatesSection").IsExpanded = true; UiLayoutChecks.Wait(200);
                UiLayoutChecks.PumpUntil(() => window.AppUpdateRows.Count(row => !row.MakerOnly) == 4 && window.UpdatesHeadShown.Contains("drivers"));
                check(window.DriverUpdateRows.Count == 0 && window.UpdatesBusy && Find<WaitSteps>("UpdatesWait").Shown.Select(step => step.Title).SequenceEqual(["Your programs", "Programs matched by name", "Makers' own release pages", "Drivers from Windows Update"])
                    && Row("Contoso Editor").State == UpdateState.Ready && window.UpdateLines.Contains(Row("Contoso Editor")),
                    "Programs show as soon as the app installer answers, while drivers are still being looked for on their own line: " + window.UpdatesHeadShown);
                var updatesWait = Find<WaitSteps>("UpdatesWait");
                check(updatesWait.IsVisible && updatesWait.ActualHeight > 40 && updatesWait.Opacity > 0.9,
                    $"While it looks, the named steps and their easing bar are on screen ({updatesWait.ActualHeight:0} high, opacity {updatesWait.Opacity:0.0})");
                drivers.SearchHold.SetResult(); drivers.SearchHold = null;
                UiLayoutChecks.PumpUntil(() => !window.UpdatesBusy && window.DriverUpdateRows.Count == 2); UiLayoutChecks.Wait(200);

                // The calm groups, in order, all inside the tool's one card; the matched-by-name program has a Check badge and nothing is ticked for the person.
                var woodgrove = Row("Woodgrove Sync");
                check(Heads().SequenceEqual(["Ready to update", "Needs you", "Matched by name", "Newer from the maker", "Up to date"]) && GroupOf("Matched by name").SequenceEqual([woodgrove])
                    && woodgrove is { ByName: true, BadgeText: "Check", BadgeTone: BadgeTone.Check, PrimaryText: "Same program, update" } && woodgrove.From == "4.2" && woodgrove.To == "5.0"
                    && GroupOf("Needs you").SequenceEqual([Row("Tailspin Clock")]) && Row("Tailspin Clock").BadgeText == "Held back"
                    && GroupOf("Ready to update").Count == 4 && window.UpdateLines.OfType<UpToDatePair>().Any(pair => pair.Left.Name == "Northwind Notes"),
                    "Ready to update, Needs you (held back), Matched by name (badge Check) and Up to date, in that order: " + string.Join(", ", Heads()));
                // Up to date folds (owner, December 15, 2026): closed when the card opens, its rows built only once it is opened.
                var fold = Find<System.Windows.Controls.Primitives.ToggleButton>("UpToDateFold");
                bool closedAtFirst = !window.UpToDateOpen && Find<StackPanel>("UpToDatePanel").IsVisible && UiLayoutChecks.Descendants<FrameworkElement>(Find<ItemsControl>("UpToDateList")).Count(e => e is ContentPresenter) == 0;
                fold.IsChecked = true; UiLayoutChecks.Wait(450); UiLayoutChecks.Layout(root, new Size(920, 820));
                bool openedRows = UiLayoutChecks.Descendants<ContentPresenter>(Find<ItemsControl>("UpToDateList")).Any(cell => cell.IsVisible);
                fold.IsChecked = false; UiLayoutChecks.Wait(450);
                check(closedAtFirst && openedRows, "Up to date starts closed (nothing built) and opens on a click with its programs");
                check(Find<Border>("ToolFocusCard").IsAncestorOf(Find<ItemsControl>("UpdatesList")) && Find<Border>("ToolFocusCard").IsAncestorOf(Find<FrameworkElement>("UpdatesHead"))
                    && Find<Border>("ToolFocusCard").IsAncestorOf(Find<FrameworkElement>("StoreUpdatesRow")) && Find<ItemsControl>("UpdatesList").ItemsPanel.LoadContent() is VisibleRowsPanel,
                    "Everything (head, list, Store apps line) lives inside the tool's one card, and the list builds only the rows on screen");
                // What changed: only the maker's own notes; a plain line when there are none.
                UiLayoutChecks.PumpUntil(() => Row("Fabrikam Player").NewsLine != "Reading what changed…");
                check(Row("Contoso Editor") is { NewsLine: "Opens newer files.", NewsTone: "text", NotesLinkVisibility: Visibility.Visible } && Row("Fabrikam Player") is { NewsLine: "The maker did not say what changed.", NewsTone: "faint", NotesLinkVisibility: Visibility.Collapsed },
                    "Each row says what changed from the maker's own notes, or that the maker did not say");
                // The maker's newer release (owner, December 15, 2026: "just make the update"): Litware is up to date in the catalog (1.0) but its maker has 1.2;
                // it joins "Newer from the maker" with a plain Update. Contoso's maker has nothing newer than the catalog; Northwind stays up to date.
                var litware = window.AppUpdateRows.Single(row => row.Name == "Litware Shell");
                check(GroupOf("Newer from the maker").SequenceEqual([litware]) && litware is { MakerOnly: true, From: "1.0", To: "1.2", PrimaryText: "Update", MoreVisibility: Visibility.Collapsed, MakerTag: "shell-1.2" }
                    && litware.NewsLine.Contains("it has 1.0") && !window.AppUpdateRows.Any(row => row.Name == "Northwind Notes") && !((AppUpdateRow)Row("Contoso Editor")).MakerOnly
                    && Find<WaitSteps>("UpdatesWait").Shown[2].Detail == "1 newer version found",
                    "A program whose maker has a newer release joins Newer from the maker with a plain Update: " + litware.NewsLine);
                check(Preferences.Load(prefsPath).AppUpdatesCount == 6 && window.UpdatesWaiting == 6 && Find<Button>("UpdateAllButton").Content as string == "Update all ready (4)",
                    "Home's App updates tile counts what waits (held back excluded); Update all ready counts only the Ready group: " + Find<Button>("UpdateAllButton").Content);
                if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string updatesShots)
                {
                    UiLayoutChecks.Layout(root, new Size(920, 820)); UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(updatesShots, "software-updates-dark.png"));
                    window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                    UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(updatesShots, "software-updates-light.png"));
                    Find<ScrollViewer>("ToolsScroll").ScrollToEnd(); UiLayoutChecks.Wait(900); UiLayoutChecks.Layout(root, new Size(920, 820));
                    UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(updatesShots, "software-updates-end-light.png"));
                    window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                    UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(updatesShots, "software-updates-end-dark.png"));
                    Find<ScrollViewer>("ToolsScroll").ScrollToHome(); UiLayoutChecks.Wait(600);
                }
                UiLayoutChecks.Layout(root, new Size(920, 820));
                var card = Find<Border>("ToolFocusCard"); var allButton = Find<Button>("UpdateAllButton");
                double right = allButton.TranslatePoint(new Point(allButton.ActualWidth, 0), card).X;
                check(right <= card.ActualWidth - 8 && Find<TextBlock>("UpdatesSay").ActualWidth > 80, $"The head's buttons stay inside the card (right edge {right:0} of {card.ActualWidth:0})");

                // A run: Contoso really updates; Fabrikam's installer says it finished but the version stays, so it is NOT counted as updated.
                updater.Stuck.Add("Fabrikam.Player");
                int listsBefore = updater.Lists;
                var run = window.RunUpdatesAsync([(AppUpdateRow)Row("Contoso Editor"), (AppUpdateRow)Row("Fabrikam Player")], []);
                UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible); UiLayoutChecks.Wait(340);
                check(Text("ConsentTitle") == "Update 2 programs?" && Text("ConsentText").Contains("restore point first"), "Update asks first and says a restore point comes first: " + Text("ConsentText"));
                Click("ConsentConfirmButton");
                UiLayoutChecks.PumpUntil(() => run.IsCompleted && !window.UpdatesBusy); UiLayoutChecks.Wait(200);
                var fabrikam = Row("Fabrikam Player"); var contoso = Row("Contoso Editor");
                check(restorePoints.Created.Count == 1 && contoso.State == UpdateState.Done && window.UpdatedNowRows.Contains(contoso) && contoso.From == "1.0" && contoso.To == "2.0"
                    && window.UpdateLines.OfType<UpdateSubHead>().Any(head => head.Title == "Updated just now") && !window.AppUpdateRows.Contains(contoso),
                    "A restore point came first; the updated program moved to Up to date, Updated just now, still saying 1.0 → 2.0");
                check(fabrikam is { State: UpdateState.Failed, BadgeText: "Not updated", BadgeTone: BadgeTone.Risk, PrimaryText: "Try again", NewsTone: "warn" } && fabrikam.NewsLine.Contains("still 3.1")
                    && GroupOf("Needs you").Contains(fabrikam) && Text("UpdatesStatus").Contains("1 not updated"),
                    "A failed update is plain to see: a Risk badge Not updated, the reason, Try again, under Needs you: " + fabrikam.NewsLine);
                check(updater.Lists > listsBefore && Preferences.Load(prefsPath).AppUpdatesCount == 5 && window.UpdatesWaiting == 5,
                    "After the run the list asked again by itself and Home's tile went down to what still waits");
                // The program is open: one plain line. Then Try again works once it can be updated.
                updater.Stuck.Clear(); updater.Refuse.Add("Fabrikam.Player");
                _ = window.RunUpdatesAsync([(AppUpdateRow)fabrikam], [], asked: true);
                UiLayoutChecks.PumpUntil(() => !window.UpdatesBusy); UiLayoutChecks.Wait(100);
                check(fabrikam.State == UpdateState.Failed && fabrikam.NewsLine.Contains("is open"), "An installer that finds the program open says so in one line: " + fabrikam.NewsLine);
                updater.Refuse.Clear();
                _ = window.RunUpdatesAsync([(AppUpdateRow)fabrikam], [], asked: true);
                UiLayoutChecks.PumpUntil(() => !window.UpdatesBusy && fabrikam.State == UpdateState.Done); UiLayoutChecks.Wait(100);
                check(window.UpdatedNowRows.Contains(fabrikam) && Preferences.Load(prefsPath).AppUpdatesCount == 4, "Try again updates it and the tile follows");

                // Skip this version and Never update: kept in settings, shown under Not updated by Hush, with Undo.
                window.HoldUpdate(woodgrove, never: true);
                check(woodgrove.State == UpdateState.Never && Preferences.Load(prefsPath).UpdateNever.Contains("Woodgrove.Sync") && window.UpdateLines.OfType<UpdateSubHead>().Any(head => head.Title == "Not updated by Hush")
                    && window.UpdateLines.OfType<UpToDatePair>().Any(pair => pair.Left.UndoKey == "Woodgrove.Sync" || pair.Right?.UndoKey == "Woodgrove.Sync") && Preferences.Load(prefsPath).AppUpdatesCount == 3,
                    "Never update this program is remembered and listed under Not updated by Hush with Undo");
                window.UndoUpdateHold("Woodgrove.Sync");
                check(woodgrove.State == UpdateState.Ready && Preferences.Load(prefsPath).UpdateNever.Count == 0, "Undo puts it back");

                // Stop after this / Skip on the rows, and a driver install that has started must finish.
                updater.Versions["Contoso.Editor"] = "1.0"; updater.Versions["Fabrikam.Player"] = "3.1";
                Click("RefreshUpdatesButton"); UiLayoutChecks.PumpUntil(() => !window.UpdatesBusy && window.AppUpdateRows.Count(row => !row.MakerOnly) == 4); UiLayoutChecks.Wait(200);
                var runPrograms = window.AppUpdateRows.Where(row => row.Name is "Contoso Editor" or "Fabrikam Player").OrderBy(row => row.Name, StringComparer.Ordinal).ToList();
                var runDriver = window.DriverUpdateRows.First();
                int updatedAtStart = updater.Updated.Count, installedAtStart = drivers.Installed.Count;
                updater.Hold = new();
                _ = window.RunUpdatesAsync(runPrograms, [runDriver], asked: true);
                UiLayoutChecks.PumpUntil(() => runPrograms[0].State == UpdateState.Updating && runPrograms[0].RunText == "Stop after this");
                check(runPrograms[1].RunText == "Skip" && runDriver.RunText == "Skip" && runPrograms[0].BarVisibility == Visibility.Visible && runPrograms[1].WaitingVisibility == Visibility.Visible,
                    "While a run installs, the updating row offers Stop after this and the waiting rows Skip");
                // The updating row's own bar is really on screen and filling (not only its model says so).
                UiLayoutChecks.Wait(600); UiLayoutChecks.Layout(root, new Size(920, 820));
                var updatingBar = UiLayoutChecks.Descendants<Border>(Find<ItemsControl>("UpdatesList")).FirstOrDefault(bar => bar.Name == "UpdateProgress" && bar.DataContext == runPrograms[0]);
                check(updatingBar is { IsVisible: true, Opacity: > 0.9 } && EasedProgress.Shown(updatingBar) > 0,
                    $"The updating program's row shows its own bar, filling ({(updatingBar == null ? "no bar" : updatingBar.Visibility + ", " + EasedProgress.Shown(updatingBar).ToString("P0"))})");
                window.StopOrSkipUpdate(runDriver); window.StopOrSkipUpdate(runPrograms[0]);
                updater.Hold.SetResult(); updater.Hold = null;
                UiLayoutChecks.PumpUntil(() => !window.UpdatesBusy); UiLayoutChecks.Wait(200);
                check(updater.Updated.Skip(updatedAtStart).SequenceEqual([runPrograms[0].Update.Id]) && drivers.Installed.Count == installedAtStart && Text("UpdatesStatus").Contains("stopped"),
                    "The program that was updating finished; the rest were not started, and the status says so: " + Text("UpdatesStatus"));
                // A driver that "succeeded with errors" is not shown as installed; the batch must finish once it starts.
                var gpu = window.DriverUpdateRows.Single(row => row.Driver.UpdateId == "gpu-1");
                drivers.WithErrors.Add("gpu-1"); drivers.Hold = new();
                _ = window.RunUpdatesAsync([], [gpu], asked: true);
                UiLayoutChecks.PumpUntil(() => gpu.State == UpdateState.Updating);
                check(Find<MustFinishLine>("UpdatesMustFinish").Shown.Contains("must finish") && !gpu.CanRun, "A driver install that has started shows why it must finish and offers no stop");
                drivers.Hold.SetResult(); drivers.Hold = null;
                UiLayoutChecks.PumpUntil(() => !window.UpdatesBusy);
                check(gpu is { State: UpdateState.Failed, BadgeText: "Not updated" } && gpu.NewsLine.StartsWith("Not fully installed") && Find<MustFinishLine>("UpdatesMustFinish").Shown.Length == 0,
                    "A driver that installed with errors is Not updated, with Windows' reason in plain words: " + gpu.NewsLine);
                drivers.WithErrors.Clear();

                // Update on a program newer from its maker installs the maker's release (through the fake app installer) and checks the version afterwards.
                var makerRow = window.AppUpdateRows.Single(row => row.Name == "Litware Shell");
                var makerRun = window.RunUpdatesAsync([makerRow], [], asked: true);
                UiLayoutChecks.PumpUntil(() => makerRun.IsCompleted && !window.UpdatesBusy); UiLayoutChecks.Wait(200);
                check(updater.MakerUpdated.SequenceEqual(["Litware.Shell@shell-1.2"]) && makerRow.State == UpdateState.Done && window.UpdatedNowRows.Contains(makerRow)
                    && !window.AppUpdateRows.Any(row => row.Name == "Litware Shell"),
                    "Update installs the maker's newer release and it counts only once the version changed");
                // Without administrator mode drivers wait under Needs you with Restart as administrator; Windows Update off is said and offered back on.
                AdminMode.Elevation = new FixedElevation(false);
                Click("RefreshUpdatesButton"); UiLayoutChecks.PumpUntil(() => !window.UpdatesBusy); UiLayoutChecks.Wait(100);
                check(window.DriverUpdateRows.Count > 0 && window.DriverUpdateRows.All(row => row.State is UpdateState.NeedsAdmin or UpdateState.Failed && GroupOf("Needs you").Contains(row))
                    && window.DriverUpdateRows.Any(row => row.PrimaryText == "Restart as administrator"),
                    "Without administrator mode the drivers wait under Needs you with Restart as administrator");
                drivers.UpdateOff = true;
                Click("RefreshUpdatesButton"); UiLayoutChecks.PumpUntil(() => !window.UpdatesBusy); UiLayoutChecks.Wait(100);
                check(Text("UpdatesStatus").Contains("Windows Update is off") && Find<FrameworkElement>("DriversUpdateOnButton").Visibility == Visibility.Visible && window.DriverUpdateRows.Count == 0,
                    "With Windows Update off the card says so and offers to turn it back on right here");
                drivers.UpdateOff = false;
                // The honest Store apps line: Hush does not check them and opens the Store's own page.
                string? openedPage = null; var previousOpener = MainWindow.LinkOpener; MainWindow.LinkOpener = page => openedPage = page;
                try { Click("OpenStoreUpdatesButton"); } finally { MainWindow.LinkOpener = previousOpener; }
                check(Find<FrameworkElement>("StoreUpdatesRow").Visibility == Visibility.Visible && openedPage == "ms-windows-store://downloadsandupdates", "The Store apps line opens the Store's own updates page");
            }
            finally { MainWindow.RestorePoints = oldRestore; }

            // Duplicates.
            var dup = Find<Expander>("ToolsDuplicatesSection"); dup.IsExpanded = true; UiLayoutChecks.Wait(200);
            window.AddDuplicateFolders([folder]);
            _ = window.FindDuplicatesAsync();
            UiLayoutChecks.PumpUntil(() => window.FoundFileRows.Count == 2);
            check(window.FoundFileRows.All(row => !row.Checked), "Duplicates are listed with nothing ticked");
            check(window.PlaceChips.Single().Checked && Find<Button>("DuplicateSearchButton").Content as string == "Find in 1 place" && Find<SummaryCard>("DuplicateSummaryCard").IsVisible && Find<SummaryCard>("DuplicateSummaryCard").Summary is { CanTick: false, First.Count: > 0 },
                "Duplicate and large files starts friendly (an added folder is a ticked chip, the button says how many places) and shows a summary before the list (owner, November 20, 2026)");
            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string dupShots) { UiLayoutChecks.Wait(800); UiLayoutChecks.Layout(root, new Size(920, 820)); UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(dupShots, "duplicates-dark.png")); }
            window.FoundFileRows[0].Checked = true; window.FoundFileRows[1].Checked = true;
            check(window.FoundFileRows.Count(row => row.Checked) == 1, "The second copy cannot be ticked too");
            Click("DuplicateRecycleButton"); UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible); UiLayoutChecks.Wait(340);
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => Text("DuplicatesStatus").StartsWith("Moved"));
            check(Directory.GetFiles(folder).Length == 1, "One copy went to the Recycle Bin, one stays");

            // Disk check.
            var diskCard = Find<Expander>("ToolsDiskSection"); diskCard.IsExpanded = true;
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("DiskTop").IsVisible);
            var diskRow = window.DiskRows.Single();
            check(Text("DiskSay") == "Your drive looks fine." && diskRow.Word == "Healthy" && diskRow.Line == "Nothing to do." && !Find<WaitSteps>("DiskWait").IsVisible
                && !Find<FrameworkElement>("DiskDetails").IsVisible && new[] { "DiskStatus", "DiskSummary", "DiskHealthRow" }.All(name => window.FindName(name) == null),
                "Disk check (round 2, pick A): one top line, one card per drive with one badge and one line, details closed, each result said once");
            var mixed = new[] { new DiskDriveRow(new(@"C:\", "C")) { Health = new("a", "SSD", "Healthy") }, new DiskDriveRow(new(@"D:\", "Data (D:)")) { Health = new("b", "HDD", "Warning") }, new DiskDriveRow(new(@"E:\", "E")) };
            check(MainWindow.DiskSummaryWords(mixed) == ("1 of 3 drives look fine.", "Data (D:) needs a look.") && mixed[2].Word == "Not reported" && mixed[2].FactsNote.Length > 0,
                "The top line counts only drives that report fine and names the one that needs a look");
            UiLayoutChecks.Descendants<Button>(Find<ItemsControl>("DiskDrivesList")).First().RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("DiskDetails").IsVisible);
            check(diskRow.Selected && window.DiskOpenRow == diskRow && diskRow.File == "" && Find<Button>("DiskCheckButton").IsVisible, "Details opens one panel for that drive with its file check");
            Click("DiskCheckButton");
            UiLayoutChecks.PumpUntil(() => Find<Button>("DiskRepairButton").IsVisible);
            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string diskShots)
            {
                UiLayoutChecks.Wait(300); UiLayoutChecks.Layout(root, new Size(920, 820)); UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(diskShots, "disk-check-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820)); UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(diskShots, "disk-check-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }
            check(diskRow.File == "errors" && diskRow.FileBadge == "File errors found" && diskRow.Line.Contains("repair") && diskRow.Word == "Healthy", "A file check with errors offers a repair at the next restart; the drive's own report stays its badge");
            Click("DiskRepairButton"); UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible); UiLayoutChecks.Wait(340);
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => disk.Repairs.Count == 1);
            check(diskRow.File == "booked" && diskRow.FileText.Contains("next time"), "After the repair is booked, Details says so once");
            check(disk.Repairs.Single() == "Z:\\", "The repair is scheduled only after asking");

            UiLayoutChecks.Layout(root, new Size(920, 820));
            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string shots)
            {
                window.ShowTool("Updates"); UiLayoutChecks.Wait(150); UiLayoutChecks.Layout(root, new Size(920, 820));   // one tool at a time in the card (Phase D)
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(shots, "systemcare-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(shots, "systemcare-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }
        }
        finally
        {
            window.Close();
            MainWindow.SoftwareUpdaterFactory = oldUpdater; MainWindow.DriverUpdatesFactory = oldDrivers; AdminMode.Elevation = oldElevation; MainWindow.DiskCheckFactory = oldDisk; MainWindow.DiskDrivesFactory = oldDrives; MainWindow.DuplicateMinimumBytes = oldMin; MainWindow.RecycleForTests = oldRecycle;
        }
    }
}
