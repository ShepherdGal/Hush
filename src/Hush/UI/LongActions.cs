namespace Hush;

// Phase 4A (owner, December 4, 2026: "anything that takes time shows eased motion" and "anything that can be stopped has a Cancel"; built December 5, 2026):
// THE list of every asynchronous method in Hush's windows, with how it shows motion and whether it can be stopped. PerformanceRuleChecks (area "rules")
// reads the source and fails when an async method of a window is not listed here, when a named wait piece or Cancel control does not exist, when a
// "Cancel" entry offers none, or when a "must finish" entry does not say why on screen. Adding a long action means adding its line here first.
//
// Stop:   Cancel     = safe to stop; a visible Cancel beside the progress, and the result says what was done before the stop.
//         MustFinish = unsafe to stop halfway; no Cancel, and one plain line on screen says why (WaitSteps.MustFinish or a MustFinishLine).
//         Short      = takes about a second or less, or is a quick read that changes nothing; no Cancel (Why says which).
//         Background = not something the person waits for (a quiet read, a popup closing, plumbing); Why says what it is.
// Wait:   the x:Name of the WaitSteps (or, for row-based waits, the MustFinishLine that carries the reason), or one of the other shared motions:
//         "gauge" (Home's scan/clean cues), "row bar" (a row's own EasedProgress bar), "update bar" (the About popup's filling bar),
//         "boost sequence" (the This PC card's Boost bar), "result popup" (ResultOverlay), "" (none: Short or Background only).
// Cancel: the x:Name of the control that stops it, "built-in" (WaitSteps.AllowCancel), "row" (the row's own button turns into Cancel), or "".
internal enum StopChoice { Cancel, MustFinish, Short, Background }

internal sealed record LongAction(string Method, StopChoice Stop, string Wait, string Cancel, string Why);

internal static class LongActions
{
    private static LongAction Cancel(string method, string wait, string cancel, string why = "") => new(method, StopChoice.Cancel, wait, cancel, why);
    private static LongAction Must(string method, string wait, string why) => new(method, StopChoice.MustFinish, wait, "", why);
    private static LongAction Short(string method, string wait, string why) => new(method, StopChoice.Short, wait, "", why);
    private static LongAction Quiet(string method, string why) => new(method, StopChoice.Background, "", "", why);

