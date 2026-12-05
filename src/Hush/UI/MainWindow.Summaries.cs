namespace Hush;

// Phase 4B (owner's pick A, December 5, 2026): the one SummaryCard after every search. Each tool below puts every row in Safe to remove (or
// "Safe to turn off" for the Tweaks lists) / Check first / Leave alone by the WRITTEN rule beside it; the reasons are the ones the card shows.
// The button ticks only the Safe group; Duplicates and Browser extensions tick nothing for the person, so their card has no button.
public partial class MainWindow
{
    private static SummaryGroup Group<T>(IEnumerable<T> rows, Func<T, long> bytes, string why)
    {
        var list = rows.ToList();
        return new SummaryGroup(list.Count, list.Sum(bytes), why);
    }

    // Uninstall leftovers: Safe = a clear match Hush may remove now (LeftoverFinder's Safe rule); Check first = a looser match;
    // Leave alone = needs administrator mode, so it cannot be ticked here.
    internal static SearchSummary LeftoverSummaryOf(IReadOnlyList<LeftoverRow> rows) => new(
        $"Found {rows.Count:N0} thing{(rows.Count == 1 ? "" : "s")} left behind",
        Group(rows.Where(row => row.CanCheck && row.Item.Safe), row => row.Item.Bytes, "Clearly belong to the program you removed"),
        Group(rows.Where(row => row.CanCheck && !row.Item.Safe), row => row.Item.Bytes, "Only a looser match: read them first"),
        Group(rows.Where(row => !row.CanCheck), row => row.Item.Bytes, "Need administrator mode to remove"),
        "Remove the safe ones. Read the others before you tick them. Everything is backed up first.",
        CanTick: true);

    // Removed programs (Phase 4C): the group of each row is LeftoverHunt's written rule. Safe = empty or only caches and logs, nothing on this PC matches it
    // and nothing changed it for 30 days; Check first = holds anything else, sits in a shared folder or changed lately; Leave alone = something alive,
    // security software, or the same publisher still has a program installed.
    internal static SearchSummary HuntSummaryOf(IReadOnlyList<HuntTraceRow> rows, string query) => new(
        query.Length > 0 ? $"Found {rows.Count:N0} place{(rows.Count == 1 ? "" : "s")} for \"{query}\""
            : $"Found {rows.Count:N0} thing{(rows.Count == 1 ? "" : "s")} left by {rows.Select(row => row.Program.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count():N0} removed program{(rows.Select(row => row.Program.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1 ? "" : "s")}",
        Group(rows.Where(row => row.Finding.Group == HuntGroup.Safe), row => row.Finding.Item.Bytes, "Empty, or only caches and logs; nothing matches"),
        Group(rows.Where(row => row.Finding.Group == HuntGroup.First), row => row.Finding.Item.Bytes, "Settings, presets, licences or shared files"),
        Group(rows.Where(row => row.Finding.Group == HuntGroup.Leave), row => row.Finding.Item.Bytes, "Still in use, or its publisher still has a program here"),
        "Remove the safe ones. Open the others and read what is inside before you tick them. Everything is backed up first.",
        CanTick: true);

    // Registry search: Safe =a value whose text is a full local path to a file or folder that is certainly gone (RegistryTraces.CertainlyMissing);
    // Leave alone = protected (Windows needs it) or needs administrator mode; Check first = everything else (Hush cannot tell what it is for).
    internal static SearchSummary RegistrySummaryOf(string text, IReadOnlyList<RegistryFindRow> rows) => new(
        $"Found {rows.Count:N0} place{(rows.Count == 1 ? "" : "s")} for \"{text}\"",
        Group(rows.Where(row => row.CanCheck && row.PointsToMissing), _ => 0, "Point to files that are gone"),
        Group(rows.Where(row => row.CanCheck && !row.PointsToMissing), _ => 0, "Settings Hush cannot match to a program"),
        Group(rows.Where(row => !row.CanCheck), _ => 0, "Windows' own, protected, or need administrator mode"),
        "Delete the safe ones. Look at the others before you delete them. Each one is exported first.",
        CanTick: true);

    // Context menu: Safe = its program file is missing (the entry can only fail); Check first = an entry a program added that still works;
    // Leave alone = an all-users entry without administrator mode.
    internal static SearchSummary ContextMenuSummaryOf(IReadOnlyList<ContextMenuRow> rows) => new(
        $"Found {rows.Count:N0} right-click entr{(rows.Count == 1 ? "y" : "ies")}",
        Group(rows.Where(row => row.CanCheck && row.TargetMissing), _ => 0, "Their program is gone, so they cannot work"),
        Group(rows.Where(row => row.CanCheck && !row.TargetMissing), _ => 0, "Added by programs and still working"),
        Group(rows.Where(row => !row.CanCheck), _ => 0, "For all users: need administrator mode"),
        "Remove the broken ones. Keep the others unless you never use them.",
        CanTick: true);

