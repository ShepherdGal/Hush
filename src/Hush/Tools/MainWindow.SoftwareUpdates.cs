using System.IO;
using System.Windows;

namespace Hush;

// Tools > Apps > Software Updates (Phase 8, December 14, 2026; owner's pick: the calm hybrid, everything inside the tool's one card).
// What it does, in order, all on fakes in the tests:
// 1. Programs show as soon as Windows' app installer answers; icons and what-changed lines fill in after; drivers have their own step and arrive later.
// 2. Programs the installer could not match are looked up by name and shown apart ("Matched by name", badge Check, never ticked for the person); pinned
//    programs are "Held back"; programs that update themselves say so.
// 3. An update counts as done only when the version really changed: that one program is asked again afterwards. A failure shows a Risk badge "Not
//    updated", the plain reason and "Try again".
// 4. After a run the list asks again by itself, and Home's App updates tile follows (lowered after each install).
// 5. Skip this version and Never update this program are kept in settings and can be undone; a restore point is made first when the option is on.
//    Updating on a schedule is NOT offered (it needs its own consent design first).
// 6. (Owner, December 15, 2026: "just make the update"; pick "Through Windows' installer".) Windows' catalog can trail the maker: for programs it downloads
//    from the maker's own public release page, Hush also reads that page's newest stable release; a newer one joins "Newer from the maker" and Update
//    installs it through Windows' app installer from the catalog's own recipe carried over (MakerInstall; administrator mode).
public partial class MainWindow
{
    internal static Func<ISoftwareUpdater> SoftwareUpdaterFactory = () => new WingetUpdater();
    internal static Func<IDriverUpdates> DriverUpdatesFactory = () => new WindowsDriverUpdates();
    internal static Func<IMakerReleaseReader> MakerReleasesFactory = () => new WebMakerReleaseReader();
    private IMakerReleaseReader? makerReader;
    private IMakerReleaseReader MakerReader => makerReader ??= MakerReleasesFactory();
    private readonly Dictionary<string, MakerReleases?> makerSources = new(StringComparer.OrdinalIgnoreCase);   // "id|version" -> its maker's page, if any
    private readonly Dictionary<string, string?> makerTags = new(StringComparer.OrdinalIgnoreCase);             // "owner/page" -> newest release tag, this session
    private ISoftwareUpdater? softwareUpdater;
    private ISoftwareUpdater Updater => softwareUpdater ??= SoftwareUpdaterFactory();
    private IDriverUpdates? driverUpdates;
    private IDriverUpdates Drivers => driverUpdates ??= DriverUpdatesFactory();

    private List<AppUpdateRow> updateRows = [];
    private List<DriverUpdateRow> driverRows = [];
    private readonly List<UpdateRow> updatedNow = [];                    // done this session, shown under "Updated just now" until Hush closes
    private List<InstalledApp> upToDateApps = [];
    private readonly Dictionary<string, (UpdateState State, string Reason)> updateOutcomes = [];   // "key|new version" -> how its last try went
    private readonly Dictionary<string, UpdateNotes> notesCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AppUpdate?> byNameCache = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? updatesCancellation;   // the search
    private CancellationTokenSource? updatesRun;            // an install run
    private string? programsNote, driversNote;
    private bool programsChecked, driversChecked, driversNeedUpdateOn, namesLooking, makersLooking, driversLooking, restoreMadeThisRun;
    private UpdateRow? menuRow;

    internal const string StoreUpdatesPage = "ms-windows-store://downloadsandupdates";
    internal const int ByNameLookupLimit = 200, MakerLookupLimit = 150;
    internal IReadOnlyList<AppUpdateRow> AppUpdateRows => updateRows;
    internal IReadOnlyList<DriverUpdateRow> DriverUpdateRows => driverRows;
    internal IReadOnlyList<UpdateRow> UpdatedNowRows => updatedNow;
    // Test seam: every line in order, the folding Up to date section included (its head, then its lines).
    internal IReadOnlyList<object> UpdateLines => [.. UpdatesList.ItemsSource as IReadOnlyList<object> ?? [], .. upToDateHead == null ? [] : new object[] { upToDateHead },
        .. UpToDateList.ItemsSource as IReadOnlyList<object> ?? []];
    internal bool UpToDateOpen => UpToDateFold.IsChecked == true;
    private UpdateGroupHead? upToDateHead;
    internal string UpdatesHeadShown => UpdatesSay.Text + " · " + UpdatesSmall.Text;
    internal bool UpdatesBusy => updatesCancellation != null || updatesRun != null;

    private void OpenStoreUpdates_Click(object sender, RoutedEventArgs e) => LinkOpener(StoreUpdatesPage);
    private void DriversUpdateOn_Click(object sender, RoutedEventArgs e) => UpdateBackOn_Click(sender, e);
    private void RefreshUpdates_Click(object sender, RoutedEventArgs e) => _ = RefreshAppUpdatesAsync();

