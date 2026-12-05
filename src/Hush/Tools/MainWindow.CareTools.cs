using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Hush;

// Tools > Performance > Usage now and Game session (owner, November 28, 2026; Usage Now rebuilt in Phase 4F). Both are read only when opened; nothing polls.
// Phase 4F: one measured program, with each number in its own column (red over its written limit, UsageAdvice) and the close advice worked out for it.
internal sealed class UsageNowRow(UsageRow row, long totalMemory, DateTime nowUtc) : INotifyPropertyChanged
{
    // Phase 4G: the program file's own icon (ProgramIcons, read after the list shows); a letter tile until then, or when it has none.
    public string Initial { get { char first = Name.FirstOrDefault(char.IsLetterOrDigit); return first == default ? "?" : char.ToUpperInvariant(first).ToString(); } }
    public System.Windows.Media.Brush TileBrush => ProgramIcons.TileFor(Name);
    private System.Windows.Media.ImageSource? icon;
    public System.Windows.Media.ImageSource? Icon { get => icon; internal set { icon = value; PropertyChanged?.Invoke(this, new(nameof(Icon))); PropertyChanged?.Invoke(this, new(nameof(HasIcon))); } }
    public bool HasIcon => icon != null;
    public event PropertyChangedEventHandler? PropertyChanged;
    private readonly (CloseAdviceKind Kind, string Why) advice = UsageAdvice.Advise(row, totalMemory, nowUtc);
    internal UsageRow Row { get; } = row;
    public string Name => Row.Name;
    public string CpuText => $"{Row.CpuPercent:0.0} %";
    public string MemoryText => InstalledProgram.FormatBytes(Row.MemoryBytes);
    public string DiskText => Row.DiskBytesPerSecond < 1024 ? "0 KB" : InstalledProgram.FormatBytes((long)Row.DiskBytesPerSecond);
    public string NetworkText => Row.Connections.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
    public bool CpuRed => UsageAdvice.CpuRed(Row);
    public bool MemoryRed => UsageAdvice.MemoryRed(Row, totalMemory);
    public bool DiskRed => UsageAdvice.DiskRed(Row);
    public bool NetworkRed => UsageAdvice.NetworkRed(Row);
    internal CloseAdviceKind Advice => advice.Kind;
    public string AdviceText => advice.Kind switch { CloseAdviceKind.Safe => "Safe to close", CloseAdviceKind.Choice => "Your choice", _ => "Leave it" };
    public BadgeTone AdviceTone => advice.Kind == CloseAdviceKind.Safe ? BadgeTone.Good : BadgeTone.Neutral;
    public string Why => advice.Why;
    public bool CanClose => !Row.Protected && Row.StartTime != null;
    public Visibility CloseVisibility => CanClose ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LockVisibility => CanClose ? Visibility.Collapsed : Visibility.Visible;
    public string CloseName => "Close program " + Name;
    public string LockName => $"{Name} cannot be closed: {Why}";
}

internal sealed class CareChoiceRow(string kind, string key, string title, string detail, object? source = null) : INotifyPropertyChanged
{
    internal string Kind { get; } = kind;
    internal string Key { get; } = key;
    internal object? Source { get; } = source;
    public string Title { get; } = title;
    public string Detail { get; } = detail;
    private bool isChecked;
    public bool Checked { get => isChecked; set { if (isChecked == value) return; isChecked = value; PropertyChanged?.Invoke(this, new(nameof(Checked))); CheckedChanged?.Invoke(); } }
    internal Action? CheckedChanged;
    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class MainWindow
{
    internal static Func<IUsageSystem> UsageSystemFactory = () => new RealUsageSystem();
    private IUsageSystem? usageSystem;
    private IUsageSystem UsageSystem => usageSystem ??= UsageSystemFactory();
    private List<UsageRow> usageRows = [];
    private CancellationTokenSource? usageCancel;
    private string usageSort = "cpu";
    internal IReadOnlyList<UsageNowRow> UsageShown => UsageNowList.ItemsSource as IReadOnlyList<UsageNowRow> ?? [];
    // The PC's memory, for the "over a fifth of the memory" limit (tests set a fixed value).
    internal static Func<long> UsageTotalMemory = () => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    // ----- Usage now -----
    private void UsageNow_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        if (usageRows.Count == 0 && usageCancel == null) _ = RefreshUsageAsync();
    }

    private void UsageRefresh_Click(object sender, RoutedEventArgs e) => _ = RefreshUsageAsync();

    internal async Task RefreshUsageAsync()
    {
        if (usageCancel != null) return;
        usageCancel = new CancellationTokenSource();
        UsageRefreshButton.IsEnabled = false;
        UsageWait.Begin("Measuring for one second", 1.5, "Processor, memory, disk and network of each program");
        UsageWait.AllowCancel(() => usageCancel?.Cancel());
        try
        {
            usageRows = (await UsageSystem.SampleAsync(usageCancel.Token)).ToList();
            ShowUsage();
            UsageSummary.Text = $"Measured at {DateTime.Now:HH:mm:ss} over one second · {usageRows.Count} programs running";
            await UsageWait.FinishAsync();
        }
        catch (OperationCanceledException) { UsageWait.Cancel(); UsageSummary.Text = "Stopped before it finished. Nothing was changed."; }
        finally
        {
            usageCancel?.Dispose(); usageCancel = null;
            UsageRefreshButton.IsEnabled = true;
        }
    }