    // Duplicate and large files: Hush never picks files for the person. Check first = every extra copy and every big file;
    // Leave alone = the last copy of each set (it can never be ticked).
    internal static SearchSummary DuplicateSummaryOf(IReadOnlyList<FoundFileRow> rows)
    {
        var sets = rows.Where(row => row.Set != null).GroupBy(row => row.Set!).ToList();
        int lastCopies = sets.Count;
        long lastBytes = sets.Sum(set => set.First().File.Bytes);
        var extra = sets.SelectMany(set => set.Skip(1)).Concat(rows.Where(row => row.Set == null)).ToList();
        return new($"Found {sets.Count:N0} set{(sets.Count == 1 ? "" : "s")} of copies and {rows.Count(row => row.Set == null):N0} big file{(rows.Count(row => row.Set == null) == 1 ? "" : "s")}",
            new SummaryGroup(0, 0, "Hush never picks your files for you"),
            Group(extra, row => row.File.Bytes, "Extra copies and very big files: you choose"),
            new SummaryGroup(lastCopies, lastBytes, "The last copy of each file"),
            "Tick the copies and big files you don't need. They go to the Recycle Bin.",
            CanTick: false);
    }

    // Browser extensions: Hush removes nothing behind the browser's back, so nothing is ticked. Leave alone = added by a policy (locked);
    // Check first = every other extension (only you know which you use).
    internal static SearchSummary ExtensionSummaryOf(IReadOnlyList<ExtensionRow> rows) => new(
        $"Found {rows.Count:N0} extension{(rows.Count == 1 ? "" : "s")}",
        new SummaryGroup(0, 0, "Only you know which ones you use"),
        Group(rows.Where(row => !row.Locked), _ => 0, "Remove the ones you don't use"),
        Group(rows.Where(row => row.Locked), _ => 0, "Added by your organization: locked"),
        "Remove add-ons you don't recognise or no longer use.",
        CanTick: false);

    // Store apps (Phase 4G): Hush cannot tell which apps you still use, so nothing is ticked and no app is Safe. Leave alone = StoreAppRules (your
    // organization installed it, another app needs it, or Windows' own Store parts); Check first = every other app.
    internal static SearchSummary StoreSummaryOf(IReadOnlyList<StoreAppRow> rows) => new(
        $"{rows.Count:N0} Store app{(rows.Count == 1 ? "" : "s")} take {InstalledProgram.FormatBytes(rows.Sum(row => row.Bytes))}",
        new SummaryGroup(0, 0, "Only you know which ones you still use"),
        Group(rows.Where(row => !row.Locked), row => row.Bytes, "Yours to keep or uninstall"),
        Group(rows.Where(row => row.Locked), row => row.Bytes, "Windows, another app or your organization needs it"),
        "Uninstall apps you no longer use. Reset one that misbehaves; Close one that hangs.",
        CanTick: false);

    // Startup: only what starts now (and the locked ones). Safe = Hush's Suggested list, or its program file is missing; Leave alone = locked;
    // Check first = every other start-up entry.
    internal static SearchSummary StartupSummaryOf(IReadOnlyList<StartupItemChoice> rows)
    {
        var shown = rows.Where(row => row.Candidate.Locked || row.Candidate.StartsNow).ToList();
        return new($"{shown.Count:N0} thing{(shown.Count == 1 ? "" : "s")} start with Windows",
            Group(shown.Where(row => IsSafeStartup(row)), _ => 0, "Updaters and helpers, or their file is gone"),
            Group(shown.Where(row => row.CanEdit && !IsSafeStartup(row)), _ => 0, "Programs you may want at sign-in"),
            Group(shown.Where(row => !row.CanEdit), _ => 0, "Locked by a policy or Windows"),
            "Turn off the safe ones. They still start when you open them.",
            CanTick: true, SafeName: "Safe to turn off");
    }
    private static bool IsSafeStartup(StartupItemChoice row) => row.CanEdit && (row.Suggested || row.Candidate.FileMissing);

    // Services and Scheduled tasks: only what is still on. Safe = Hush's "rarely needed" list or left behind by a removed program;
    // Check first = "read first". Leave alone = none here: Windows' own needed services and tasks are never listed.
    internal static SearchSummary ServiceSummaryOf(IReadOnlyList<ServiceChoice> rows)
    {
        var on = rows.Where(row => !row.WasOff).ToList();
        return new($"{on.Count:N0} service{(on.Count == 1 ? "" : "s")} you may not need",
            Group(on.Where(row => row.Candidate.Level != ServiceLevel.Somewhat), _ => 0, "Rarely needed, or left by a removed program"),
            Group(on.Where(row => row.Candidate.Level == ServiceLevel.Somewhat), _ => 0, "Read what each does first"),
            new SummaryGroup(0, 0, "Windows needs them, so they are not listed"),
            "Turn off the safe ones. Undo turns them back on.",
            CanTick: true, SafeName: "Safe to turn off");
    }

