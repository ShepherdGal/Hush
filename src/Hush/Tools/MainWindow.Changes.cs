using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Hush;

// Phase 5 (3-4), December 5, 2026: Tools > History (Expert mode, like every tool). See Tools/ChangeHistory.cs for what is read and why.
// Changes and Undo: one icon tab per kind of change, one ordered list (Newest | Name), one button per row that hands the job to the code that already
// owns it. Services, tasks, startup items and tweaks are staged on the Tweaks page's lists exactly as the person would stage them there, and the ONE
// Review changes confirmation does the rest (asks first, restarts as administrator when needed, steps that must finish, the result popup). Privacy and
// Windows Update open the usual Windows popup. Removed programs and registry backups use their own Restore, with the must-finish steps here and the
// shared result popup. Browser extension copies are only shown (there has never been a Restore for them).
// Cleaning History: the totals and each clean, read lazily from the clean logs with steps and Cancel.
public partial class MainWindow
{
    private readonly List<TweaksTab> changeTabs = ChangeKinds.All
        .Select(kind => new TweaksTab(kind.Key, kind.Title) { IconGeometry = UpdateIcons.Of(kind.Icon), CountIsWaiting = false }).ToList();
    private IReadOnlyList<ChangeEntry> changeEntries = [];
    private CancellationTokenSource? changesCancellation;
    private bool changesRead, changesBusy;
    private string changesSort = "newest";
    internal IReadOnlyList<ChangeEntry> ChangeEntries => changeEntries;
    internal IReadOnlyList<TweaksTab> ChangeTabs => changeTabs.Where(tab => tab.Count is not ("" or "0")).ToList();
    internal string OpenChangeTab { get; private set; } = "";

    // What each tab's Undo does, said once above the list (the "?" of the card holds the long version).
    private static readonly Dictionary<string, string> ChangeKindNotes = new()
    {
        ["Privacy"] = "Windows settings are put back together, in the usual Windows popup.",
        ["Tweaks"] = "Undo opens Review changes; the saved original values go back.",
        ["Services"] = "Undo opens Review changes; the saved start type goes back.",
        ["Tasks"] = "Undo opens Review changes; the task is turned back on.",
        ["Startup"] = "Undo opens Review changes; it starts with Windows again.",
        ["Programs"] = "Restore puts back what was removed, from Hush's backup.",
        ["Registry"] = "Restore imports a full copy of the registry back.",
        ["Extensions"] = "A copy of each removed add-on is kept; Show copy opens it.",
        ["Network"] = "Undo puts back the DNS setting a connection had before Hush switched it.",
    };

