using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Hush;

// Settings > Smart Boost > Clean on a schedule (Phase 5, owner, December 5, 2026: "recommended features"; see SmartBoost/ScheduledClean.cs). Off / Weekly /
// Daily; the first Weekly or Daily asks the one-time consent; the line under the name tells the last run's result. The task follows the running copy at
// each start of the real window, like Start with Windows.
public partial class MainWindow
{
    // Test seam: the test runner installs a fake for every window, so no test ever registers a real task.
    internal static IScheduledCleanTask ScheduledCleanTask = new SchtasksScheduledClean();
    private bool scheduleLoading;

    internal const string ScheduleConsentTitle = "Clean on a schedule?";
    internal const string ScheduleConsentBody =
        "While Hush is closed, Windows will start it without a window at noon (every Sunday, or every day, as you choose), and Hush will clean the Safe items by itself, without asking again.\n\n"
        + "Only Safe items are ever included (temporary files and thumbnail caches). Your Never clean list is kept, each file is checked again before it is removed, and every removal is logged and shows in Cleaning History. "
        + "It does not run on battery or while Hush is open, and it stops when you open Hush.\n\n"
        + "It is one task in Windows' Task Scheduler, for your account only and with your normal rights. Choose Off at any time to remove it.";

    private void InitializeScheduledClean()
    {
        RefreshScheduleRow();
        // The task follows the copy that is running now (an update, the move to Program Files or a moved portable folder changes the path). Real window only,
        // off the window thread; never as another account than the one signed in.
        Loaded += (_, _) =>
        {
            var schedule = ScheduledClean.Parse(Boost.Schedule);
            if (schedule == CleanSchedule.Off || Application.Current?.MainWindow != this || !AdminMode.Elevation.IsSignedInUser) return;
            string? self = Environment.ProcessPath;
            _ = Task.Run(() => { try { ScheduledClean.Sync(ScheduledCleanTask, schedule, self, ScheduledClean.CurrentUserSid()); } catch { } });
        };
    }

    internal void RefreshScheduleRow()
    {
        var schedule = ScheduledClean.Parse(Boost.Schedule);
        scheduleLoading = true;
        try
        {
            ScheduleOff.IsChecked = schedule == CleanSchedule.Off;
            ScheduleWeekly.IsChecked = schedule == CleanSchedule.Weekly;
            ScheduleDaily.IsChecked = schedule == CleanSchedule.Daily;
        }
        finally { scheduleLoading = false; }
        var last = ScheduledClean.LastRun(toolsDataFolder);
        ScheduleLine.Text = last != null ? last.Describe(DateTime.Now)
            : schedule == CleanSchedule.Weekly ? "Every Sunday at noon · not run yet"
            : schedule == CleanSchedule.Daily ? "Every day at noon · not run yet"
            : "Cleans safe files while Hush is closed, after you agree once";
        ScheduleLine.ToolTip = last is { Result: "cleaned" or "stopped" } run
            ? $"{run.Deleted:N0} files removed" + (run.EmptyFolders > 0 ? $" · {run.EmptyFolders:N0} empty folders removed" : "") + (run.MeasuredFreed > 0 ? $" · the disk reports {Sizes.Format(run.MeasuredFreed)} more free" : "")
            : null;
    }

    private async void Schedule_Click(object sender, RoutedEventArgs e)
    {
        if (scheduleLoading || sender is not RadioButton chip) return;
        var wanted = ScheduledClean.Parse(chip.Tag as string);
        if (wanted == ScheduledClean.Parse(Boost.Schedule)) return;
        if (wanted != CleanSchedule.Off && !AdminMode.Elevation.IsSignedInUser)
        {
            RefreshScheduleRow();
            await AskConsent("Clean on a schedule", "Hush is running as another account than the one signed in, so it cannot set up a scheduled clean for you. Start Hush normally to turn it on.", "OK", "Close");
            return;
        }
        // Cleaning while Hush is closed is the person's explicit, recorded choice and covers Safe items only.
        if (wanted != CleanSchedule.Off && !Boost.ScheduleConsent && !await AskConsent(ScheduleConsentTitle, ScheduleConsentBody, "Turn on"))
        { RefreshScheduleRow(); return; }
        string? failure = null;
        string? self = Environment.ProcessPath;
        try { await Task.Run(() => ScheduledClean.Sync(ScheduledCleanTask, wanted, self, ScheduledClean.CurrentUserSid())); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException) { failure = ex.Message; }
        if (failure == null)
        {
            if (wanted != CleanSchedule.Off) Boost.ScheduleConsent = true;
            Boost.Schedule = ScheduledClean.Id(wanted);
            SavePreferences();
        }
        RefreshScheduleRow();   // on a failure the choice goes back to what is really true
        UpdateBoostSummary();
        if (failure != null) await AskConsent("Clean on a schedule", "Windows did not accept the change, so nothing was changed.\n\n" + failure, "OK", "Close");
    }
}