    private void UsageSort_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string sort || sort == usageSort) return;
        usageSort = sort;
        ShowUsage();
    }

    private void ShowUsage()
    {
        var buttons = new[] { UsageByCpuButton, UsageByMemoryButton, UsageByDiskButton, UsageByNetworkButton };
        foreach (var button in buttons) button.SetResourceReference(ForegroundProperty, (string)button.Tag == usageSort ? "TealTextBrush" : "MutedBrush");
        foreach (var button in buttons) if ((string)button.Tag != usageSort) SegmentPanel.SetIsSelected(button, false);
        foreach (var button in buttons) if ((string)button.Tag == usageSort) SegmentPanel.SetIsSelected(button, true);
        IOrderedEnumerable<UsageRow> sorted = usageSort switch
        {
            "memory" => usageRows.OrderByDescending(r => r.MemoryBytes),
            "disk" => usageRows.OrderByDescending(r => r.DiskBytesPerSecond),
            "network" => usageRows.OrderByDescending(r => r.Connections),
            _ => usageRows.OrderByDescending(r => r.CpuPercent)
        };
        // The 15 that use the most of the chosen kind: the list answers "what is busy", it is not a process list.
        long total = UsageTotalMemory();
        var now = DateTime.UtcNow;
        var shown = sorted.ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).Take(15).Select(r => new UsageNowRow(r, total, now)).ToList();
        UsageNowList.ItemsSource = shown;
        FillIcons(shown, row => ProgramIcons.ForFile(row.Row.Path), (row, icon) => row.Icon = icon);
        UsageEmpty.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UsageHeader.Visibility = shown.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UsageSummaryCard.Summary = shown.Count == 0 ? null : UsageSummaryOf(shown, usageSort switch { "memory" => "memory", "disk" => "disk", "network" => "connections", _ => "processor" });
    }

    private void UsageClose_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is UsageNowRow row) _ = CloseUsageProgramAsync(row); }

    // "Close program" (Phase 4F): always asks first; the popup says why ("Closing frees what it uses. Unsaved work in it is lost."). Hush closes nothing by itself.
    internal async Task CloseUsageProgramAsync(UsageNowRow row)
    {
        if (toolActionBusy || !row.CanClose) return;
        toolActionBusy = true;
        try
        {
            if (!await AskConsent($"Close {row.Name}?", $"Closing frees what it uses. Unsaved work in it is lost. Hush asks {row.Name} to close first; if it is still running after a moment it is ended.", "Close program", "Cancel")) return;
            var result = await MemoryInspector.EndProcessAsync(row.Row.Pid, row.Row.Name, row.Row.StartTime, CancellationToken.None);
            UsageSummary.Text = result.Message;
            if (result.Ok) await RefreshUsageAsync();
        }
        finally { toolActionBusy = false; }
    }

    // ----- Game session -----
    private string? gameSessionFolder;
    private GameSession? gameSession;
    private GameSession GameSessionTool => gameSession ??= new GameSession(serviceTuning, repairServices!, processManager, gameSessionFolder ?? Path.Combine(CleanupEngine.DataDirectory, "Windows settings"));
    private List<CareChoiceRow> gameRows = [];
    private bool gameBusy;
    internal IReadOnlyList<CareChoiceRow> GameRows => gameRows;
    internal bool GameSessionActive => GameSessionTool.Active;

    private void GameSession_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        _ = RefreshGameSessionAsync();
    }

    internal async Task RefreshGameSessionAsync()
    {
        if (gameBusy) return;
        gameBusy = true;
        try
        {
            var tool = GameSessionTool;
            var (servicesFound, helpers) = await Task.Run(() => (tool.PausableServices(), tool.Helpers()));
            gameRows = servicesFound.Select(s => new CareChoiceRow("service", s.Name, s.Title, "Service · " + s.Why + (s.MemoryBytes > 0 ? $" · {InstalledProgram.FormatBytes(s.MemoryBytes)} memory" : ""), s))
                .Concat(helpers.Select(h => new CareChoiceRow("helper", h.Name, h.Name, "Left behind · " + h.Reason + (h.MemoryBytes > 0 ? $" · {InstalledProgram.FormatBytes(h.MemoryBytes)} memory" : ""), h)))
                .ToList();
            foreach (var row in gameRows) row.CheckedChanged = ShowGameButtons;
            GameList.ItemsSource = gameRows;
            GameEmpty.Visibility = gameRows.Count == 0 && !tool.Active ? Visibility.Visible : Visibility.Collapsed;
            ShowGameButtons();
        }
        finally { gameBusy = false; }
    }

    private void ShowGameButtons()
    {
        bool active = GameSessionTool.Active;
        int chosen = gameRows.Count(r => r.Checked);
        GameStartButton.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        GameEndButton.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        GameStartButton.IsEnabled = chosen > 0;
        GameStartButton.Content = chosen > 0 ? $"Start game session ({chosen})" : "Start game session";
        GameSummary.Text = active ? "A game session is on: the services you chose are paused until you end it."
            : gameRows.Count == 0 ? "Nothing to pause right now" : $"{Count(gameRows.Count(r => r.Kind == "service"), "service")} and {Count(gameRows.Count(r => r.Kind == "helper"), "left-behind helper")} you can pause while you play";
        static string Count(int n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";
    }

    private async void GameStart_Click(object sender, RoutedEventArgs e)
    {
        if (toolActionBusy || gameBusy) return;
        var chosen = gameRows.Where(r => r.Checked).ToList();
        if (chosen.Count == 0) return;
        toolActionBusy = true;
        try
        {
            var serviceNames = chosen.Where(r => r.Kind == "service").Select(r => r.Key).ToList();
            if (serviceNames.Count > 0 && repairServices?.IsAdministrator != true)
            {
                if (!await AskConsent("Restart as administrator?", "Pausing services needs administrator mode. Hush restarts with Windows' own permission prompt; open Performance → Game Session again after the restart.\n\nNothing has been changed.", "Restart as administrator", "Cancel")) return;
                if (await Task.Run(() => ElevatedLauncher(""))) { ExitForRestart(); return; }
                return;
            }
            if (!await AskConsent("Start a game session?",
                $"Hush pauses {serviceNames.Count} service{(serviceNames.Count == 1 ? "" : "s")} until you end the session (their start settings are not changed, and they all start again when you end it or the next time Hush opens) and ends {chosen.Count - serviceNames.Count} left-behind helper{(chosen.Count - serviceNames.Count == 1 ? "" : "s")} (they are useless on their own and do not come back). It frees memory and background work; it does not make games run faster by itself.",
                "Start game session", "Cancel")) return;
            using var change = TrackChange("starting a game session");
            var tool = GameSessionTool;
            var helpers = chosen.Where(r => r.Kind == "helper").Select(r => (AppProcess)r.Source!).ToList();
            GameWait.Begin("Starting the game session", Math.Max(2, serviceNames.Count * 1.5 + helpers.Count * 0.5), "Pausing the services you chose", "Ending left-behind helpers");
            GameWait.MustFinish("Starting a session must finish, so the list Hush keeps to start the services again stays exact.");
            var report = await Task.Run(() => tool.Start(serviceNames, helpers, CancellationToken.None));
            await GameWait.FinishAsync();
            AppendToolLog("game-session.log", new { at = DateTimeOffset.Now, action = "start", done = report.Done, problems = report.Problems });
            await ShowResultAsync(report.Problems.Count == 0 ? "Game session on" : "Game session partly on", $"{report.Done.Count} done" + (report.Problems.Count > 0 ? $", {report.Problems.Count} not" : ""),
                report.Done.Select(d => new ResultLine(true, d)).Concat(report.Problems.Select(p => new ResultLine(false, p))).ToList(), "End the session when you stop playing: every paused service starts again.");
        }
        catch (IOException ex) { GameSummary.Text = ex.Message; }
        finally { toolActionBusy = false; await RefreshGameSessionAsync(); }
    }

    private async void GameEnd_Click(object sender, RoutedEventArgs e)
    {
        if (toolActionBusy) return;
        toolActionBusy = true;
        try
        {
            using var change = TrackChange("ending a game session");
            var tool = GameSessionTool;
            GameWait.Begin("Ending the game session", 6, "Starting every paused service again");
            GameWait.MustFinish("Ending a session must finish, so every paused service is running again.");
            var report = await Task.Run(() => tool.End(CancellationToken.None));
            await GameWait.FinishAsync();
            AppendToolLog("game-session.log", new { at = DateTimeOffset.Now, action = "end", done = report.Done, problems = report.Problems });
            await ShowResultAsync(report.Problems.Count == 0 ? "Game session ended" : "Some services did not start", $"{report.Done.Count} back to normal",
                report.Done.Select(d => new ResultLine(true, d)).Concat(report.Problems.Select(p => new ResultLine(false, p))).ToList(), report.Problems.Count == 0 ? "" : "Restarting your PC starts them again too.");
        }
        finally { toolActionBusy = false; await RefreshGameSessionAsync(); }
    }

    // A session left on (Hush closed or crashed while playing) is ended at the next start, quietly, when Hush can start services.
    private async void RestoreGameSessionIfLeft()
    {
        try
        {
            if (!GameSessionTool.Active || repairServices?.IsAdministrator != true) return;
            var tool = GameSessionTool;
            var report = await Task.Run(() => tool.End(CancellationToken.None));
            AppendToolLog("game-session.log", new { at = DateTimeOffset.Now, action = "restore-at-start", done = report.Done, problems = report.Problems });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
    }
}