    private void Changes_Expanded(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) && !changesRead) _ = RefreshChangesAsync();
    }

    private void RefreshChanges_Click(object sender, RoutedEventArgs e) => _ = RefreshChangesAsync();

    // Reads every history and backup list, read-only, on a worker thread, one step after another; Cancel stops between steps and keeps what was read.
    internal async Task RefreshChangesAsync()
    {
        if (changesCancellation != null || changesBusy) return;
        var cancellation = changesCancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        RefreshChangesButton.IsEnabled = false;
        ChangesStatus.Visibility = Visibility.Collapsed;
        ChangesWait.Begin("Reading what Hush changed", 6, "Windows settings and tweaks", "Services, tasks and startup", "Backups of removed things");
        ChangesWait.AllowCancel(() => changesCancellation?.Cancel());
        // The owning objects are made here, on the window's thread; only their reads run on the worker.
        var tweaks = Tweaks; var remover = Remover(); var registry = RegistryBackups();
        string logs = Path.Combine(toolsDataFolder, "Logs"), extensions = Path.Combine(toolsDataFolder, "Extension backups");
        var found = new List<ChangeEntry>();
        try
        {
            ChangesWait.Now(0);
            var settings = await Task.Run(() => ReadSettingsChanges(tweaks, logs), token);
            found.AddRange(settings);
            ChangesWait.Done(0, Counted(settings.Count));
            token.ThrowIfCancellationRequested();
            ChangesWait.Now(1);
            var system = await Task.Run(() => ReadSystemChanges(logs), token);
            found.AddRange(system);
            ChangesWait.Done(1, Counted(system.Count));
            token.ThrowIfCancellationRequested();
            ChangesWait.Now(2);
            var backups = await Task.Run(() => ReadBackups(remover, registry, extensions), token);
            found.AddRange(backups);
            ChangesWait.Done(2, Counted(backups.Count));
            await ChangesWait.FinishAsync();
        }
        catch (OperationCanceledException)
        {
            ChangesWait.Cancel();
            ShowChangesStatus($"Stopped. {Counted(found.Count)} read before the stop; Refresh reads the rest.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            ChangesWait.Cancel();
            ShowChangesStatus($"Part of the list could not be read: {ex.Message}");
        }
        finally
        {
            changesCancellation = null;
            cancellation.Dispose();
            RefreshChangesButton.IsEnabled = true;
        }
        changesRead = true;
        changeEntries = found;
        ShowChanges();
        static string Counted(int count) => count == 0 ? "Nothing" : $"{count} change{(count == 1 ? "" : "s")}";
    }

    // Privacy (the Windows settings history, read through the same plan Undo uses), Windows Update and the tweaks Hush applied.
    private List<ChangeEntry> ReadSettingsChanges(WindowsTweaks tweaks, string logs)
    {
        var list = new List<ChangeEntry>();
        try
        {
            var plan = windowsSettings.PrepareUndo();   // read-only: it builds the Undo plan from the saved history and changes nothing
            var titles = plan.Changes.Select(change => WindowsSettingsService.Catalog.FirstOrDefault(item => item.Id == change.Id)?.Title ?? change.Id).ToList();
            if (titles.Count > 0)
                list.Add(new("Privacy", "windows-settings", $"{titles.Count} Windows setting{(titles.Count == 1 ? "" : "s")}",
                    string.Join(", ", titles.Take(2)) + (titles.Count > 2 ? $" and {titles.Count - 2} more" : ""), null, "Undo"));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            // No history ("nothing to undo"), or a value changed outside Hush: Undo would refuse, so it is shown only when there is history to explain.
            if (!ex.Message.Contains("no tracked changes", StringComparison.OrdinalIgnoreCase))
                list.Add(new("Privacy", "windows-settings", "Windows settings", ex.Message, null, ""));
        }
        try { if (updateSwitch.IsOff) list.Add(new("Privacy", "windows-update", "Windows Update is turned off", "Security fixes do not arrive while it is off", null, "Turn back on")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var times = ChangeKinds.LastLogged(Path.Combine(logs, "tweaks.jsonl"), "tweak");
        try
        {
            foreach (var state in tweaks.Scan().Where(state => state.ChangedByHush && state.On))
                list.Add(new("Tweaks", state.Tweak.Id, state.Tweak.Title, state.Tweak.Topic, times.TryGetValue(state.Tweak.Id, out var when) ? when : null, "Undo"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Security.SecurityException) { }
        return list;
    }

    // The services, tasks and startup items Hush turned off and has not put back (each tool's own read of its history).
    private List<ChangeEntry> ReadSystemChanges(string logs)
    {
        var list = new List<ChangeEntry>();
        var serviceTimes = ChangeKinds.LastLogged(Path.Combine(logs, "services.jsonl"), "service");
        foreach (var service in serviceTuning.ScanChanged())
            list.Add(new("Services", service.Name, service.Title, "Turned off by Hush · was " + (service.OriginalStart == 2 ? "starting with Windows" : "starting when needed"),
                serviceTimes.TryGetValue(service.Name, out var when) ? when : null, "Undo"));
        var taskTimes = ChangeKinds.LastLogged(Path.Combine(logs, "tasks.jsonl"), "task");
        foreach (var task in taskTuning.ScanChanged())
            list.Add(new("Tasks", task.Path, task.Title, "Turned off by Hush", taskTimes.TryGetValue(task.Path, out var when) ? when : null, "Undo"));
        var startupTimes = ChangeKinds.LastLogged(Path.Combine(logs, "startup-changes.jsonl"), "id");
        try
        {
            foreach (var item in startupTuning.Scan().Where(item => item.ChangedByHush && !item.StartsNow && !item.Locked))
                list.Add(new("Startup", item.Id, item.Title, "No longer starts with Windows", startupTimes.TryGetValue(item.Id, out var when) ? when : null, "Undo"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Security.SecurityException) { }
        // Round 2: DNS switched by Repair > Network, with the setting saved before the first switch.
        foreach (var saved in NetDnsHistory.LoadAll())
            list.Add(new("Network", saved.AdapterId, "DNS on " + saved.AdapterName, "Switched by Hush · was " + NetworkPath.Describe(new DnsSetting(saved.Automatic, saved.V4, saved.V6)), saved.When, "Undo"));
        return list;
    }

    private static List<ChangeEntry> ReadBackups(LeftoverRemover remover, RegistryBackupService registry, string extensions)
    {
        var list = new List<ChangeEntry>();
        try
        {
            foreach (var backup in remover.Backups().Where(backup => !backup.Restored))
                list.Add(new("Programs", backup.Folder, backup.Program, $"{backup.Items} item{(backup.Items == 1 ? "" : "s")} removed · {InstalledProgram.FormatBytes(backup.Bytes)} backed up", backup.When, "Restore"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try
        {
            foreach (var backup in registry.List())
                list.Add(new("Registry", backup.File, "Full registry backup", $"{backup.Label} · {InstalledProgram.FormatBytes(backup.Bytes)}", backup.When, "Restore"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        list.AddRange(ChangeKinds.ExtensionBackups(extensions));
        return list;
    }

    // The tabs show only kinds that hold something; the open tab stays open when it still has rows.
    private void ShowChanges()
    {
        foreach (var tab in changeTabs) tab.Count = changeEntries.Count(entry => entry.Kind == tab.Key).ToString(System.Globalization.CultureInfo.CurrentCulture);
        var shown = ChangeTabs;
        ChangesTabs.ItemsSource = shown;
        if (shown.All(tab => tab.Key != OpenChangeTab)) OpenChangeTab = shown.FirstOrDefault()?.Key ?? "";
        foreach (var tab in changeTabs) tab.Open = tab.Key == OpenChangeTab;
        bool any = shown.Count > 0;
        ChangesTabsBar.Visibility = ChangesListBar.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        ChangesEmpty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        int undoable = changeEntries.Count(entry => entry.HasAction && entry.Kind is not ("Programs" or "Registry" or "Extensions"));
        int backups = changeEntries.Count(entry => entry.Kind is "Programs" or "Registry" or "Extensions");
        ChangesSummary.Text = !any ? "Hush has nothing changed right now"
            : $"{undoable} change{(undoable == 1 ? "" : "s")} you can undo · {backups} backup{(backups == 1 ? "" : "s")} you can restore or open";
        ApplyChangesView();
    }

    internal void ShowChangeTab(string key)
    {
        OpenChangeTab = key;
        foreach (var tab in changeTabs) tab.Open = tab.Key == key;
        ApplyChangesView();
        Motion.Reveal(ChangesList);
    }

    private void ChangesTab_Select(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is TweaksTab tab) ShowChangeTab(tab.Key);
    }

    private void ChangesSort_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string sort || sort == changesSort) return;
        changesSort = sort;
        ApplyChangesView();
    }

    // One ordered list (Newest | Name), like Programs: newest first, rows without a time after the others.
    private void ApplyChangesView()
    {
        var buttons = new[] { ChangesSortNewestButton, ChangesSortNameButton };
        foreach (var button in buttons) button.SetResourceReference(ForegroundProperty, (string)button.Tag == changesSort ? "TealTextBrush" : "MutedBrush");
        foreach (var button in buttons) if ((string)button.Tag != changesSort) SegmentPanel.SetIsSelected(button, false);
        foreach (var button in buttons) if ((string)button.Tag == changesSort) SegmentPanel.SetIsSelected(button, true);
        var rows = changeEntries.Where(entry => entry.Kind == OpenChangeTab);
        rows = changesSort == "name"
            ? rows.OrderBy(entry => entry.Title, StringComparer.CurrentCultureIgnoreCase)
            : rows.OrderBy(entry => entry.When == null ? 1 : 0).ThenByDescending(entry => entry.When).ThenBy(entry => entry.Title, StringComparer.CurrentCultureIgnoreCase);
        ChangesList.ItemsSource = rows.ToList();
        ChangesKindNote.Text = ChangeKindNotes.GetValueOrDefault(OpenChangeTab, "");
    }

    private void ShowChangesStatus(string text) { ChangesStatus.Text = text; ChangesStatus.Visibility = Visibility.Visible; }

    private void ChangeAction_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ChangeEntry entry) _ = UndoChangeAsync(entry);
    }

    // Hands one row to the code that owns it. Every path asks first; nothing here writes to Windows.
    internal async Task UndoChangeAsync(ChangeEntry entry)
    {
        if (changesBusy || changesCancellation != null || busy || !entry.HasAction) return;
        changesBusy = true;
        try
        {
            switch (entry.Kind)
            {
                case "Services" or "Tasks" or "Startup" or "Tweaks":
                    await UndoThroughReviewAsync(entry);
                    break;
                case "Privacy" when entry.Key == "windows-update":
                    UpdateBackOn_Click(this, new RoutedEventArgs());   // the usual Windows popup; the list is read again when it closes
                    return;
                case "Privacy":
                    UndoWindowsSettings_Click(this, new RoutedEventArgs());   // the usual Windows popup with the whole saved history
                    return;
                case "Programs":
                    await RestoreProgramBackupAsync(entry);
                    break;
                case "Registry":
                    await RestoreRegistryBackupAsync(entry);
                    break;
                case "Extensions":
                    ProgramStarter(WindowsTool.Explorer, $"\"{entry.Key}\"");
                    return;
                case "Network":
                    await UndoDnsAsync(entry.Key);   // asks first, like the Undo in Repair > Network
                    break;
            }
        }
        finally { changesBusy = false; }
        await RefreshChangesAsync();
    }

    // Stages "put it back" on the owning Tweaks list, exactly as switching that row would, and opens the one Review changes confirmation.
    private async Task UndoThroughReviewAsync(ChangeEntry entry)
    {
        if (servicesBusy || tasksBusy || startupBusy || tweaksBusy || windowsSettingsBusy) { ShowChangesStatus("Hush is changing Windows right now. Try again when it is done."); return; }
        OffSwitchChoice? choice = null;
        switch (entry.Kind)
        {
            case "Services":
                await RefreshServicesAsync();
                choice = serviceChoices.FirstOrDefault(item => item.WasOff && item.Name.Equals(entry.Key, StringComparison.OrdinalIgnoreCase));
                break;
            case "Tasks":
                await RefreshTasksAsync();
                choice = taskChoices.FirstOrDefault(item => item.WasOff && item.Path.Equals(entry.Key, StringComparison.OrdinalIgnoreCase));
                break;
            case "Startup":
                await RefreshStartupAsync();
                choice = startupChoices.FirstOrDefault(item => item.WasOff && item.CanEdit && item.Id.Equals(entry.Key, StringComparison.OrdinalIgnoreCase));
                break;
            case "Tweaks":
                RefreshTweaks();
                choice = tweakChoices.FirstOrDefault(item => item.WasOff && item.CanEdit && item.Id == entry.Key);
                break;
        }
        if (choice == null) { ShowChangesStatus($"{entry.Title} has changed since the list was read. The list is read again."); return; }
        bool stagedHere = !choice.Selected;
        choice.Selected = true;
        UpdateReviewButton();
        await ReviewChangesAsync();
        // Not confirmed: take back only what this row staged (a confirmed change re-reads the lists, so this choice is no longer shown anywhere).
        if (stagedHere && choice.Selected) { choice.Selected = false; UpdateReviewButton(); }
    }

    private async Task RestoreProgramBackupAsync(ChangeEntry entry)
    {
        if (!await AskConsent($"Restore what was removed from {entry.Title}?", "Hush puts the backed-up files, registry settings and start-up entries back where they were. Files that exist again are left as they are. The program itself is not reinstalled.", "Restore", "Cancel")) return;
        ChangesWait.Begin($"Restoring what was removed from {entry.Title}", 8, "Files, registry settings and start-up entries");
        ChangesWait.MustFinish("Putting things back must finish once it has started, so nothing is left half-restored.");
        LeftoverReport report;
        try { var remover = Remover(); report = await Task.Run(() => remover.Restore(entry.Key)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { report = new(0, 0, 1, 0, null, [ex.Message]); }
        if (report.Failed == 0) await ChangesWait.FinishAsync(); else ChangesWait.Cancel();
        var lines = new List<ResultLine> { new(report.Failed == 0, $"Restored {report.Removed} item{(report.Removed == 1 ? "" : "s")} for {entry.Title}.") };
        lines.AddRange(report.Problems.Take(4).Select(problem => new ResultLine(false, problem)));
        await ShowResultAsync(report.Failed == 0 ? "Restored" : "Some things were not restored", report.Failed == 0 ? "Put back from Hush's backup and checked" : $"{report.Failed} could not be put back; the list says why", lines, "");
    }

    private async Task RestoreRegistryBackupAsync(ChangeEntry entry)
    {
        if (registryBackupBusy) return;
        if (!await AskConsent($"Restore the registry from {entry.When?.ToString("d MMM, HH:mm", System.Globalization.CultureInfo.CurrentCulture) ?? "this backup"}?", "Hush imports the saved copy back with Windows' own import. Values it holds are put back as they were then; keys made since then stay (an import never deletes). Restart the PC afterwards. Parts for all users need administrator mode.", "Restore", "Cancel")) return;
        registryBackupBusy = true;
        ChangesWait.Begin("Restoring the registry", 45, "Putting the saved settings back");
        ChangesWait.MustFinish("A registry restore must finish once it has started, or settings could be left half-restored.");
        string? problem;
        try { var service = RegistryBackups(); problem = await Task.Run(() => service.Restore(entry.Key)); }
        finally { registryBackupBusy = false; }
        if (problem == null) await ChangesWait.FinishAsync(); else ChangesWait.Cancel();
        await ShowResultAsync(problem == null ? "Registry restored" : "The registry was not restored", problem == null ? "The saved copy was imported" : "Nothing was imported",
            [new(problem == null, problem ?? "Imported " + entry.Title.ToLowerInvariant() + " from " + entry.Meta + ".")],
            problem == null ? "Restart the PC so every program reads the restored settings." : "");
    }

    // The Windows popup closed (Privacy undo, Windows Update back on): read the list again if it is on screen.
    private void ChangesMayHaveChanged()
    {
        if (changesRead && ToolsChangesSection.IsVisible && changesCancellation == null && !changesBusy) _ = RefreshChangesAsync();
    }

    // ----- Cleaning History -----

    private CleaningHistoryResult cleanHistory = CleaningHistoryResult.Empty;
    private CancellationTokenSource? cleanHistoryCancellation;
    private bool cleanHistoryRead;
    private string cleanHistorySort = "newest";
    internal CleaningHistoryResult CleanHistory => cleanHistory;
    internal IReadOnlyList<CleanRun> CleanRunsShown => CleanHistoryRuns.ItemsSource as IReadOnlyList<CleanRun> ?? [];

    private void CleanHistory_Expanded(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) && !cleanHistoryRead) _ = RefreshCleanHistoryAsync();
    }

    private void RefreshCleanHistory_Click(object sender, RoutedEventArgs e) => _ = RefreshCleanHistoryAsync();

    internal async Task RefreshCleanHistoryAsync()
    {
        if (cleanHistoryCancellation != null) return;
        var cancellation = cleanHistoryCancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        RefreshCleanHistoryButton.IsEnabled = false;
        string logs = Path.Combine(toolsDataFolder, "Logs");
        CleanHistoryWait.Begin("Reading the clean logs", 4, "Finding the logs", "Adding up what was freed");
        CleanHistoryWait.AllowCancel(() => cleanHistoryCancellation?.Cancel());
        CleanHistoryWait.Now(0);
        CleaningHistoryResult result;
        try
        {
            int total = await Task.Run(() => Directory.Exists(logs) ? Directory.EnumerateFiles(logs, "cleanup-*.jsonl").Count() : 0, token);
            CleanHistoryWait.Done(0, total == 0 ? "None yet" : $"{Math.Min(total, CleaningHistory.MaxLogs)} to read");
            CleanHistoryWait.Now(1);
            var progress = new Progress<int>(read => CleanHistoryWait.Now(1, $"{read} of {Math.Min(total, CleaningHistory.MaxLogs)}"));
            result = await Task.Run(() => CleaningHistory.Read(logs, token, progress), token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            result = cleanHistory with { Stopped = true };
        }
        finally
        {
            cleanHistoryCancellation = null;
            cancellation.Dispose();
            RefreshCleanHistoryButton.IsEnabled = true;
        }
        if (result.Stopped) CleanHistoryWait.Cancel(); else await CleanHistoryWait.FinishAsync();
        cleanHistoryRead = true;
        cleanHistory = result;
        ShowCleanHistory();
    }

    private void ShowCleanHistory()
    {
        var result = cleanHistory;
        bool any = result.Runs.Count > 0;
        CleanHistoryStats.Visibility = CleanHistoryKinds.Visibility = CleanHistoryRunsBar.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        CleanHistoryEmpty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        CleanHistoryTotal.Text = any ? Sizes.Format(result.Bytes) : "—";
        CleanHistoryCount.Text = result.Runs.Count.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
        CleanHistorySince.Text = any ? result.Runs.Min(run => run.When).ToString("d MMM yyyy", System.Globalization.CultureInfo.CurrentCulture) : "—";
        var top = result.ByCategory.Take(7).ToList();
        if (result.ByCategory.Count > 7)
        {
            var rest = result.ByCategory.Skip(7).ToList();
            long bytes = rest.Sum(total => total.Bytes);
            top.Add(new CategoryTotal(CleaningHistory.Other, bytes, rest.Sum(total => total.Files), result.Bytes > 0 ? (double)bytes / result.Bytes : 0));
        }
        CleanHistoryCategories.ItemsSource = top;
        CleanHistorySummary.Text = any ? $"About {Sizes.Format(result.Bytes)} freed in {result.Runs.Count} clean{(result.Runs.Count == 1 ? "" : "s")}" : "No clean has been logged yet";
        var notes = new List<string> { "Totals are the sizes Hush logged for each file it deleted. Boost frees memory, not disk, so it is not counted." };
        if (result.OlderNotRead > 0) notes.Add($"{result.OlderNotRead} older log{(result.OlderNotRead == 1 ? " was" : "s were")} not read.");
        if (result.Stopped) notes.Add("Reading stopped early, so the totals cover only what was read.");
        CleanHistoryNote.Text = string.Join(" ", notes);
        ApplyCleanRunsView();
    }

    private void CleanHistorySort_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string sort || sort == cleanHistorySort) return;
        cleanHistorySort = sort;
        ApplyCleanRunsView();
    }

    private void ApplyCleanRunsView()
    {
        var buttons = new[] { CleanHistoryNewestButton, CleanHistoryLargestButton };
        foreach (var button in buttons) button.SetResourceReference(ForegroundProperty, (string)button.Tag == cleanHistorySort ? "TealTextBrush" : "MutedBrush");
        foreach (var button in buttons) if ((string)button.Tag != cleanHistorySort) SegmentPanel.SetIsSelected(button, false);
        foreach (var button in buttons) if ((string)button.Tag == cleanHistorySort) SegmentPanel.SetIsSelected(button, true);
        CleanHistoryRuns.ItemsSource = (cleanHistorySort == "largest"
            ? cleanHistory.Runs.OrderByDescending(run => run.Bytes).ThenByDescending(run => run.When)
            : cleanHistory.Runs.OrderByDescending(run => run.When)).ToList();
    }
}
