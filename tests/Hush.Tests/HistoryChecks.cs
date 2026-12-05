using System.IO;
using System.Windows;
using System.Windows.Controls;
using Hush;

// Phase 5 (3-4), December 5, 2026: Tools > History. Cleaning History adds up only what the clean logs say was deleted (honest totals, "Other" for logs
// without a category, bounded and cancellable); a clean now writes the item's category. Changes and Undo lists what the fake histories hold, reads nothing
// before it is opened, and its Undo goes through the existing Review changes path (fakes only: never a real service, backup or log).
internal static class HistoryChecks
{
    internal static void RunEngine(string fixture, Action<bool, string> check)
    {
        string logs = Path.Combine(fixture, "history-logs");
        Directory.CreateDirectory(logs);
        static string Line(string path, string status, long bytes = -1, string? category = null) =>
            "{\"utc\":\"2026-12-01T10:00:00.0000000Z\",\"path\":" + System.Text.Json.JsonSerializer.Serialize(path) + ",\"status\":" + System.Text.Json.JsonSerializer.Serialize(status)
            + (bytes >= 0 ? ",\"bytes\":" + bytes : "") + (category != null ? ",\"category\":\"" + category + "\"" : "") + "}";
        // A new-format clean: three deleted files in two categories, one skipped, intent lines and an emptied folder that carry no size.
        File.WriteAllLines(Path.Combine(logs, "cleanup-20261203-101500-aaaa.jsonl"),
        [
            Line(@"C:\T\a.tmp", "requested"), Line(@"C:\T\a.tmp", "Deleted", 100, "Temp"), Line(@"C:\T\b.tmp", "Deleted", 200, "Temp"),
            Line(@"C:\T\Deleted.db", "Deleted", 1000, "Thumbnails"), Line(@"C:\T\c.tmp", "Skipped: in use", 999, "Temp"), Line(@"C:\T\sub", "Removed empty folder"),
            Line("C:\\T\\\"status\":\"Deleted\".tmp", "Skipped: odd name", 5, "Temp"),
        ]);
        // An older clean, logged before the category was written: it counts as Other.
        File.WriteAllLines(Path.Combine(logs, "cleanup-20261101-090000-bbbb.jsonl"), [Line(@"C:\T\old.tmp", "Deleted", 50)]);
        // A clean that deleted nothing is not shown as a clean.
        File.WriteAllLines(Path.Combine(logs, "cleanup-20261102-090000-cccc.jsonl"), [Line(@"C:\T\x.tmp", "Skipped: in use", 7, "Temp")]);
        File.WriteAllText(Path.Combine(logs, "boost.jsonl"), "{\"utc\":\"2026-12-01T10:00:00Z\",\"memoryReleasedBytes\":123456}\n");
        var history = CleaningHistory.Read(logs, CancellationToken.None);
        check(history.Runs.Count == 2 && history.Bytes == 1350 && history.Files == 4 && !history.Stopped && history.OlderNotRead == 0,
            $"Cleaning History adds up only deleted items' logged sizes, one clean per log, skips cleans that deleted nothing and Boost ({history.Runs.Count} cleans, {history.Bytes} bytes, {history.Files} items)");
        check(history.ByCategory.Select(total => (total.Id, total.Bytes)).SequenceEqual([("Thumbnails", 1000L), ("Temp", 300L), (CleaningHistory.Other, 50L)])
            && history.Runs[0].When == new DateTime(2026, 12, 3, 10, 15, 0) && history.ByCategory[0].Name == "Thumbnail Cache",
            "Totals by kind of item, largest first, with logs that name no category counted as Other, and each clean's time from its log");
        var newest = CleaningHistory.Read(logs, CancellationToken.None, maxLogs: 1);
        check(newest.Runs.Count == 1 && newest.OlderNotRead == 2 && newest.Bytes == 1300, "Reading is bounded to the newest logs and says how many older ones were not read");
        using (var stop = new CancellationTokenSource())
        {
            stop.Cancel();
            var stopped = CleaningHistory.Read(logs, stop.Token);
            check(stopped.Stopped && stopped.Runs.Count == 0, "A stopped read says so and claims nothing it did not read");
        }

        // The engine writes the category on each outcome line, and Cleaning History reads it back (fixture files only).
        string root = Path.Combine(fixture, "history-clean");
        Directory.CreateDirectory(root);
        string file = Path.Combine(root, "old.tmp");
        File.WriteAllText(file, "synthetic test data");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-40)); File.SetCreationTimeUtc(file, DateTime.UtcNow.AddDays(-40));
        string data = Path.Combine(fixture, "history-data");
        var engine = new CleanupEngine([new(root, "Fixture temp", CleanupKind.Temp, TimeSpan.FromDays(2), Category: "Temp")], dataDirectory: data);
        var result = engine.Clean(engine.Scan(null, CancellationToken.None).Items, null, CancellationToken.None);
        var read = CleaningHistory.Read(Path.Combine(data, "Logs"), CancellationToken.None);
        check(result.Deleted == 1 && File.ReadAllText(result.LogPath).Contains("\"category\":\"Temp\"", StringComparison.Ordinal)
            && read.Runs.Count == 1 && read.Bytes == 19 && read.ByCategory.Single().Id == "Temp",
            "A clean's log names each item's category, and Cleaning History reads the real log back");

        // Change logs give each change its time: the newest line per id wins; a damaged line is skipped.
        string changeLog = Path.Combine(fixture, "history-services.jsonl");
        File.WriteAllLines(changeLog, ["{\"utc\":\"2026-11-01T08:00:00Z\",\"service\":\"Fax\"}", "not json", "{\"utc\":\"2026-11-02T08:00:00Z\",\"service\":\"fax\"}"]);
        var times = ChangeKinds.LastLogged(changeLog, "service");
        check(times.Count == 1 && times["FAX"] == new DateTime(2026, 11, 2, 8, 0, 0, DateTimeKind.Utc).ToLocalTime(), "Each change's time comes from Hush's own change log, newest first");
    }

    internal static void RunUi(CleanupEngine engine, string fixture, Action<bool, string> check)
    {
        string data = Path.Combine(fixture, "history-ui");
        Directory.CreateDirectory(data);
        var pc = new ServiceChecks.FakeServices();
        pc.All.Add(new ServiceInfo("Fax", "Fax", 0x10, 2, false, @"C:\Windows\System32\fxssvc.exe", false, 0));
        var oldFactory = MainWindow.ServiceSystemFactory;
        MainWindow.ServiceSystemFactory = () => pc;
        // Fake histories: Hush turned Fax off earlier (through the tool's own Apply), and kept a copy of a removed browser add-on.
        var tuning = new ServiceTuning(pc, Path.Combine(data, "Windows settings"));
        tuning.Apply(["Fax"]);
        Directory.CreateDirectory(Path.Combine(data, "Extension backups", "20261201-101500 Firefox"));
        File.WriteAllText(Path.Combine(data, "Extension backups", "20261201-101500 Firefox", "blocker.xpi"), "synthetic");
        Directory.CreateDirectory(Path.Combine(data, "Logs"));
        File.WriteAllLines(Path.Combine(data, "Logs", "cleanup-20261203-101500-aaaa.jsonl"),
            ["{\"utc\":\"2026-12-03T10:15:00Z\",\"path\":\"C:\\\\T\\\\a.tmp\",\"status\":\"Deleted\",\"bytes\":1048576,\"category\":\"Temp\"}"]);
        int readsBefore = pc.ReadCalls;
        // Windows settings read from a fixture store with its history in the throw-away folder (never the PC's real history).
        var window = new MainWindow(engine, preferencesPath: Path.Combine(data, "preferences.json"),
            windowsSettings: new WindowsSettingsService(new ThemeMotionChecks.ReadOnlyFixtureStore(), Path.Combine(data, "Windows settings"))) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var root = (FrameworkElement)window.Content;
            T Find<T>(string name) where T : class => (T)window.FindName(name);
            void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            string Text(string name) => Find<TextBlock>(name).Text;
            Click("ToolsButton");
            UiLayoutChecks.PumpUntil(() => !window.IsPageTransitioning); UiLayoutChecks.Wait(300);
            check(window.ToolRail.Any(entry => entry.Key == "History") && window.ChangeEntries.Count == 0 && window.CleanHistory.Runs.Count == 0 && pc.ReadCalls == readsBefore
                && !Find<Expander>("ToolsChangesSection").IsExpanded && !Find<Expander>("ToolsCleanHistorySection").IsExpanded,
                "Tools has a History category, and nothing of it is read before it is opened");

            window.ShowTool("Changes");
            UiLayoutChecks.PumpUntil(() => window.ChangeEntries.Count > 0 && Find<Button>("RefreshChangesButton").IsEnabled); UiLayoutChecks.Wait(400);
            var fax = window.ChangeEntries.FirstOrDefault(entry => entry.Kind == "Services" && entry.Key == "Fax");
            check(fax is { Action: "Undo" } && window.ChangeEntries.Any(entry => entry.Kind == "Extensions" && entry.Title == "blocker.xpi" && entry.When == new DateTime(2026, 12, 1, 10, 15, 0))
                && window.ChangeTabs.Select(tab => tab.Key).Contains("Services") && window.OpenChangeTab == window.ChangeTabs[0].Key,
                $"Changes and Undo lists what the histories hold, grouped in tabs by kind ({string.Join(", ", window.ChangeEntries.Select(entry => entry.Kind + ":" + entry.Title))})");
            window.ShowChangeTab("Services");
            UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string shots)
            {
                Directory.CreateDirectory(shots);
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(shots, "tools-changes-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(shots, "tools-changes-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }
            // Undo goes through the one Review changes confirmation (asks first), then ServiceTuning.Undo through the fake; the list is read again.
            _ = window.UndoChangeAsync(fax!);
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible); UiLayoutChecks.Wait(340);
            check(Text("ConsentTitle") == "Apply 1 change?" && Text("ConsentText").Contains("Services to turn back on (1)") && pc.All[0].Start == 4,
                "Undo asks first, in the same Review changes confirmation, and nothing has changed yet");
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ResultOverlay").Visibility == Visibility.Visible); UiLayoutChecks.Wait(340);
            check(pc.All[0].Start == 2 && !window.Services.HasChanges && Text("ResultTitle") == "Changes applied", "The existing Undo put the service back as it was and the result popup says so");
            Click("ResultOkButton");
            UiLayoutChecks.PumpUntil(() => window.ChangeEntries.All(entry => entry.Kind != "Services") && Find<Button>("RefreshChangesButton").IsEnabled);
            check(window.ChangeEntries.All(entry => entry.Kind != "Services") && window.ServiceChoices.All(choice => !choice.Selected), "After the Undo the list no longer shows it, and nothing stays staged");

            window.ShowTool("CleanHistory");
            UiLayoutChecks.PumpUntil(() => window.CleanHistory.Runs.Count > 0 && Find<Button>("RefreshCleanHistoryButton").IsEnabled); UiLayoutChecks.Wait(400);
            check(Text("CleanHistoryTotal") == Sizes.Format(1048576) && Text("CleanHistoryCount") == "1" && window.CleanRunsShown.Count == 1
                && Text("CleanHistorySummary").StartsWith("About ", StringComparison.Ordinal) && !Text("CleanHistoryNote").Contains("faster", StringComparison.OrdinalIgnoreCase),
                "Cleaning History shows the logged total (about), each clean, and no speed claim");
            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string historyShots)
            {
                UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(historyShots, "tools-clean-history-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(historyShots, "tools-clean-history-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }
        }
        finally { window.Close(); MainWindow.ServiceSystemFactory = oldFactory; }
    }
}