    internal static readonly LongAction[] All =
    [
        // ----- Home: scan and clean (the gauge is the motion; clicking it stops) -----
        Cancel("Circle_Click", "gauge", "ScanCircleButton", "Scan or stop from the gauge."),
        Cancel("Scan_Click", "gauge", "ScanCircleButton"),
        Cancel("StartScan", "gauge", "ScanCircleButton", "The scan stops within about two seconds and keeps what it found."),
        Cancel("ActivateGaugeAsync", "gauge", "ScanCircleButton"),
        Cancel("Primary_Click", "gauge", "ScanCircleButton", "Scan, or open the Clean confirmation."),
        Cancel("ConfirmDelete_Click", "gauge", "ScanCircleButton", "A clean stops between files; every file is either deleted and logged or untouched."),
        Cancel("JunkTile_Click", "gauge", "ScanCircleButton", "Starts a scan or opens Clean."),
        Cancel("QuickBoost_Click", "gauge", "ScanCircleButton", "A Safe-only scan that ends in the normal confirmation."),
        Cancel("BrowserClean_Click", "gauge", "ScanCircleButton", "A scan of the chosen browser data that ends in the normal confirmation."),
        Short("BrowserChoice_Click", "", "Opens the cookies warning; nothing runs."),
        new("Boost_Click", StopChoice.MustFinish, "boost sequence", "",
            "One short memory sequence (a few seconds) on the This PC card's own bar; it removes no files (Phase 4D). Owner, December 5, 2026: Boost gets no Cancel; it always runs to the end."),
        Quiet("BoostTick", "Automatic clean in the background (Safe items only); its result shows on the This PC card."),
        Short("AutoBoost_Click", "", "Opens the one-time consent popup."),
        Short("Schedule_Click", "", "Opens the one-time consent popup, then one quick Task Scheduler call off the window thread."),
        Quiet("RefreshTempFiles", "Quiet count of Safe temporary files for the This PC card."),
        Quiet("RefreshBoostChipAsync", "Quiet 5-second reading for the This PC card."),
        Quiet("ReadStartupTileAsync", "Quiet read for Home's Startup items tile."),
        Quiet("CompleteGauge", "The gauge's own finishing motion."),
        Quiet("Pace", "Keeps each Boost stage on screen long enough to be seen."),
        Quiet("Window_Closing", "Closing waits at most CloseGraceMilliseconds for running work, with the gauge's status line saying so."),

        // ----- About and updates of Hush itself -----
        Cancel("CheckUpdate_Click", "update bar", "CancelUpdateButton", "Check and download can be stopped; installing restarts Hush."),
        Cancel("SettingsCheckUpdate_Click", "SettingsUpdateWait", "built-in"),
        Quiet("RunQuietUpdateCheck", "One quiet check at start; only a green notice appears if an update exists."),
        Quiet("HideAbout", "The About popup closing."),
        Quiet("CloseAbout_Click", "The About popup closing."),
        Quiet("ShowTermsOnStart", "The terms popup at first start."),
        Quiet("EnsureTermsAccepted", "The terms popup at first start."),
        Quiet("Terms_Click", "Shows the terms."),

        // ----- Popups and plumbing -----
        Quiet("HideConfirmation", "The Clean confirmation closing."),
        Quiet("CancelDelete_Click", "The Clean confirmation closing."),
        Quiet("CompleteConsent", "The shared confirm popup closing (or switching to its working state)."),
        Quiet("ConsentConfirm_Click", "A popup button."),
        Quiet("ConsentCancel_Click", "A popup button."),
        Quiet("EndConsentWorkAsync", "Closes the confirm popup after its work."),
        Quiet("ResultOk_Click", "The result popup closing."),
        Quiet("BeginSettingsLiveData", "Starts Settings' live readings after the page fades in."),
        Quiet("PaintBackdropAsync", "Paints the window background on a worker thread."),
        Quiet("RefreshBackdropForTheme", "Repaints the window background after a theme change."),
        Quiet("ScheduleMemoryTrim", "Trims Hush's own memory while it is out of focus."),
        Short("ProMode_Click", "", "Switches mode (asks first when turning Expert on)."),
        Short("RestartAsAdministrator_Click", "", "Asks, then restarts Hush with Windows' prompt."),
        Short("StartWithWindows_Click", "", "Writes or removes Hush's own start-up value: one registry write."),

        // ----- Administrator mode and Setup -----
        Must("AdminMode_Click", "AdminWait", "Setting up or removing administrator mode must finish once Windows has given permission."),
        Must("ApplyAdministratorChoice", "AdminWait", "Runs inside AdminMode_Click's steps (and once at first start)."),
        Short("AskAdministratorChoice", "", "The first-run question popup."),
        Must("SetupWindow.Primary_Click", "SetupWait", "Installing or removing Hush must finish once it has started."),

        // ----- Tweaks: the one Review changes button and the Windows popup -----
        Must("ReviewChangesAsync", "ConsentWait", "Changing Windows must finish once it has started; the steps show in the confirm popup."),
        // Phase 5 (3-4): Tools > History. Reading is read-only and can stop between steps; every Undo or Restore uses the owning tool's own path.
        Cancel("RefreshChangesAsync", "ChangesWait", "built-in", "Stops between the three reads and keeps what was read."),
        Short("UndoChangeAsync", "", "Hands one row to the code that owns it (Review changes, the Windows popup, or a Restore below)."),
        Short("UndoThroughReviewAsync", "", "Reads that one Tweaks list again (a quick read), stages the row and opens Review changes, whose steps must finish."),
        Must("RestoreProgramBackupAsync", "ChangesWait", "Putting things back must finish once started."),
        Must("RestoreRegistryBackupAsync", "ChangesWait", "A registry import must finish once started."),
        Cancel("RefreshCleanHistoryAsync", "CleanHistoryWait", "built-in", "Stops between logs; the totals then cover only what was read, and say so."),
        Must("ApplyEverythingAsync", "ConsentWait", "Restore point, Windows settings, services, tasks, startup, tweaks: one step each."),
        Must("ResumeReviewAll", "ConsentWait", "After an administrator restart: the same confirmation and steps."),
        Quiet("RunGroupAsync", "One group inside ApplyEverythingAsync's steps."),
        Must("ConfirmWindowsSettings_Click", "WindowsApplyWait", "Windows settings and Undo, inside the Windows popup."),
        Must("ConfirmUpdateActionAsync", "WindowsApplyWait", "Turning Windows Update off or on, inside the Windows popup."),
        Quiet("RunUpdateSwitchAsync", "One step inside WindowsApplyWait's steps."),
        Quiet("EnsureRestorePointAsync", "One step inside WindowsApplyWait's steps."),
        Quiet("EndWindowsApplyWait", "Ends the Windows popup's steps."),
        Quiet("HideWindowsSettingsConfirmation", "The Windows popup closing."),
        Quiet("CancelWindowsSettings_Click", "The Windows popup closing."),
        Quiet("RefreshRestoreOptions", "Reads whether System Protection is on, for the popup's restore point box."),
        Quiet("ReadTweaksQuietly", "Reads every Tweaks list one after another in the background when Tweaks opens."),
        Short("RefreshServicesAsync", "ServicesWait", "A quick read (about a second); the first read shows the steps."),
        Short("RefreshTasksAsync", "TasksWait", "A quick read (about a second); the first read shows the steps."),
        Short("RefreshStartupAsync", "StartupWait", "A quick read (a few seconds with Windows' slow-start records); the first read shows the steps."),
        Must("StopService_Click", "ServicesWait", "Stopping a service must finish once Windows has started it."),
        Must("StopServiceAsync", "ServicesWait", "Stopping a service must finish once Windows has started it."),
        Must("ResumeServiceStop", "ServicesWait", "After an administrator restart: the same stop."),
        Must("ServicesUndo_Click", "ServicesWait", "Putting services back must finish."),
        Must("RunServicesAsync", "ServicesWait", "Changing services must finish."),
        Must("TasksUndo_Click", "TasksWait", "Turning tasks back on must finish."),
        Must("RunTasksAsync", "TasksWait", "Changing tasks must finish."),
        Must("StartupUndo_Click", "StartupWait", "Putting startup items back must finish."),
        Must("ResumeStartupUndo", "StartupWait", "After an administrator restart: the same Undo."),

        // ----- Settings: Open apps -----
        Short("RefreshProcesses", "", "Reads the list of open programs once (well under a second)."),
        Must("EndProcess_Click", "ProcessWait", "Ending a program takes a few seconds (it is asked to close first) and must finish once started."),
        Cancel("EndLeftBehind_Click", "ProcessWait", "built-in", "Stops between helpers; each is ended or left running."),

        // ----- Tools: Programs, uninstall, Store apps, extensions -----
        Short("RefreshProgramsAsync", "ProgramsWait", "A quick read of the installed programs (about a second)."),
        Quiet("LoadProgramIcons", "Program icons fill in on a worker thread."),
        Quiet("FillIcons", "Phase 4G: every list's own icons fill in on a worker thread after the list shows."),
        Quiet("LoadProgramUsage", "The Last used column fills in on a worker thread."),
        Cancel("UninstallAction_Click", "UninstallWait", "UninstallCancelButton", "Cancel stops Hush waiting for the program's own uninstaller or the leftover search."),
        Cancel("RunUninstallAsync", "UninstallWait", "UninstallCancelButton"),
        Quiet("UninstallCancel_Click", "The popup's Cancel."),
        Quiet("CloseUninstall", "The uninstall popup closing."),
        Must("RemoveLeftoversAsync", "UninstallWait", "Removing must finish once started, so the backup always matches what was removed."),
        Must("RestoreBackup_Click", "ProgramsWait", "Putting things back must finish once started."),
        Short("DeleteBackup_Click", "", "Deletes one backup folder (after asking)."),
        Cancel("RefreshHuntAsync", "HuntWait", "built-in", "Looking for what removed programs left (or a name) only reads; Cancel says what was looked at."),
        Must("HuntRemove_Click", "HuntWait", "Removing runs to the end once started, so the backup always matches what was removed."),
        Cancel("RefreshStoreAppsAsync", "StoreWait", "built-in"),
        Must("UninstallStoreAppAsync", "StoreWait", "Windows removes the app in one step."),
        Cancel("RemoveStoreExtrasAsync", "StoreWait", "built-in", "Stops after the app being removed now; the result says how many were removed."),
        Must("ResetStoreAppAsync", "StoreWait", "Windows resets the app in one step."),
        Must("StoreAction", "StoreWait", "Remove and Reset; Close is immediate."),
        Short("CloseStoreAppAsync", "", "Ends the app's processes at once."),
        Short("RefreshExtensionsAsync", "ExtensionsWait", "A quick read of each browser's extension files."),
        Short("RemoveExtension_Click", "", "Copies one extension file to its backup, then removes it."),

        // ----- Tools: Software Updates -----
        Cancel("RefreshAppUpdatesAsync", "UpdatesWait", "built-in", "Programs first, then the ones matched by name, then the makers' own release pages, then drivers; a stop keeps what was found and says what was not checked."),
        Cancel("ReadProgramsAsync", "UpdatesWait", "built-in"),
        Cancel("LookUpByNameAsync", "UpdatesWait", "built-in", "Stops between name lookups; the ones already found stay."),
        Cancel("LookUpOneAsync", "UpdatesWait", "built-in", "One name lookup of LookUpByNameAsync."),
        Cancel("ApplyDriversAsync", "UpdatesWait", "built-in"),
        Cancel("CheckMakersAsync", "UpdatesWait", "built-in", "Stops between makers' pages; what was found stays (owner's pick, December 15, 2026)."),
        Cancel("CheckOneAsync", "UpdatesWait", "built-in", "One maker's page of CheckMakersAsync."),
        Quiet("FillUpdateIconsAsync", "Fills in program icons after the list shows; nothing waits for it."),
        Quiet("FillUpdateNotesAsync", "Fills in what changed after the list shows (each row says Reading what changed until then); stops with the search."),
        Cancel("RunUpdatesAsync", "UpdatesMustFinish", "row",
            "Each row's own bar; Stop after this lets the program that is updating finish and skips the rest; Skip takes a waiting one out. A restore point and drivers that have started must finish."),
        Cancel("UpdateOneAsync", "UpdatesMustFinish", "row", "One program of a run: its installer always finishes, then its version is checked."),
        Must("MakeRestorePointAsync", "UpdatesMustFinish", "A restore point that has started must finish."),
        Cancel("UpdateAll_Click", "UpdatesMustFinish", "row"),
        Cancel("UpdateRowPrimary_Click", "UpdatesMustFinish", "row"),
        Cancel("PressUpdatePrimaryAsync", "UpdatesMustFinish", "row", "The row's one button: starts the same run (Maker's page only opens the page)."),
        Cancel("UpdateNotes_Click", "UpdatesMustFinish", "row", "Shows the maker's notes; Update now starts the same run."),
        Short("RestartForDriversAsync", "", "Asks, then hands over to Windows' permission prompt."),

        // ----- Tools: Device repair -----
        Short("CheckBluetoothAsync", "row bar", "A read-only check of a few seconds on its step's own bar."),
        Must("RepairContinue_Click", "RepairMustFinish", "Each repair step must finish once started; its step's own bar shows the motion."),
        Must("RunRepairStepAsync", "RepairMustFinish", "Each repair step must finish once started; its step's own bar shows the motion."),

        // ----- Tools: Duplicate and large files, Disk check, Registry size, Space Map, SSD Trim -----
        Cancel("FindDuplicatesAsync", "DuplicatesWait", "DuplicateStopButton"),
        Cancel("DuplicateRecycle_Click", "DuplicatesWait", "built-in", "Stops between files; each is in the Recycle Bin or where it was."),
        Cancel("Disk_Expanded", "DiskWait", "built-in", "Reads drive health the first time Disk check opens."),
        Cancel("DiskAgain_Click", "DiskWait", "built-in", "Reads drive health again."),
        Cancel("ReadDiskHealthAsync", "DiskWait", "built-in", "A quick read that changes nothing; a stop keeps the last results."),
        Cancel("DiskCheck_Click", "DiskFileWait", "built-in", "The file check only reads; a stop changes nothing."),
        Short("DiskRepair_Click", "", "Marks the drive for a check at the next restart: one quick Windows command."),
        Cancel("RegistryMeasure_Click", "RegistryWait", "RegistryMeasureCancelButton"),
        Cancel("ScanSpaceMapAsync", "SpaceMapWait", "SpaceMapCancelButton", "Space Map only reads a drive or folder; Cancel says how much was measured."),
        Cancel("SpaceMapAction_Click", "gauge", "ScanCircleButton", "Clean… hands over to the gauge's scan (with its own Cancel) or opens Clean; Open is instant."),
        Cancel("OpenCleanAtAsync", "gauge", "ScanCircleButton", "Scans on the gauge first when there is no result yet."),
        Cancel("LoadTrimDrivesAsync", "TrimWait", "TrimCancelButton"),
        Cancel("TrimDrive_Click", "row bar", "row", "The row's own bar; its button turns into Cancel. Stopping a trim is safe."),

        // ----- Tools: Registry -----
        Must("RegistryBackupNow_Click", "RegistryBackupWait", "Windows' export runs in one go; it changes nothing on the PC."),
        Must("RegistryRestore_Click", "RegistryBackupWait", "A registry import must finish once started."),
        Short("RegistryBackupDelete_Click", "", "Deletes one backup file (after asking)."),
        Cancel("SearchRegistryAsync", "RegistrySearchWait", "built-in"),
        Cancel("RegistryDelete_Click", "RegistrySearchWait", "built-in", "Stops between entries; each is exported and deleted, or left as it was."),
        Cancel("RefreshContextMenuAsync", "ContextMenuWait", "built-in"),
        Cancel("ContextMenuRemove_Click", "ContextMenuWait", "built-in", "Stops between entries."),
        Must("ContextMenuUndo_Click", "ContextMenuWait", "A registry import must finish once started."),

        // ----- Tools: Shredder -----
        Cancel("Shred_Click", "ShredWait", "built-in", "Stops between files."),
        Cancel("WipeDrive_Click", "ShredWait", "built-in", "Stops between written blocks; the fill file is removed."),
        Cancel("RunShredWork", "ShredWait", "built-in"),

        // ----- Tools: Performance -----
        Cancel("RefreshRamLeaksAsync", "RamWait", "built-in"),
        Must("RamTrimStandby_Click", "RamWait", "One Windows call that cannot be stopped halfway."),
        Short("FreeRamAppAsync", "", "One quick Windows request for one program's idle memory; nothing closes."),
        Short("CloseRamAppAsync", "", "Closes one program (at most about three seconds), then may start it again."),
        Cancel("ScanGpuShadersAsync", "GpuWait", "built-in"),
        Cancel("GpuClear_Click", "GpuWait", "built-in", "Stops between files."),
        Short("GpuRestartDriver_Click", "", "Sends Windows' graphics reset keys: instant."),
        Cancel("RefreshCpuPowerAsync", "PowerWait", "built-in"),
        Short("PowerPlanSelect_Click", "", "Switches the active plan: one quick Windows command."),
        Must("HushPowerPlan_Click", "PowerWait", "Creating the plan and its settings must finish so the plan is complete."),
        Short("PowerUndo_Click", "", "Switches back to the previous plan: one quick Windows command."),
        Cancel("RefreshUsageAsync", "UsageWait", "built-in", "One second of measuring."),
        Short("CloseUsageProgramAsync", "", "Closes one program (at most about a second and a half)."),
        Short("RefreshGameSessionAsync", "", "A quick read of the services and helpers that could be paused."),
        Must("GameStart_Click", "GameWait", "Starting a session must finish so the list of paused services stays exact."),
        Must("GameEnd_Click", "GameWait", "Ending a session must finish so every paused service runs again."),
        Quiet("RestoreGameSessionIfLeft", "At start, quietly ends a session left on by a crash."),

        // ----- Tools: Repair -----
        Cancel("SystemHealthCheck_Click", "row bar", "SystemHealthCancelButton", "The read-only check can be stopped."),
        Cancel("RunSystemHealthCheckAsync", "row bar", "SystemHealthCancelButton"),
        Must("SystemHealthRepair_Click", "SystemHealthMustFinish", "Repairing Windows' files must finish; the repair step's own bar shows the motion."),
        Cancel("RefreshNetworkConnectionsAsync", "NetworkWait", "built-in"),
        Short("NetFlush_Click", "", "Empties Windows' address cache: instant."),
        Must("NetworkReset_Click", "NetworkResetWait", "A network reset must finish once started."),
        Short("Network_Expanded", "", "Reads which connection is in use: a quick local read."),
        Short("ReadNetAdapterAsync", "", "A quick local read of the connection in use and its DNS."),
        Cancel("CheckNetworkPathAsync", "NetPathWait", "built-in", "Only reads; a stop changes nothing."),
        Must("NetRenew_Click", "NetRenewWait", "Renewing the address must finish, or the PC could be left offline."),
        Short("NetDnsChoose_Click", "", "Opens the DNS choices after a quick local read."),
        Must("SwitchDnsAsync", "NetDnsWait", "Switching DNS must finish, so the connection is never left without DNS."),
        Must("UndoDnsAsync", "NetDnsWait", "Putting DNS back must finish, so the connection is never left without DNS."),
        Short("NetWifi_Click", "", "Reads the saved Wi-Fi networks: one quick Windows call."),
        Short("ShowWifiAsync", "", "Reads the saved Wi-Fi networks: one quick Windows call."),
        Short("NetWifiForget_Click", "", "Forgets one network: one quick Windows call."),
        Short("NetworkAdminAsync", "", "Asks whether to restart as administrator; nothing runs."),
        Cancel("MeasureNetworkDelayAsync", "NetDelayWait", "built-in", "Only measures; a stop changes nothing."),
    ];
}