    private void Updates_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        UpdatesRestoreSwitch.IsChecked = prefs.UpdatesRestorePoint; UpdatesDriversSwitch.IsChecked = prefs.UpdatesDrivers;
        UpToDateFold.IsChecked = false;   // closed each time the card opens (owner's pick)
        if (!programsChecked && !driversChecked && !UpdatesBusy) _ = RefreshAppUpdatesAsync();
    }

    private void UpdatesOptions_Click(object sender, RoutedEventArgs e)
    {
        bool open = UpdatesOptions.Visibility != Visibility.Visible;
        UpdatesOptions.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) Motion.Reveal(UpdatesOptions);
    }

    private void UpdatesOption_Click(object sender, RoutedEventArgs e)
    {
        prefs.UpdatesRestorePoint = UpdatesRestoreSwitch.IsChecked == true;
        prefs.UpdatesDrivers = UpdatesDriversSwitch.IsChecked == true;
        SavePreferences();
    }

    // ----- Looking for updates -----

    internal async Task RefreshAppUpdatesAsync(bool afterRun = false, bool searchDrivers = true)
    {
        if (updatesCancellation != null) return;
        updatesCancellation = new CancellationTokenSource();
        var token = updatesCancellation.Token;
        programsNote = null; programsChecked = false;
        bool askDrivers = prefs.UpdatesDrivers && searchDrivers;
        if (askDrivers) { driversNote = null; driversChecked = false; driversNeedUpdateOn = false; }
        if (!afterRun) UpdatesStatus.Visibility = Visibility.Collapsed;
        DriversUpdateOnButton.Visibility = Visibility.Collapsed;
        // Never blank while waiting: the named steps tick off as each answer arrives, over one easing bar, with a Cancel on the heading line.
        var steps = new List<string> { "Your programs", "Programs matched by name", "Makers' own release pages" };
        if (askDrivers) steps.Add("Drivers from Windows Update");
        UpdatesWait.Begin(afterRun ? "Checking again" : "Looking for updates", 30, [.. steps]);
        UpdatesWait.AllowCancel(() => updatesCancellation?.Cancel());
        // Drivers are asked at once and fill in whenever their answer arrives (their searches run side by side); programs come first.
        driversLooking = askDrivers;
        ShowUpdates();
        var drivers = askDrivers ? ApplyDriversAsync(Drivers.SearchAsync(token), 3) : Task.CompletedTask;
        try
        {
            await ReadProgramsAsync(token);
            UpdatesWait.Done(0, programsNote != null ? "Could not be checked" : CountWords(updateRows.Count, "update", "found", "All up to date"));
            UpdatesWait.Now(1);
            ShowUpdates();
            int byName = programsChecked ? await LookUpByNameAsync(token) : 0;
            namesLooking = false;
            UpdatesWait.Done(1, programsChecked ? CountWords(byName, "program", "found", "None found") : "Not checked");
            UpdatesWait.Now(2);
            int newer = programsChecked ? await CheckMakersAsync(token) : 0;
            makersLooking = false;
            ShowUpdates();
            UpdatesWait.Done(2, programsChecked ? CountWords(newer, "newer version", "found", "Nothing newer") : "Not checked");
            if (askDrivers) UpdatesWait.Now(3);
            await drivers;
        }
        catch (OperationCanceledException) { }
        finally { updatesCancellation = null; namesLooking = false; makersLooking = false; driversLooking = false; }
        ShowUpdates();
        if (token.IsCancellationRequested)
        {
            UpdatesWait.Cancel();
            ShowUpdatesStatus("Stopped. What was found before the stop is shown" + (askDrivers && !driversChecked ? "; drivers were not checked. Press Check again to look for them." : "."));
        }
        else await UpdatesWait.FinishAsync();
        ShowUpdates();
        RecordUpdatesCount();
    }

    private static string CountWords(int count, string what, string verb, string none) => count == 0 ? none : $"{count} {what}{(count == 1 ? "" : "s")} {verb}";

    private async Task ReadProgramsAsync(CancellationToken token)
    {
        if (!Updater.Available) { programsNote = "Windows' app installer is not on this PC, so programs can't be checked. Install \"App Installer\" from the Store to use this."; return; }
        IReadOnlyList<AppUpdate> list;
        try { list = await Updater.ListAsync(token); }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { programsNote = "Programs can't be checked right now: " + ex.Message; return; }
        var rows = list.Where(update => update.Kind != UpdateKind.ByName).Select(NewAppRow).ToList();
        // An update that was confirmed but is listed again with the same new version: the list is the truth, so it is offered again.
        updatedNow.RemoveAll(done => done is AppUpdateRow && rows.Any(row => row.Key.Equals(done.Key, StringComparison.OrdinalIgnoreCase) && row.To == done.To));
        // Rows found by name earlier stay until their lookup runs again.
        rows.AddRange(updateRows.Where(row => row.ByName && row.State != UpdateState.Done && rows.All(other => !other.Key.Equals(row.Key, StringComparison.OrdinalIgnoreCase))));
        updateRows = [.. rows.OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)];
        programsChecked = true;
        _ = FillUpdateIconsAsync(updateRows);
        _ = FillUpdateNotesAsync(token);
    }

    // A program's row with what the person chose before (skip this version, never) and how its last try went.
    private AppUpdateRow NewAppRow(AppUpdate update)
    {
        var row = new AppUpdateRow(update) { ByName = update.Kind == UpdateKind.ByName };
        if (notesCache.TryGetValue(update.Id + "|" + update.Available, out var notes)) row.Notes = notes;
        if (prefs.UpdateNever.Contains(update.Id, StringComparer.OrdinalIgnoreCase)) row.State = UpdateState.Never;
        else if (prefs.UpdateSkips.Contains(update.Id + "|" + update.Available, StringComparer.OrdinalIgnoreCase)) row.State = UpdateState.SkipVersion;
        else if (update.Kind == UpdateKind.HeldBack) row.State = UpdateState.HeldBack;
        else if (updateOutcomes.TryGetValue(row.Key + "|" + row.To, out var outcome)) { row.State = outcome.State; row.Reason = outcome.Reason; }
        return row;
    }

    // Programs the installer could not match, looked up by name (four at a time, at most ByNameLookupLimit). Each one found joins "Matched by name".
    private async Task<int> LookUpByNameAsync(CancellationToken token)
    {
        IReadOnlyList<InstalledApp> installed;
        try { installed = await Updater.InstalledAsync(token); }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { return 0; }
        var listed = updateRows.Select(row => row.Key).Concat(updatedNow.Select(row => row.Key)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        upToDateApps = [.. installed.Where(app => app.Matched && app.Available.Length == 0 && !listed.Contains(app.Id)).OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)];
        ShowUpdates();
        var unmatched = installed.Where(app => !app.Matched && UpdateWords.Compare(app.Version, app.Version) == 0 && !app.Name.Equals("Hush", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(app => app.Name, StringComparer.OrdinalIgnoreCase).Take(ByNameLookupLimit).ToList();
        namesLooking = true;
        int found = 0;
        using var gate = new SemaphoreSlim(4);
        async Task LookUpOneAsync(InstalledApp app)
        {
            string cacheKey = app.Name + "|" + app.Version;
            if (!byNameCache.TryGetValue(cacheKey, out var match))
            {
                await gate.WaitAsync(token);
                try { match = await Updater.FindByNameAsync(app, token); }
                catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { match = null; }
                finally { gate.Release(); }
                byNameCache[cacheKey] = match;
            }
            if (match == null || token.IsCancellationRequested || updateRows.Any(row => row.Key.Equals(match.Id, StringComparison.OrdinalIgnoreCase))
                || updatedNow.Any(row => row.Key.Equals(match.Id, StringComparison.OrdinalIgnoreCase))) return;
            var row = NewAppRow(match);
            updateRows = [.. updateRows.Append(row).OrderBy(each => each.Name, StringComparer.CurrentCultureIgnoreCase)];
            found++;
            _ = FillUpdateIconsAsync([row]);
            _ = FillUpdateNotesAsync(token);
            ShowUpdates();
        }
        await Task.WhenAll(unmatched.Select(LookUpOneAsync));
        token.ThrowIfCancellationRequested();
        return found;
    }

    // Programs whose catalog entry comes from the maker's own release page (three at a time, at most MakerLookupLimit): when the page has a newer stable
    // release than the catalog, an update row gets one line with the maker's version and a program that is otherwise up to date joins "Newer from the
    // maker". Both only link to the page.
    private async Task<int> CheckMakersAsync(CancellationToken token)
    {
        var candidates = updateRows.Where(row => !row.ByName && !row.MakerOnly && row.State != UpdateState.Done).Select(row => (Id: row.Key, Installed: row.From, Row: (AppUpdateRow?)row, App: (InstalledApp?)null))
            .Concat(upToDateApps.Select(app => (Id: app.Id, Installed: app.Version, Row: (AppUpdateRow?)null, App: (InstalledApp?)app))).Take(MakerLookupLimit).ToList();
        makersLooking = true;
        ShowUpdates();
        int found = 0;
        using var gate = new SemaphoreSlim(3);
        async Task CheckOneAsync((string Id, string Installed, AppUpdateRow? Row, InstalledApp? App) one)
        {
            string sourceKey = one.Id + "|" + one.Installed;
            await gate.WaitAsync(token);
            try
            {
                if (!makerSources.TryGetValue(sourceKey, out var source))
                {
                    try { source = await Updater.MakerReleasesAsync(one.Id, token); }
                    catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { source = null; }
                    makerSources[sourceKey] = source;
                }
                if (source == null) return;
                string page = source.Owner + "/" + source.Repo;
                if (!makerTags.TryGetValue(page, out var tag)) makerTags[page] = tag = await MakerReader.LatestTagAsync(source, token);
                if (tag == null || source.VersionOf(tag) is not string newest || UpdateWords.Compare(newest, source.CatalogVersion) is not > 0 || UpdateWords.Compare(newest, one.Installed) is not > 0) return;
                // The maker's newer release replaces what the catalog offered (an update to an older version, or "up to date").
                var made = one.Row is AppUpdateRow row ? NewMakerRow(row.Update.Name, row.Key, row.From, newest, tag, source)
                    : one.App is InstalledApp app ? NewMakerRow(app.Name, app.Id, app.Version, newest, tag, source) : null;
                if (made == null) return;
                if (one.Row != null) updateRows = [.. updateRows.Where(other => other != one.Row)];
                if (one.App != null) upToDateApps = [.. upToDateApps.Where(other => other != one.App)];
                updateRows = [.. updateRows.Append(made).OrderBy(each => each.Name, StringComparer.CurrentCultureIgnoreCase)];
                _ = FillUpdateIconsAsync([made]);
                found++;
                ShowUpdates();
            }
            finally { gate.Release(); }
        }
        await Task.WhenAll(candidates.Select(CheckOneAsync));
        token.ThrowIfCancellationRequested();
        return found;
    }

    private AppUpdateRow NewMakerRow(string name, string id, string installed, string newest, string tag, MakerReleases source)
    {
        var row = new AppUpdateRow(new AppUpdate(name, id, installed, newest, "maker", UpdateKind.MakerOnly)) { CatalogNewest = source.CatalogVersion, MakerSource = source, MakerTag = tag };
        if (updateOutcomes.TryGetValue(row.Key + "|" + row.To, out var outcome)) { row.State = outcome.State; row.Reason = outcome.Reason; }
        else if (!ToolsElevated) row.State = UpdateState.NeedsAdmin;
        return row;
    }

    private async Task ApplyDriversAsync(Task<IReadOnlyList<DriverUpdate>> search, int step)
    {
        try
        {
            var list = await search;
            var done = updatedNow.OfType<DriverUpdateRow>().Select(row => row.Driver.UpdateId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            driverRows = [.. list.Where(driver => !done.Contains(driver.UpdateId)).Select(NewDriverRow)
                .OrderBy(row => Array.IndexOf(DriverCategories.Order, row.Driver.Category)).ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)];
            driversChecked = true;
        }
        catch (OperationCanceledException) { driversLooking = false; UpdatesWait.Done(step, "Stopped"); return; }
        catch (WindowsUpdateOffException) { driversNote = "Windows Update is off, so Hush can't look for driver updates."; driversNeedUpdateOn = true; driverRows = []; }
        catch (TimeoutException) { driversNote = "Windows Update took too long to answer about drivers. Try Check again later."; driverRows = []; }
        catch (DriverSearchException ex) { driversNote = $"Driver updates can't be checked right now (Windows Update error 0x{ex.Code:X8})."; driverRows = []; }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException or IOException)
        { driversNote = "Driver updates can't be checked right now" + (ex is System.Runtime.InteropServices.COMException com ? $" (error 0x{com.HResult:X8})." : "."); driverRows = []; }
        driversLooking = false;
        UpdatesWait.Done(step, driversNote != null ? "Could not be checked" : CountWords(driverRows.Count, "driver update", "found", "No newer drivers"));
        ShowUpdates();
        RecordUpdatesCount();
    }

    private DriverUpdateRow NewDriverRow(DriverUpdate driver)
    {
        var row = new DriverUpdateRow(driver);
        if (updateOutcomes.TryGetValue(row.Key + "|" + row.To, out var outcome)) { row.State = outcome.State; row.Reason = outcome.Reason; }
        else if (!ToolsElevated) row.State = UpdateState.NeedsAdmin;
        return row;
    }

    // Each program's own icon and the room it takes, matched by name from the installed programs on a worker thread (the letter tile stays until then).
    private async Task FillUpdateIconsAsync(IReadOnlyList<AppUpdateRow> rows)
    {
        if (rows.Count == 0) return;
        var installed = Programs;
        var names = rows.Select(row => row.Name).ToList();
        var found = await Task.Run(() => MatchInstalled(installed, names, ProgramIcons.ForProgram));
        foreach (var row in rows)
            if (found.TryGetValue(row.Name, out var match)) { row.InstalledBytes = match.Bytes; row.ProgramIcon = match.Icon; }
    }

    // What changed, from the maker's own notes in the installer's catalog (three at a time, only for updates waiting for the person).
    private async Task FillUpdateNotesAsync(CancellationToken token)
    {
        var wanted = updateRows.Where(row => !row.NotesAsked && !row.MakerOnly && row.State is UpdateState.Ready).Take(60).ToList();
        using var gate = new SemaphoreSlim(3);
        await Task.WhenAll(wanted.Select(async row =>
        {
            string cacheKey = row.Update.Id + "|" + row.Update.Available;
            if (notesCache.TryGetValue(cacheKey, out var known)) { row.Notes = known; return; }
            try
            {
                await gate.WaitAsync(token);
                try { row.Notes = notesCache[cacheKey] = await Updater.NotesAsync(row.Update, token) ?? new UpdateNotes([]); }
                finally { gate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { row.Notes = new UpdateNotes([]); }
        }));
    }

    // Each program's installed program, by name: the same name first, else one name that starts with the other ("Mozilla Firefox" and "Mozilla Firefox (x64
    // en-US)"), comparing letters and digits only and never on fewer than four of them. Returns its size and its own icon (null when it has none).
    internal static Dictionary<string, (long Bytes, System.Windows.Media.ImageSource? Icon)> MatchInstalled(IProgramSystem system, IReadOnlyList<string> names, Func<InstalledProgram, System.Windows.Media.ImageSource?> iconOf)
    {
        var result = new Dictionary<string, (long, System.Windows.Media.ImageSource?)>(StringComparer.CurrentCultureIgnoreCase);
        IReadOnlyList<InstalledProgram> programs;
        try { programs = system.List(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return result; }
        var keyed = programs.Select(program => (Key: UpdateWords.Key(program.Name), Program: program)).Where(entry => entry.Key.Length > 0).ToList();
        foreach (string name in names)
        {
            string key = UpdateWords.Key(name);
            if (key.Length < 4 || result.ContainsKey(name)) continue;
            var candidates = keyed.Where(entry => entry.Key == key).ToList();
            if (candidates.Count == 0) candidates = keyed.Where(entry => Math.Min(entry.Key.Length, key.Length) >= 4 && (entry.Key.StartsWith(key, StringComparison.Ordinal) || key.StartsWith(entry.Key, StringComparison.Ordinal))).ToList();
            if (candidates.Count == 0) continue;
            var best = candidates.MaxBy(entry => entry.Program.Bytes).Program;
            System.Windows.Media.ImageSource? icon = null;
            foreach (var candidate in candidates.Select(entry => entry.Program).Prepend(best))
            {
                try { icon = iconOf(candidate); } catch (Exception) { icon = null; }
                if (icon != null) break;
            }
            result[name] = (best.Bytes, icon);
        }
        return result;
    }

    // ----- The list: calm groups inside the card -----

    private IEnumerable<UpdateRow> AllUpdateRows => updateRows.Cast<UpdateRow>().Concat(driverRows);
    private static bool Moving(UpdateRow row) => row.State is UpdateState.Ready or UpdateState.Queued or UpdateState.Updating;
    private static bool NeedsYou(UpdateRow row) => row.State is UpdateState.Failed or UpdateState.Restart or UpdateState.Unconfirmed or UpdateState.NeedsAdmin or UpdateState.HeldBack
        || (row is AppUpdateRow { Update.Kind: UpdateKind.OwnUpdater } && Moving(row));
    private static bool InReady(UpdateRow row) => Moving(row) && !row.ByName && !row.MakerOnly && !NeedsYou(row);
    private IEnumerable<UpdateRow> ReadyToInstall => AllUpdateRows.Where(row => InReady(row) && row.State == UpdateState.Ready);
    // What Home's tile counts: every update still waiting for the person (not done, not skipped, never or held back).
    internal int UpdatesWaiting => AllUpdateRows.Count(row => row.State is not (UpdateState.Done or UpdateState.SkipVersion or UpdateState.Never or UpdateState.HeldBack));

    internal void ShowUpdates()
    {
        var lines = new List<object>();
        void Group(string title, string why, List<UpdateRow> rows)
        {
            if (rows.Count == 0) return;
            lines.Add(new UpdateGroupHead(title, rows.Count, why));
            lines.AddRange(rows);
        }
        var all = AllUpdateRows.ToList();
        Group("Ready to update", "", [.. all.Where(InReady)]);
        Group("Needs you", "one step from you first", [.. all.Where(NeedsYou)]);
        Group("Matched by name", "check these first", [.. all.Where(row => row.ByName && Moving(row) && !NeedsYou(row))]);
        Group("Newer from the maker", "from the maker's own release, checked before installing", [.. all.Where(row => row.MakerOnly && Moving(row) && !NeedsYou(row))]);
        // Up to date folds (owner, December 15, 2026): its own section under the list, closed until the person opens it.
        var off = all.Where(row => row.State is UpdateState.SkipVersion or UpdateState.Never).ToList();
        var upLines = new List<object>();
        if (updatedNow.Count > 0) { upLines.Add(new UpdateSubHead("Updated just now", false)); upLines.AddRange(updatedNow); }
        if (upToDateApps.Count > 0) { upLines.Add(new UpdateSubHead("Already up to date", false)); upLines.AddRange(Pairs(upToDateApps.Select(app => new UpToDateEntry(app.Name, app.Version)))); }
        if (off.Count > 0)
        {
            upLines.Add(new UpdateSubHead("Not updated by Hush", true));
            upLines.AddRange(Pairs(off.Select(row => new UpToDateEntry(row.Name, row.State == UpdateState.Never ? "Never" : "Skipping " + row.To, row.Key))));
        }
        upToDateHead = upLines.Count > 0 ? new UpdateGroupHead("Up to date", updatedNow.Count + upToDateApps.Count, "") : null;
        UpToDateList.ItemsSource = upLines;
        UpToDateCount.Text = upToDateHead == null ? "" : " " + upToDateHead.CountWhy;
        UpToDatePanel.Visibility = upToDateHead == null ? Visibility.Collapsed : Visibility.Visible;
        UpdatesList.ItemsSource = lines;
        bool looking = updatesCancellation != null;
        int waiting = all.Count(row => Moving(row) || (NeedsYou(row) && row.State != UpdateState.HeldBack)), ready = ReadyToInstall.Count();
        UpdatesSay.Text = waiting > 0 ? CountWords(waiting, "update", "found", "")
            : programsNote != null && !programsChecked ? "Updates can't be checked right now"
            : looking && !programsChecked ? "Looking for updates…"
            : programsChecked ? "Everything is up to date." : "Open to look for newer versions";
        string still = looking && programsChecked ? "still looking" + (namesLooking ? " for programs matched by name…" : makersLooking ? " on makers' own pages…" : driversLooking ? " for drivers…" : "…") : "";
        UpdatesSmall.Text = ready > 0 ? $"{ready} ready to install" + (still.Length > 0 ? " · " + still : "")
            : still.Length > 0 ? char.ToUpperInvariant(still[0]) + still[1..]
            : !looking && (programsChecked || driversChecked) ? "Checked just now." : "";
        UpdateAllButton.Content = ready > 0 ? $"Update all ready ({ready})" : "Update all ready";
        UpdateAllButton.IsEnabled = ready > 0 && updatesRun == null;
        RefreshUpdatesButton.IsEnabled = !UpdatesBusy;
        UpdatesEmpty.Text = programsChecked && !looking && lines.Count == 0 ? "Your programs are up to date." : "";
        UpdatesEmpty.Visibility = UpdatesEmpty.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        StoreUpdatesRow.Visibility = programsChecked || programsNote != null ? Visibility.Visible : Visibility.Collapsed;
        var notes = new[] { programsNote, driversNote }.Where(note => note != null).ToList();
        if (notes.Count > 0 && updatesRun == null) ShowUpdatesStatus(string.Join(" ", notes));
        DriversUpdateOnButton.Visibility = driversNeedUpdateOn ? Visibility.Visible : Visibility.Collapsed;
    }

    private static IEnumerable<UpToDatePair> Pairs(IEnumerable<UpToDateEntry> entries) => entries.Chunk(2).Select(two => new UpToDatePair(two[0], two.Length > 1 ? two[1] : null));

    private void RecordUpdatesCount() { if (programsChecked || driversChecked) RecordAppUpdates(UpdatesWaiting); }

    private void ShowUpdatesStatus(string text) { UpdatesStatus.Text = text; UpdatesStatus.Visibility = Visibility.Visible; }

    // ----- Row buttons -----

    private async void UpdateRowPrimary_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is UpdateRow row) await PressUpdatePrimaryAsync(row); }

    // The row's one button: Update, Try again, Same program, update, Restart as administrator, or Maker's page.
    internal async Task PressUpdatePrimaryAsync(UpdateRow row)
    {
        if (row.State == UpdateState.NeedsAdmin) { await RestartForDriversAsync(); return; }
        if (row is AppUpdateRow program) await RunUpdatesAsync([program], []);
        else if (row is DriverUpdateRow driver) await RunUpdatesAsync([], [driver]);
    }

    private async void UpdateAll_Click(object sender, RoutedEventArgs e) =>
        await RunUpdatesAsync([.. ReadyToInstall.OfType<AppUpdateRow>()], [.. ReadyToInstall.OfType<DriverUpdateRow>()]);

    // During a run the row's own text button is its Cancel (Phase 4A): Skip takes a waiting one out, Stop after this ends the run after the current one.
    private void UpdateRowRun_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is UpdateRow row) StopOrSkipUpdate(row); }

    internal void StopOrSkipUpdate(UpdateRow row)
    {
        if (row.RunAction == "skip") { row.Skipped = true; row.RunAction = ""; row.FillState = "idle"; row.State = UpdateState.Ready; ShowUpdates(); }
        else if (row.RunAction == "stop")
        {
            updatesRun?.Cancel();
            row.RunAction = "stopping";
            foreach (var other in AllUpdateRows.Where(other => other.RunAction == "skip")) other.RunAction = "";
        }
    }

    private void UpdateRowMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement button || button.Tag is not UpdateRow row) return;
        menuRow = row;
        UpdatesSkipVersionButton.Content = $"Skip version {row.To}";
        UpdatesNeverButton.Content = row.ByName ? "Not the same program" : "Never update this program";
        UpdatesRowMenu.PlacementTarget = button;
        UpdatesRowMenu.IsOpen = true;
    }

    private void UpdatesSkipVersion_Click(object sender, RoutedEventArgs e) { UpdatesRowMenu.IsOpen = false; if (menuRow != null) HoldUpdate(menuRow, never: false); }
    private void UpdatesNever_Click(object sender, RoutedEventArgs e) { UpdatesRowMenu.IsOpen = false; if (menuRow != null) HoldUpdate(menuRow, never: true); }

    // Skip this version / Never update: remembered in settings, shown under "Not updated by Hush" with Undo.
    internal void HoldUpdate(UpdateRow row, bool never)
    {
        if (row is not AppUpdateRow program || row.State != UpdateState.Ready) return;
        if (never) { if (!prefs.UpdateNever.Contains(program.Key, StringComparer.OrdinalIgnoreCase)) prefs.UpdateNever.Add(program.Key); }
        else if (!prefs.UpdateSkips.Contains(program.Key + "|" + program.To, StringComparer.OrdinalIgnoreCase)) prefs.UpdateSkips.Add(program.Key + "|" + program.To);
        SavePreferences();
        row.State = never ? UpdateState.Never : UpdateState.SkipVersion;
        ShowUpdates(); RecordUpdatesCount();
    }

    private void UpdateUndo_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is UpToDateEntry entry) UndoUpdateHold(entry.UndoKey); }

    internal void UndoUpdateHold(string key)
    {
        prefs.UpdateNever.RemoveAll(id => id.Equals(key, StringComparison.OrdinalIgnoreCase));
        prefs.UpdateSkips.RemoveAll(skip => skip.StartsWith(key + "|", StringComparison.OrdinalIgnoreCase));
        SavePreferences();
        foreach (var row in updateRows.Where(row => row.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && row.State is UpdateState.Never or UpdateState.SkipVersion)) row.State = UpdateState.Ready;
        ShowUpdates(); RecordUpdatesCount();
    }

    // "What's new": the maker's own notes, with Update now for an update that waits.
    private async void UpdateNotes_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not AppUpdateRow row || row.Notes is not { Lines.Count: > 0 } notes) return;
        string body = $"{row.From} → {row.To}\n\n" + string.Join("\n", notes.Lines.Select(line => "• " + line)) + "\n\nFrom the maker's own notes in Windows' app installer catalog.";
        if (await AskConsent($"What's new in {row.Name}", body, "Update now", "Close")) await RunUpdatesAsync([row], [], asked: true);
    }

    private async Task RestartForDriversAsync()
    {
        if (!await AskConsent("Restart as administrator?", "Drivers and updates from a maker's own release install only in administrator mode. Hush closes and opens again with Windows' own permission prompt; open Software Updates again after the restart.\n\nNothing has been installed.", "Restart", "Not now")) return;
        if (await Task.Run(() => ElevatedLauncher(""))) { ExitForRestart(); return; }
        ShowUpdatesStatus("Windows' permission prompt was declined or could not open, so nothing was installed.");
    }

    // ----- Installing -----

    internal async Task RunUpdatesAsync(List<AppUpdateRow> programs, List<DriverUpdateRow> drivers, bool asked = false)
    {
        if (programs.Count + drivers.Count == 0 || updatesRun != null) return;
        if ((drivers.Count > 0 || programs.Any(row => row.MakerOnly)) && !ToolsElevated) { await RestartForDriversAsync(); return; }
        static string What(int p, int d) => string.Join(" and ", new[] { p > 0 ? $"{p} program{(p == 1 ? "" : "s")}" : "", d > 0 ? $"{d} driver{(d == 1 ? "" : "s")}" : "" }.Where(part => part.Length > 0));
        var (makePoint, pointNote) = RestorePlan();
        if (!asked)
        {
            var body = new List<string>();
            if (programs.Count > 0) body.Add("Programs update one by one through Windows' app installer, quietly, from each maker's official source. Close them first; an open program may not update.");
            if (programs.Any(row => row.ByName)) body.Add("A program matched by name is installed from the app installer's catalog over the one you have. Check it is the same program.");
            if (programs.Any(row => row.MakerOnly)) body.Add("A program newer from its maker installs the maker's own release through Windows' app installer, using the catalog's own install recipe and the checksum the maker published. Windows' app installer is allowed to install from that recipe only during this update.");
            if (drivers.Count > 0) body.Add("Drivers come from Windows Update for your own devices. A device can switch off for a moment while its driver installs, and Windows may need a restart to finish.");
            if (pointNote.Length > 0) body.Add(pointNote);
            body.Add("The maker's license is accepted for you. After each update Hush checks which version is installed.");
            if (!await AskConsent($"Update {What(programs.Count, drivers.Count)}?", string.Join("\n\n", body), "Update", "Cancel")) return;
        }
        using var change = TrackChange("installing updates");
        updatesRun = new CancellationTokenSource();
        var token = updatesRun.Token;
        UpdatesStatus.Visibility = Visibility.Collapsed;
        var chosen = programs.Cast<UpdateRow>().Concat(drivers).ToList();
        foreach (var row in chosen) { row.Skipped = false; row.State = UpdateState.Queued; row.FillState = "queued"; row.RunAction = "skip"; }
        ShowUpdates();
        int ok = 0, failed = 0, skipped = 0, driversOk = 0, driversFailed = 0; bool restart = false, driverInstalled = false, stoppedEarly = false;
        try
        {
            if (makePoint && !await MakeRestorePointAsync(chosen)) { stoppedEarly = true; return; }
            foreach (var row in programs)
            {
                if (token.IsCancellationRequested) break;
                if (row.Skipped) { skipped++; continue; }
                await UpdateOneAsync(row);
                if (row.State == UpdateState.Done) ok++; else failed++;
            }
            var driversToInstall = drivers.Where(row => !row.Skipped).ToList();
            skipped += drivers.Count - driversToInstall.Count;
            if (driversToInstall.Count > 0 && !token.IsCancellationRequested)
            {
                // A driver install that has started must finish (Phase 4A): Windows Update installs the batch in one go, so nothing offers to stop it.
                foreach (var row in driversToInstall) { row.State = UpdateState.Updating; row.Step = "Installing. This must finish."; row.FillState = "working"; row.RunAction = ""; }
                ShowUpdates();
                UpdatesMustFinish.Show("Drivers that have started installing must finish. Stopping halfway could leave a device without a working driver.");
                var result = await Drivers.InstallAsync([.. driversToInstall.Select(row => row.Driver)], null, CancellationToken.None);
                restart = result.RestartNeeded;
                foreach (var row in driversToInstall)
                {
                    string outcome = result.Messages.TryGetValue(row.Driver.UpdateId, out var said) ? said : "Not installed: Windows Update gave no reason.";
                    if (outcome == "Installed") { driversOk++; driverInstalled = true; Finish(row, restart ? UpdateState.Restart : UpdateState.Done, restart ? "Restart Windows to finish installing this driver." : ""); }
                    else { driversFailed++; Finish(row, UpdateState.Failed, outcome); }
                }
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or TimeoutException or WindowsUpdateOffException)
        { foreach (var row in drivers.Where(row => row.State == UpdateState.Updating)) { driversFailed++; Finish(row, UpdateState.Failed, "Not installed: Windows Update stopped (" + ex.Message + ")."); } }
        finally
        {
            UpdatesMustFinish.Hide();
            foreach (var row in chosen) row.RunAction = "";
            // Anything that never got its turn (skipped or stopped) is offered again, unchanged.
            foreach (var row in chosen.Where(row => row.State is UpdateState.Queued or UpdateState.Updating))
            {
                if (token.IsCancellationRequested && !row.Skipped) skipped++;
                row.State = UpdateState.Ready; row.FillState = "idle";
            }
            updatesRun = null;
            ShowUpdates(); RecordUpdatesCount();
        }
        if (stoppedEarly) return;
        var lines = new List<string>();
        if (programs.Count > 0) lines.Add($"Updated {ok} program{(ok == 1 ? "" : "s")}" + (failed > 0 ? $"; {failed} not updated" : ""));
        if (drivers.Count > 0) lines.Add($"Installed {driversOk} driver{(driversOk == 1 ? "" : "s")}" + (driversFailed > 0 ? $"; {driversFailed} not installed" : ""));
        ShowUpdatesStatus(string.Join(". ", lines) + (failed + driversFailed > 0 ? " (the reason is on each line)" : "") + (skipped > 0 ? $"; {skipped} skipped" : "") + (token.IsCancellationRequested ? "; stopped" : "") + "."
            + (restart ? " Restart Windows to finish installing the drivers." : ""));
        // The list asks again by itself (programs always; drivers only when one was installed).
        if (ok + driversOk > 0) await RefreshAppUpdatesAsync(afterRun: true, searchDrivers: driverInstalled);
    }

    // Whether this run makes a restore point first, and the one line the confirmation says about it.
    private (bool Make, string Note) RestorePlan()
    {
        if (!prefs.UpdatesRestorePoint || restoreMadeThisRun) return (false, "");
        RestorePointStatus status;
        try { status = RestorePoints.Probe(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return (false, "No restore point will be made: Windows did not say whether it can make one."); }
        if (status.RecentPoint) return (false, "A restore point from the last 24 hours is kept, so no new one is made.");
        if (!status.ProtectionOn) return (false, "No restore point will be made: System Protection is off for the system drive.");
        if (!status.CanCreate) return (false, "No restore point will be made: that needs administrator mode.");
        return (true, "Hush makes a restore point first.");
    }

    // The restore point before the first update (must finish). False = it failed, nothing was updated and the rows are offered again.
    private async Task<bool> MakeRestorePointAsync(List<UpdateRow> chosen)
    {
        var first = chosen[0];
        first.State = UpdateState.Updating; first.FillState = "working"; first.RunAction = ""; first.Step = "Making a restore point first. This must finish.";
        ShowUpdates();
        UpdatesMustFinish.Show("A restore point is being made. This must finish.");
        string? error = await Task.Run(() => RestorePoints.Create("Hush: before updating programs"));
        UpdatesMustFinish.Hide();
        if (error != null)
        {
            foreach (var row in chosen) { row.State = UpdateState.Ready; row.FillState = "idle"; row.RunAction = ""; }
            ShowUpdatesStatus($"No restore point could be made: {error} Nothing was updated. To update without one, turn the restore point off in Options.");
            return false;
        }
        restoreMadeThisRun = true;
        first.State = UpdateState.Queued; first.FillState = "queued"; first.RunAction = "skip";
        return true;
    }

    // One program: install, then ask which version is there now. It counts as updated only when the version really changed.
    private async Task UpdateOneAsync(AppUpdateRow row)
    {
        row.State = UpdateState.Updating; row.Step = "Downloading and installing…"; row.FillState = "working"; row.RunAction = "stop";
        ShowUpdates();
        string before = row.From;
        // Owner's choice (kept): Cancel never ends a program's installer midway; the update in progress always finishes.
        UpdateResult result;
        try
        {
            if (row is { MakerOnly: true, MakerSource: MakerReleases source }) { row.Step = "Downloading the maker's release and checking it…"; result = await Updater.UpdateFromMakerAsync(row.Update, source, row.MakerTag, CancellationToken.None); }
            else result = await Updater.UpdateAsync(row.Update, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { result = new(false, "Its installer could not start: " + ex.Message); }
        if (row.RunAction == "stop") row.RunAction = "";
        if (result.RestartNeeded) { Finish(row, UpdateState.Restart, result.Message); return; }
        if (!result.Ok) { Finish(row, UpdateState.Failed, result.Message); return; }
        row.Step = "Checking the version now…";
        string? now;
        try { now = await Updater.VersionNowAsync(row.Update, CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { now = null; }
        if (now == null) Finish(row, UpdateState.Unconfirmed, "The installer said it finished, but Hush could not read the version afterwards.");
        else if (now == row.To || UpdateWords.Compare(now, before) > 0) { row.UpdatedFrom = before; Finish(row, UpdateState.Done, ""); }
        else Finish(row, UpdateState.Failed, $"The installer said it finished, but the version is still {now}. Its own setup may need you.");
    }

    private void Finish(UpdateRow row, UpdateState state, string reason)
    {
        row.Reason = reason; row.State = state; row.FillState = state == UpdateState.Done ? "done" : "failed";
        string key = row.Key + "|" + row.To;
        if (state == UpdateState.Done)
        {
            updateOutcomes.Remove(key);
            if (!updatedNow.Contains(row)) updatedNow.Add(row);
            if (row is AppUpdateRow program) updateRows = [.. updateRows.Where(other => other != program)];
            if (row is DriverUpdateRow driver) driverRows = [.. driverRows.Where(other => other != driver)];
        }
        else updateOutcomes[key] = (state, reason);
        ShowUpdates(); RecordUpdatesCount();
    }
}