    internal static SearchSummary TaskSummaryOf(IReadOnlyList<TaskChoice> rows)
    {
        var on = rows.Where(row => !row.WasOff).ToList();
        return new($"{on.Count:N0} task{(on.Count == 1 ? "" : "s")} you may not need",
            Group(on.Where(row => row.Candidate.Level != TaskLevel.Somewhat), _ => 0, "Rarely needed, or left by a removed program"),
            Group(on.Where(row => row.Candidate.Level == TaskLevel.Somewhat), _ => 0, "Read what each does first"),
            new SummaryGroup(0, 0, "Windows needs them, so they are not listed"),
            "Turn off the safe ones. Undo turns them back on.",
            CanTick: true, SafeName: "Safe to turn off");
    }

    // Memory (Phase 4F): Safe to free = a program of yours with nothing unusual (freeing its idle memory closes nothing); Worth a look = a program of
    // yours that grew since the last look or holds an unusual number of open items (close and reopen it); Leave alone = locked (Windows, security
    // software, another account, Hush itself). Nothing is ticked: Hush closes nothing by itself.
    internal static SearchSummary MemorySummaryOf(IReadOnlyList<MemoryAppRow> rows, bool tight) => new(
        $"{rows.Count:N0} program{(rows.Count == 1 ? "" : "s")} hold {InstalledProgram.FormatBytes(rows.Sum(row => row.Bytes))}",
        Group(rows.Where(row => !row.Locked && !row.WorthALook), row => row.Bytes, "Yours, nothing unusual: freeing idle memory closes nothing"),
        Group(rows.Where(row => row.WorthALook), row => row.Bytes, "Grew, or holds many open items: close and reopen it"),
        Group(rows.Where(row => row.Locked), row => row.Bytes, "Windows, security software or another account"),
        rows.Any(row => row.WorthALook) ? "Close and reopen the programs worth a look; that usually clears them. Hush closes nothing by itself."
            : tight ? "Close a program you are not using, or free the idle memory of a big one. Hush closes nothing by itself."
            : "Nothing needs doing. If you need room now, free the idle memory of a big program.",
        CanTick: false, SafeName: "Safe to free", FirstName: "Worth a look");

    // Usage Now (Phase 4F): the close advice of the rows shown, by UsageAdvice's written rule. Safe to close = a helper left behind by a closed app, or a
    // windowless program over a limit (never the one in front, never one started in the last minute); Your choice = has a window, or a quiet background
    // program; Leave it = Windows, security software, another account, Hush itself, or a driver's helper.
    internal static SearchSummary UsageSummaryOf(IReadOnlyList<UsageNowRow> rows, string by) => new(
        $"The {rows.Count:N0} busiest by {by}",
        Group(rows.Where(row => row.Advice == CloseAdviceKind.Safe), row => row.Row.MemoryBytes, "Left behind by a closed app, or busy with no window"),
        Group(rows.Where(row => row.Advice == CloseAdviceKind.Choice), row => row.Row.MemoryBytes, "Has a window or runs quietly: only you know"),
        Group(rows.Where(row => row.Advice == CloseAdviceKind.Leave), row => row.Row.MemoryBytes, "Windows, security software or a driver's helper"),
        rows.Any(row => row.Advice == CloseAdviceKind.Safe) ? "You may close the safe ones. Red numbers are over their limit. Hush closes nothing by itself."
            : rows.Any(row => row.CpuRed || row.DiskRed || row.NetworkRed || row.MemoryRed) ? "Red numbers are over their limit. Close a program only if you are done with it; unsaved work is lost."
            : "Nothing is over its limit. Nothing needs closing.",
        CanTick: false, SafeName: "Safe to close", FirstName: "Your choice", LeaveName: "Leave it");

    // The buttons: each ticks ONLY its Safe group, by the same rule as above (switches are staged for Review changes, never applied).
    private void LeftoverSummary_TickSafe(object? sender, EventArgs e)
    {
        foreach (var row in leftoverGroups.SelectMany(group => group.Rows).Where(row => row.CanCheck && row.Item.Safe)) row.Checked = true;
    }
    private void RegistrySummary_TickSafe(object? sender, EventArgs e)
    {
        foreach (var row in registryFinds.Where(row => row.CanCheck && row.PointsToMissing)) row.Checked = true;
    }
    private void ContextMenuSummary_TickSafe(object? sender, EventArgs e)
    {
        foreach (var row in ContextMenuRows.Where(row => row.CanCheck && row.TargetMissing)) row.Checked = true;
    }
    private void StartupSummary_TickSafe(object? sender, EventArgs e)
    {
        foreach (var row in startupChoices.Where(row => row.Candidate.StartsNow && !row.WasOff && IsSafeStartup(row))) row.On = true;
    }
    private void ServicesSummary_TickSafe(object? sender, EventArgs e)
    {
        foreach (var row in serviceChoices.Where(row => !row.WasOff && row.Candidate.Level != ServiceLevel.Somewhat)) row.On = true;
    }
    private void TasksSummary_TickSafe(object? sender, EventArgs e)
    {
        foreach (var row in taskChoices.Where(row => !row.WasOff && row.Candidate.Level != TaskLevel.Somewhat)) row.On = true;
    }
}
