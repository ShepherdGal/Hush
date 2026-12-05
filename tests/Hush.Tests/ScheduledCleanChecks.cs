using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Hush;

// Phase 5, feature 5: clean on a schedule while Hush is closed. The task definition (per-user, own rights, the running exe, weekly or daily), keeping it in
// step, removal when off and by uninstall (a fake task: never a real one), and the --scheduled-clean run on fixtures (Safe only, keep-list, the one-Hush lock,
// consent, the result line, Cleaning History). Never a real task or a real clean of this PC.
internal static class ScheduledCleanChecks
{
    internal sealed class FakeTask : IScheduledCleanTask
    {
        internal string? Xml;
        internal int Writes, Removes;
        internal bool Fail;
        public string? Read() => Xml;
        public void Write(string xml) { if (Fail) throw new IOException("Windows refused the task."); Xml = xml; Writes++; }
        public void Remove() { if (Fail) throw new IOException("Windows refused the task."); Xml = null; Removes++; }
    }

    private sealed class Held : IDisposable { public void Dispose() { } }

    private static string Make(string folder, string name, int length)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, name);
        File.WriteAllBytes(path, new byte[length]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-30)); File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-30));
        return path;
    }

    internal static void Run(string fixture, Action<bool, string> check)
    {
        // The task definition.
        const string sid = "S-1-5-21-1000-1000-1000-1001";
        string exe = Path.Combine(fixture, "sched-app", "Hush.exe");
        string weekly = ScheduledClean.TaskXml(exe, sid, CleanSchedule.Weekly), daily = ScheduledClean.TaskXml(exe, sid, CleanSchedule.Daily);
        check(weekly.Contains("<UserId>" + sid + "</UserId>") && weekly.Contains("<LogonType>InteractiveToken</LogonType>") && weekly.Contains("<RunLevel>LeastPrivilege</RunLevel>")
            && !weekly.Contains("HighestAvailable") && weekly.Contains("<Command>" + exe + "</Command>") && weekly.Contains("<Arguments>--scheduled-clean</Arguments>"),
            "The scheduled clean's task is for this user only, with their own rights (never the highest), and starts the running exe with --scheduled-clean");
        check(weekly.Contains("<ScheduleByWeek>") && weekly.Contains("<Sunday />") && !weekly.Contains("ScheduleByDay") && daily.Contains("<DaysInterval>1</DaysInterval>") && !daily.Contains("ScheduleByWeek")
            && weekly.Contains("<StartWhenAvailable>true</StartWhenAvailable>") && weekly.Contains("<DisallowStartIfOnBatteries>true</DisallowStartIfOnBatteries>")
            && weekly.Contains("<ExecutionTimeLimit>PT1H</ExecutionTimeLimit>") && ScheduledClean.Describe(weekly) == (exe, CleanSchedule.Weekly) && ScheduledClean.Describe(daily).Schedule == CleanSchedule.Daily,
            "Weekly runs on Sundays and Daily every day, at noon; a missed run happens later, never on battery, one hour at most");
        check(ScheduledClean.TaskName != AdminMode.TaskName && TaskTuning.IsNeverTouch(@"\" + ScheduledClean.TaskName),
            "It is its own task (never the administrator task), and the Tasks card never offers it");

        // Kept in step: registered when chosen, rewritten only when the exe or the schedule changed, removed when off.
        var task = new FakeTask();
        check(!ScheduledClean.Sync(task, CleanSchedule.Off, exe, sid) && task.Writes == 0 && task.Removes == 0, "Off with no task changes nothing");
        check(ScheduledClean.Sync(task, CleanSchedule.Weekly, exe, sid) && task.Writes == 1 && !ScheduledClean.Sync(task, CleanSchedule.Weekly, exe, sid) && task.Writes == 1,
            "Choosing Weekly registers the task once; the same choice again writes nothing");
        string moved = Path.Combine(fixture, "sched-moved", "Hush.exe");
        check(ScheduledClean.Sync(task, CleanSchedule.Weekly, moved, sid) && ScheduledClean.Describe(task.Xml).Exe == moved
            && ScheduledClean.Sync(task, CleanSchedule.Daily, moved, sid) && ScheduledClean.Describe(task.Xml).Schedule == CleanSchedule.Daily,
            "A moved copy of Hush re-points the task at itself, and a new schedule rewrites it");
        check(ScheduledClean.Sync(task, CleanSchedule.Off, moved, sid) && task.Xml == null && task.Removes == 1, "Choosing Off removes the task");
        var loc = new SetupLocations(Path.Combine(fixture, "sched-install"), Path.Combine(fixture, "sched-start"), Path.Combine(fixture, "sched-desktop"), @"Software\Hush.TestFixtures\" + Guid.NewGuid().ToString("N"), Path.Combine(fixture, "sched-data-setup"));
        var installed = new FakeTask { Xml = weekly };
        check(HushSetup.Uninstall(loc, false, null, null, null, installed).Success && installed.Xml == null, "Uninstalling Hush removes the scheduled clean's task");

        // Settings: a schedule needs its own consent; a hand-edited one without it reads as off.
        string prefsFile = Path.Combine(fixture, "sched-prefs.json");
        File.WriteAllText(prefsFile, "{\"Boost\":{\"Schedule\":\"daily\",\"ScheduleConsent\":false}}");
        check(Preferences.Load(prefsFile).Boost.Schedule == "off", "A schedule without the recorded consent reads as off");
        File.WriteAllText(prefsFile, "{\"Boost\":{\"Schedule\":\"WEEKLY\",\"ScheduleConsent\":true}}");
        check(Preferences.Load(prefsFile).Boost.Schedule == "weekly" && new Preferences().Boost.Schedule == "off", "A schedule with consent is kept; everyone starts with Off");

        // The run on fixtures.
        string data = Path.Combine(fixture, "sched-data");
        string safe = Path.Combine(fixture, "sched-safe"), review = Path.Combine(fixture, "sched-review");
        var safeFiles = Enumerable.Range(0, 3).Select(i => Make(safe, $"s{i}.tmp", 2048)).ToArray();
        string kept = Make(safe, "keep-me.tmp", 2048), cache = Make(review, "cache.bin", 4096);
        var prefs = new Preferences();
        prefs.Boost.Schedule = "weekly"; prefs.Boost.ScheduleConsent = true; prefs.KeepFiles = [kept];
        string runPrefs = Path.Combine(data, "settings.json");
        Directory.CreateDirectory(data); prefs.Save(runPrefs);
        CleanupEngine Engine() => new([new(safe, "User temp", CleanupKind.Temp, TimeSpan.Zero, Category: "Temp"),
            new(review, "Chrome cache", CleanupKind.Cache, TimeSpan.Zero, Category: "BrowserChrome")], dataDirectory: data);
        ScheduledClean.RunContext Context(Func<IDisposable?> lockOf, bool signedIn = true) => new(runPrefs, data, Engine, lockOf, () => signedIn);

        string lockName = SingleInstance.NameFor("HushTest-" + Guid.NewGuid().ToString("N"));
        using (var open = SingleInstance.TryAcquire(lockName))
        {
            var skipped = ScheduledClean.Run(Context(() => SingleInstance.TryAcquire(lockName)));
            check(open != null && skipped.Result == "skipped" && skipped.Reason == "Hush was open" && safeFiles.All(File.Exists),
                "While another Hush holds the one-Hush lock the scheduled clean is skipped and touches nothing");
        }
        check(ScheduledClean.LastRun(data) is { Result: "skipped" } last && last.Describe(DateTime.Now).Contains("skipped, Hush was open"), "The skip is logged and Settings can say so in one line");
        check(ScheduledClean.Run(Context(() => new Held(), signedIn: false)) is { Result: "skipped" } other && other.Reason.Contains("another account") && safeFiles.All(File.Exists),
            "As another account than the one signed in it is skipped");
        prefs.Boost.ScheduleConsent = false; prefs.Save(runPrefs);
        check(ScheduledClean.Run(Context(() => new Held())) is { Result: "skipped" } off && off.Reason.Contains("off") && safeFiles.All(File.Exists), "Without the consent (or with Off) nothing is cleaned");
        prefs.Boost.ScheduleConsent = true; prefs.Save(runPrefs);
        check(!ScheduledClean.StopRunning(TimeSpan.FromMilliseconds(10)), "With no scheduled clean running, a start has nothing to stop");

        var cleaned = ScheduledClean.Run(Context(() => new Held()));
        check(cleaned.Result == "cleaned" && cleaned.Deleted == 3 && cleaned.Bytes == 3 * 2048 && safeFiles.All(path => !File.Exists(path)) && File.Exists(kept) && File.Exists(cache),
            "The scheduled clean removes only the Safe fixture items, keeps what is on the Never clean list and leaves Review items alone");
        check(ScheduledClean.LastRun(data) is { Result: "cleaned", Deleted: 3 } line && line.Describe(DateTime.Now).StartsWith("Last run Today", StringComparison.Ordinal)
            && line.Describe(DateTime.Now).Contains(Sizes.Format(3 * 2048)) && !line.Describe(DateTime.Now).Contains("faster", StringComparison.OrdinalIgnoreCase),
            "Its result is written to Logs\\scheduled-clean.jsonl and read back as one honest line");
        var history = CleaningHistory.Read(Path.Combine(data, "Logs"), CancellationToken.None);
        check(history.Bytes == 3 * 2048 && history.Runs.Count == 1, "Cleaning History shows the scheduled clean (it goes through the engine's own audit log)");
        check(ScheduledClean.Run(Context(() => new Held())).Result == "nothing", "With nothing Safe left it cleans nothing and says so");
    }

    // Settings > Smart Boost > Clean on a schedule, with real controls and a fake task.
    internal static void RunUi(CleanupEngine engine, string fixture, Action<bool, string> check)
    {
        string folder = Path.Combine(fixture, "schedule-ui"); Directory.CreateDirectory(folder);
        string preferences = Path.Combine(folder, "settings.json");
        new Preferences { TermsAccepted = Terms.Version, RunAsAdmin = false, ProMode = true }.Save(preferences);
        var task = new FakeTask();
        var oldTask = MainWindow.ScheduledCleanTask; MainWindow.ScheduledCleanTask = task;
        var window = new MainWindow(engine, preferencesPath: preferences, serviceSystem: ServiceChecks.Pc(), taskSystem: TaskChecks.Pc()) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var root = (FrameworkElement)window.Content;
            T Find<T>(string name) where T : class => (T)window.FindName(name);
            void Click(string name) => Find<ButtonBase>(name).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            void Choose(string name) { Find<RadioButton>(name).IsChecked = true; Click(name); }
            Click("SettingsButton"); UiLayoutChecks.PumpUntil(() => !window.IsPageTransitioning); UiLayoutChecks.Wait(300);
            UiLayoutChecks.Layout(root, new Size(920, 820));
            check(Find<RadioButton>("ScheduleOff").IsChecked == true && Find<FrameworkElement>("ScheduleRow").IsVisible && Find<FrameworkElement>("ScheduleRow").IsDescendantOf(Find<FrameworkElement>("SettingsBoostSection"))
                && Find<TextBlock>("ScheduleLine").Text.Contains("after you agree once") && task.Writes == 0,
                "Clean on a schedule sits in Smart Boost, starts Off and registers nothing");

            Choose("ScheduleWeekly");
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible); UiLayoutChecks.Wait(260);
            check(Find<TextBlock>("ConsentTitle").Text == MainWindow.ScheduleConsentTitle && Find<TextBlock>("ConsentText").Text.Contains("Safe items") && task.Xml == null,
                "Weekly first asks the one-time consent and registers nothing before the answer");
            Click("ConsentCancelButton");
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility != Visibility.Visible); UiLayoutChecks.Wait(100);
            check(task.Xml == null && Find<RadioButton>("ScheduleOff").IsChecked == true && !Preferences.Load(preferences).Boost.ScheduleConsent, "Not now leaves it Off");

            Choose("ScheduleWeekly");
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible); UiLayoutChecks.Wait(260);
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => task.Xml != null && Preferences.Load(preferences).Boost.Schedule == "weekly"); UiLayoutChecks.Wait(200);
            var saved = Preferences.Load(preferences).Boost;
            check(saved.ScheduleConsent && ScheduledClean.Describe(task.Xml) == (Environment.ProcessPath, CleanSchedule.Weekly)
                && Find<TextBlock>("ScheduleLine").Text == "Every Sunday at noon · not run yet" && Find<TextBlock>("BoostSummary").Text.Contains("Cleans weekly"),
                "After the consent the weekly task points at the running exe, the choice is saved and the row says when it runs");

            Choose("ScheduleDaily");
            UiLayoutChecks.PumpUntil(() => ScheduledClean.Describe(task.Xml).Schedule == CleanSchedule.Daily); UiLayoutChecks.Wait(100);
            check(Find<FrameworkElement>("ConsentOverlay").Visibility != Visibility.Visible && Preferences.Load(preferences).Boost.Schedule == "daily", "Daily after that asks nothing again");

            // The last run's result in one line (a fixture run that finds nothing, written to this window's data folder).
            var context = new ScheduledClean.RunContext(preferences, folder, () => new CleanupEngine([], dataDirectory: folder), () => new Held(), () => true);
            ScheduledClean.Run(context);
            window.RefreshScheduleRow();
            check(Find<TextBlock>("ScheduleLine").Text.StartsWith("Last run Today", StringComparison.Ordinal) && Find<TextBlock>("ScheduleLine").Text.Contains("nothing Safe to clean"),
                "The row shows the last scheduled run's result in one line");

            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string shots)
            {
                UiLayoutChecks.Wait(200); UiLayoutChecks.Layout(root, new Size(920, 820));
                var scroll = Find<ScrollViewer>("WindowsSettingsScroll");
                scroll.ScrollToVerticalOffset(Find<FrameworkElement>("ScheduleRow").TranslatePoint(new Point(0, 0), Find<FrameworkElement>("SettingsSectionsPanel")).Y - 260);
                UiLayoutChecks.Wait(300); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(shots, "settings-schedule-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(shots, "settings-schedule-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); scroll.ScrollToTop();
            }

            task.Fail = true;
            Choose("ScheduleOff");
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible); UiLayoutChecks.Wait(260);
            check(Find<TextBlock>("ConsentText").Text.Contains("nothing was changed") && Find<RadioButton>("ScheduleDaily").IsChecked == true && Preferences.Load(preferences).Boost.Schedule == "daily",
                "When Windows refuses, the choice goes back to what is really true and the popup says nothing was changed");
            Click("ConsentCancelButton");
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility != Visibility.Visible);
            task.Fail = false;
            Choose("ScheduleOff");
            UiLayoutChecks.PumpUntil(() => task.Xml == null); UiLayoutChecks.Wait(100);
            check(task.Xml == null && Preferences.Load(preferences).Boost.Schedule == "off" && Find<FrameworkElement>("ConsentOverlay").Visibility != Visibility.Visible,
                "Off removes the task without asking");
        }
        finally { window.Close(); MainWindow.ScheduledCleanTask = oldTask; }
    }
}
