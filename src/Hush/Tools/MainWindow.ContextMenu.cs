using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Hush;

// Registry > Context Menu (Phase D, Pro only): lists dead/missing-target and custom shell context-menu verbs,
// backs up to .reg before removal, supports Undo, and skips core Windows built-in handlers.

internal sealed class ContextMenuRow(ContextMenuEntry entry, Action onChanged) : INotifyPropertyChanged
{
    internal ContextMenuEntry Entry { get; } = entry;
    public string Name => Entry.DisplayLabel;
    public string Detail => $"{Entry.Scope} · {Entry.LocationLabel} · {(string.IsNullOrEmpty(Entry.TargetPath) ? Entry.Command : Entry.TargetPath)}";
    public bool TargetMissing => Entry.TargetMissing;
    public Visibility MissingVisibility => Entry.TargetMissing ? Visibility.Visible : Visibility.Collapsed;
    public bool CanCheck => !Entry.IsMachine || WindowsSystemTools.IsElevated();
    private bool isChecked = entry.TargetMissing;
    public bool Checked
    {
        get => isChecked;
        set { if (isChecked == value) return; isChecked = value; PropertyChanged?.Invoke(this, new(nameof(Checked))); onChanged(); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class MainWindow
{
    internal static Func<IContextMenuSystem> ContextMenuFactory = () => new RealContextMenuSystem();
    private IContextMenuSystem? contextMenuSystem;
    private IContextMenuSystem ContextMenuSystem => contextMenuSystem ??= ContextMenuFactory();

    private List<ContextMenuRow> contextMenuRows = [];
    private CancellationTokenSource? contextMenuCancel;
    private string? lastContextMenuBackup;
    private bool contextMenuLoaded;

    internal IReadOnlyList<ContextMenuRow> ContextMenuRows => contextMenuRows;

    private void ContextMenu_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        if (!contextMenuLoaded && contextMenuCancel == null) _ = RefreshContextMenuAsync();
    }

    private void ContextMenuRefresh_Click(object sender, RoutedEventArgs e) => _ = RefreshContextMenuAsync();
    internal async Task RefreshContextMenuAsync()
    {
        if (contextMenuCancel != null) return;
        contextMenuCancel = new CancellationTokenSource();
        ContextMenuRefreshButton.IsEnabled = false;
        var token = contextMenuCancel.Token;
        ContextMenuWait.Begin("Reading the right-click menu", 4, "Entries for files, folders and the desktop");
        ContextMenuWait.AllowCancel(() => contextMenuCancel?.Cancel());
        try
        {
            var entries = await ContextMenuSystem.ScanAsync(token);
            contextMenuLoaded = true;
            contextMenuRows = entries.Select(e => new ContextMenuRow(e, UpdateContextMenuButton)).ToList();
            ApplyContextMenuFilter();
            int missing = contextMenuRows.Count(r => r.TargetMissing);
            ContextMenuSummary.Text = contextMenuRows.Count == 0
                ? "No custom or broken context menu items found"
                : $"{contextMenuRows.Count:N0} item{(contextMenuRows.Count == 1 ? "" : "s")} ({missing:N0} missing target)";
            if (token.IsCancellationRequested) ContextMenuSummary.Text = $"Stopped early: {contextMenuRows.Count:N0} item{(contextMenuRows.Count == 1 ? "" : "s")} found so far. Nothing was changed.";
            UpdateContextMenuButton();
            if (token.IsCancellationRequested) ContextMenuWait.Cancel(); else await ContextMenuWait.FinishAsync();
        }
        catch (OperationCanceledException) { ContextMenuWait.Cancel(); ContextMenuSummary.Text = "Stopped before it finished. Nothing was changed."; }
        finally
        {
            contextMenuCancel?.Dispose();
            contextMenuCancel = null;
            ContextMenuRefreshButton.IsEnabled = true;
        }
    }

    private void ContextMenuSearch_Changed(object sender, TextChangedEventArgs e) => ApplyContextMenuFilter();

    private void ApplyContextMenuFilter()
    {
        string q = (ContextMenuSearch.Text ?? "").Trim();
        var filtered = q.Length == 0
            ? contextMenuRows
            : contextMenuRows.Where(r => r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Detail.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        ContextMenuList.ItemsSource = filtered;
        ContextMenuSummaryCard.Summary = contextMenuRows.Count > 0 ? ContextMenuSummaryOf(contextMenuRows) : null;
        ContextMenuEmpty.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateContextMenuButton()
    {
        int count = contextMenuRows.Count(r => r.Checked);
        ContextMenuRemoveButton.IsEnabled = count > 0;
        ContextMenuRemoveButton.Content = count > 0 ? $"Remove Selected ({count})" : "Remove Selected";
    }

    private async void ContextMenuRemove_Click(object sender, RoutedEventArgs e)
    {
        if (toolActionBusy) return;
        var chosen = contextMenuRows.Where(r => r.Checked).Select(r => r.Entry).ToList();
        if (chosen.Count == 0) return;
        toolActionBusy = true;
        try
        {
            if (chosen.Any(c => c.IsMachine) && !ContextMenuSystem.IsAdministrator)
            {
                if (!await AskConsent("Restart as administrator?",
                    "Removing all-users context menu entries needs administrator mode. Hush restarts with Windows' own permission prompt; open Registry → Context Menu again after the restart.\n\nNothing has been changed.",
                    "Restart as administrator", "Cancel")) return;
                if (await Task.Run(() => ElevatedLauncher(""))) { ExitForRestart(); return; }
                return;
            }

            if (!await AskConsent($"Remove {chosen.Count} context menu entr{(chosen.Count == 1 ? "y" : "ies")}?",
                "Each removed entry is exported to a .reg backup first so Undo can restore it at any time.",
                "Remove Selected", "Cancel")) return;

            string backupDir = Path.Combine(toolsDataFolder, "Registry backups");
            using var cts = new CancellationTokenSource();
            ContextMenuWait.Begin($"Removing {chosen.Count} entr{(chosen.Count == 1 ? "y" : "ies")}", 4, "Backing up each entry, then removing it");
            ContextMenuWait.AllowCancel(cts.Cancel);
            var result = await ContextMenuSystem.RemoveAsync(chosen, backupDir, cts.Token);
            if (cts.IsCancellationRequested) ContextMenuWait.Cancel(); else await ContextMenuWait.FinishAsync();
            if (result.BackupFile != null)
            {
                lastContextMenuBackup = result.BackupFile;
                ContextMenuUndoButton.Visibility = Visibility.Visible;
            }
            ContextMenuStatus.Text = cts.IsCancellationRequested ? "Stopped. " + result.Message + " The rest was left as it was." : result.Message;
            ContextMenuStatus.Visibility = Visibility.Visible;
            AppendToolLog("context-menu.log", new { at = DateTimeOffset.Now, removed = result.Removed, failed = result.Failed, backup = result.BackupFile });
            await RefreshContextMenuAsync();
        }
        finally { toolActionBusy = false; }
    }

    private async void ContextMenuUndo_Click(object sender, RoutedEventArgs e)
    {
        if (toolActionBusy || string.IsNullOrEmpty(lastContextMenuBackup)) return;
        toolActionBusy = true;
        try
        {
            ContextMenuWait.Begin("Putting the entries back", 3, "Importing the saved copy");
            ContextMenuWait.MustFinish("Putting settings back into Windows must finish once it has started.");
            var (ok, message) = await ContextMenuSystem.UndoAsync(lastContextMenuBackup, CancellationToken.None);
            if (ok) await ContextMenuWait.FinishAsync(); else ContextMenuWait.Cancel();
            ContextMenuStatus.Text = message;
            ContextMenuStatus.Visibility = Visibility.Visible;
            if (ok)
            {
                lastContextMenuBackup = null;
                ContextMenuUndoButton.Visibility = Visibility.Collapsed;
                await RefreshContextMenuAsync();
            }
        }
        finally { toolActionBusy = false; }
    }
}
