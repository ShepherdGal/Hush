using System.Windows;

namespace Hush;

public partial class App : Application
{
    // Smooth wheel scrolling for every ScrollViewer in the app (one class handler; see SmoothScroll).
    static App() { SmoothScroll.Install(); ScrollSteps.Install(); }

    // One Hush at a time: held for the life of the process, released only to hand over to an elevated copy of ourselves.
    private static SingleInstance? singleInstance;
    internal static void ReleaseSingleInstance() { singleInstance?.Dispose(); singleInstance = null; }
    internal static bool ReacquireSingleInstance() { singleInstance ??= SingleInstance.TryAcquire(SingleInstance.NameFor()); return singleInstance != null; }
    private static string QuoteArguments(IEnumerable<string> args) => string.Join(" ", args.Select(a => a.Contains(' ', StringComparison.Ordinal) || a.Length == 0 ? "\"" + a + "\"" : a));

    // Starts a copy of Hush through Windows (task or permission prompt) after letting go of the one-at-a-time lock, so the new copy can take it.
    internal static bool HandOver(Func<bool> start)
    {
        ReleaseSingleInstance();
        bool started = false;
        try { started = start(); } catch { }
        if (!started) ReacquireSingleInstance();
        return started;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length == 2 && e.Args[0] == "--apply-update")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await UpdateInstaller.ApplyAsync(e.Args[1]));
            return;
        }
        if (e.Args.Length is 2 or 3 && e.Args[0] == "--finish-uninstall")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await HushSetup.FinishUninstallAsync(e.Args[1], e.Args.Length == 3 && e.Args[2] is "user" or "admin" ? e.Args[2] : "all"));
            return;
        }
        RefreshRate.Apply();   // every animation at the monitor's own refresh rate (before any animation exists)
        base.OnStartup(e);
        // The test runner hosts App for its resources; it must not open a real window
        // that reads the user's saved preferences.
        if (System.Reflection.Assembly.GetEntryAssembly() != typeof(App).Assembly) return;
        CrashLog.InstallGlobalHandlers();
        // One executable, three ways to start: portable (default), setup (Hush-Setup.exe or --setup) and uninstall (--uninstall from an installed copy).
        var locations = SetupLocations.Default;
        string? self = Environment.ProcessPath;
        bool installedCopy = HushSetup.IsInstalledCopy(self, locations);
        bool setupName = self != null && System.IO.Path.GetFileName(self).Equals("Hush-Setup.exe", StringComparison.OrdinalIgnoreCase);
        // The elevated helpers of administrator mode: no window, they only do the privileged half and exit with a result code.
        if (e.Args is [AdminModeService.SetupArgument] or [AdminModeService.RemoveArgument])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(AdminHelper(e.Args[0], self, locations));
            return;
        }
        if (e.Args is ["--uninstall"] && installedCopy)
        {
            // Removing the Program Files copy and its task needs administrator rights.
            if (HushSetup.IsAdminCopy(self, locations) && !AdminMode.Elevation.IsElevated && self != null)
            {
                if (AdminMode.Elevation.Launch(self, "--uninstall", false, out _)) { Shutdown(); return; }
            }
            var uninstall = new SetupWindow(SetupMode.Uninstall, locations, runningExe: self);
            MainWindow = uninstall; uninstall.Show();
            return;
        }
        if ((e.Args is ["--setup"] || setupName) && !installedCopy && self != null)
        {
            var setup = new SetupWindow(SetupMode.Install, locations, sourceExe: self, runningExe: self);
            MainWindow = setup; setup.Show();
            return;
        }
        // Phase 5: the scheduled clean (started by Hush's own per-user task while Hush is closed). No window, the person's own rights (never handed over
        // to an elevated copy), Safe items only; skipped while another Hush runs. Exit code 0 = it ran or was skipped as it should, 1 = it failed.
        if (e.Args is [ScheduledClean.Argument])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var outcome = await System.Threading.Tasks.Task.Run(() => ScheduledClean.Run(ScheduledClean.DefaultContext()));
            Shutdown(outcome.Result == "failed" ? 1 : 0);
            return;
        }
        // ----- One Hush at a time, and administrator mode -----
        bool startup = e.Args is [RunKeyStartup.Argument];
        // A start from the Windows sign-in must not pop the window of a Hush that is already running (it may sit in the tray on purpose). A scheduled clean
        // that holds the lock is asked to stop instead, and this start goes on once it has ended (opening Hush always wins).
        if (!ReacquireSingleInstance() && !(!startup && ScheduledClean.StopRunning() && ReacquireSingleInstance())) { if (!startup) SingleInstance.AskRunningToShow(); Shutdown(); return; }
        bool? runAsAdmin = Preferences.Load(System.IO.Path.Combine(CleanupEngine.DataDirectory, "settings.json")).RunAsAdmin;
        bool elevated = AdminMode.Elevation.IsElevated;
        // The task is only looked up when the answer can matter (a normal start of Hush with administrator mode on): asking the Task Scheduler launches schtasks.exe.
        bool taskExists = runAsAdmin == true && !elevated && AdminMode.Scheduler.Exists();
        var action = AdminMode.DecideStart(runAsAdmin, elevated, HushSetup.IsAdminCopy(self, locations), taskExists);
        // An update that starts without administrator rights while administrator mode is on only hands over to an elevated copy and exits. The updater must not
        // read that as "the new version did not start" and roll back, so the receipt is written now (0.9 audit).
        if (ReceiptBeforeHandOver(action, e.Args) is { } updateReceipt) { try { UpdateInstaller.ConfirmStartup(updateReceipt); } catch { } }
        switch (action)
        {
            // The task cannot carry --startup, so the elevated copy is told through a short-lived note in Hush's own data folder (see StartupHint).
            // A start made by hand clears a stale note and lets the elevated copy take the foreground (this start has it; the task-started copy would not).
            case StartAction.RunTask when HandOver(() => { if (startup) StartupHint.Leave(CleanupEngine.DataDirectory); else { StartupHint.Clear(CleanupEngine.DataDirectory); SingleInstance.AllowAnyForeground(); } return AdminMode.Scheduler.Run(); }): Shutdown(); return;
            case StartAction.RunTask or StartAction.Relaunch when self != null && HandOver(() => AdminMode.Elevation.Launch(self, QuoteArguments(e.Args), false, out _)):
                Shutdown(); return;
        }
        if (installedCopy) HushSetup.RefreshRegistration(locations);
        DispatcherUnhandledException += (_, args) =>
        {
            CrashLog.Write("window", args.Exception);
            MessageBox.Show("Hush couldn't finish this operation. No further cleanup will run.\n\n" + args.Exception.Message,
                "Hush", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };
        var window = new MainWindow();
        if (e.Args.Length == 2 && e.Args[0] == "--update-complete")
            window.Loaded += (_, _) => { try { UpdateInstaller.ConfirmStartup(e.Args[1]); } catch { } };
        // Hush restarts itself as administrator for device-wide Windows choices; it then reopens the same review (the person confirms again).
        if (e.Args.Length >= 1 && e.Args[0] is "--windows-review" or "--windows-undo")
            window.Loaded += (_, _) => window.ResumeWindowsReview(e.Args);
        if (e.Args is [Hush.MainWindow.StartupUndoArgument])
            window.Loaded += (_, _) => window.ResumeStartupUndo();
        if (e.Args is [Hush.MainWindow.ServiceStopArgument, var stopName])
            window.Loaded += (_, _) => window.ResumeServiceStop(stopName);
        if (e.Args is ["--services"] or ["--services-undo"])
            window.Loaded += (_, _) => window.ResumeServices(e.Args[0] == "--services-undo");
        if (e.Args is ["--tasks"] or ["--tasks-undo"])
            window.Loaded += (_, _) => window.ResumeTasks(e.Args[0] == "--tasks-undo");
        if (e.Args is [Hush.MainWindow.ReviewAllArgument, var reviewPayload])
            window.Loaded += (_, _) => window.ResumeReviewAll(reviewPayload);
        if (e.Args is ["--windows-update-off"] or ["--windows-update-on"])
            window.Loaded += (_, _) => window.ResumeWindowsUpdate(e.Args[0] == "--windows-update-off");
        MainWindow = window;
        SingleInstance.ListenForActivation(window);
        // Opened by Windows at sign-in (directly, or through the administrator task): open quietly, minimized or in the tray, never in front of what the person is doing.
        if (startup || (elevated && e.Args.Length == 0 && StartupHint.Take(CleanupEngine.DataDirectory))) window.StartInBackground();
        else window.StartInFront(); // a start made by hand always opens the window normally and in front (a "Run: Minimized" shortcut or a task start must not hide it)
        window.Show();
    }

    // The update receipt path when this start is about to hand over to an elevated copy (and so never reaches its own window); null otherwise.
    internal static string? ReceiptBeforeHandOver(StartAction action, string[] args) =>
        action != StartAction.Continue && args is ["--update-complete", var receipt] ? receipt : null;

    // Elevated half of turning administrator mode on or off. Exit code 0 means it worked.
    private static int AdminHelper(string mode, string? self, SetupLocations locations)
    {
        try
        {
            if (!AdminMode.Elevation.IsElevated || self == null) return 2;
            var result = mode == AdminModeService.SetupArgument
                ? AdminModeService.ElevatedSetup(self, locations, AdminMode.Scheduler)
                : AdminModeService.Disable(locations, AdminMode.Scheduler);
            return result.Success ? 0 : 1;
        }
        catch { return 1; }
    }
}
