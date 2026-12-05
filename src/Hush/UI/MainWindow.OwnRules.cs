using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Hush;

// One row of "Never clean these": a file, a folder or a whole kind of item (a review category).
public sealed class KeepRow(string kind, string name, string detail, string key)
{
    public string Kind { get; } = kind;
    public string Name { get; } = name;
    public string Detail { get; } = detail;
    internal string Key { get; } = key;
    public string RemoveLabel => $"Take {Name} off the Never clean list";
}

// A kind of item the search offers to keep.
public sealed class KeepCategoryMatch(string id, string name)
{
    internal string Id { get; } = id;
    public string Name { get; } = name;
    public string AddLabel => $"Never clean {Name}";
}

// One row of "Also clean these folders".
public sealed class OwnFolderRow(OwnFolder folder)
{
    internal OwnFolder Folder { get; } = folder;
    public string Name => Path.GetFileName(Path.TrimEndingDirectorySeparator(Folder.Path)) is { Length: > 0 } name ? name : Folder.Path;
    public string Detail => $"{Folder.Path} · {Folder.Pattern} · {OwnFolders.AgeLabel(Folder.Days)}";
    public string RemoveLabel => $"Stop cleaning {Name}";
}

// Settings > Cleaning rules (Phase 5, owner, December 5, 2026: "recommended features"; recommended options taken, recorded in the project notes).
// Everything here is quick and changes no file: adding checks a path and saves the list, so there is no wait and nothing to cancel. The engine gets a fresh
// snapshot after every change (ApplyOwnRules), so the next scan and clean follow it at once. The keep-list is added to here only (not from the Clean page).
public partial class MainWindow
{
    private readonly ObservableCollection<KeepRow> keepRows = [];
    private readonly ObservableCollection<OwnFolderRow> ownRows = [];
    private const int CategoryMatchLimit = 6;

    // The pickers (tests replace them; the real ones are Windows' own file and folder dialogs). Null = nothing was chosen.
    internal Func<string?> PickKeepFile { get; set; } = () => null;
    internal Func<string?> PickKeepFolder { get; set; } = () => null;
    internal Func<string?> PickOwnFolder { get; set; } = () => null;

    private string? PickFile(string title)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = title };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private string? PickFolder(string title)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = title };
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    private void InitializeOwnRules()
    {
        PickKeepFile = () => PickFile("Choose a file Hush must never clean");
        PickKeepFolder = () => PickFolder("Choose a folder Hush must never clean");
        PickOwnFolder = () => PickFolder("Choose a folder of your own for Hush to clean");
        KeepRowsList.ItemsSource = keepRows;
        OwnFolderList.ItemsSource = ownRows;
        RemoveEmptyFoldersBox.IsChecked = prefs.RemoveEmptyFolders;
        RefreshOwnRules();
    }

    // The engine follows the saved rules as one snapshot.
    private void ApplyOwnRules()
    {
        engine.Keep = new KeepList(prefs.KeepFiles, prefs.KeepFolders, prefs.KeepCategories);
        engine.OwnFolders = prefs.OwnFolders.Select(folder => new OwnFolder { Path = folder.Path, Pattern = folder.Pattern, Days = folder.Days }).ToList();
        engine.RemoveEmptyFolders = prefs.RemoveEmptyFolders;
    }

    private void RefreshOwnRules()
    {
        keepRows.Clear();
        foreach (string folder in prefs.KeepFolders) keepRows.Add(new("Folder", Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } name ? name : folder, folder, "folder:" + folder));
        foreach (string file in prefs.KeepFiles) keepRows.Add(new("File", Path.GetFileName(file), file, "file:" + file));
        foreach (string id in prefs.KeepCategories)
            keepRows.Add(new("Kind", ReviewCategory.Definitions.FirstOrDefault(d => d.Id == id)?.Title ?? id, "Every item of this kind, in every scan", "category:" + id));
        ownRows.Clear();
        foreach (var folder in prefs.OwnFolders) ownRows.Add(new(folder));
        int kept = keepRows.Count;
        KeepSummary.Text = kept == 0 ? "Nothing yet; add a file, a folder or a kind of item" : kept == 1 ? "1 thing Hush leaves alone" : $"{kept} things Hush leaves alone";
        OwnFoldersSummary.Text = ownRows.Count == 0 ? "None yet; found later as Review items you choose" : ownRows.Count == 1 ? "1 folder, found as Review items you choose" : $"{ownRows.Count} folders, found as Review items you choose";
        RulesSummary.Text = $"{(prefs.RemoveEmptyFolders ? "Empty folders removed" : "Empty folders kept")} · {kept} kept · {ownRows.Count} of your own";
        ShowCategoryMatches();
        ApplyOwnRules();
    }

    private void RemoveEmptyFolders_Click(object sender, RoutedEventArgs e)
    {
        prefs.RemoveEmptyFolders = RemoveEmptyFoldersBox.IsChecked == true;
        SavePreferences();
        RefreshOwnRules();
    }

    // Adds a file or folder to the keep-list (keeping is always safe, so any full local path is accepted). False when it is not a full path or already kept.
    internal bool AddKeep(string path, bool folder)
    {
        string? full = KeepList.Full(path);
        if (full == null) return false;
        var list = folder ? prefs.KeepFolders : prefs.KeepFiles;
        if (list.Contains(full, StringComparer.OrdinalIgnoreCase)) return false;
        list.Add(full);
        SavePreferences();
        RefreshOwnRules();
        return true;
    }

    internal bool AddKeepCategory(string id)
    {
        if (ReviewCategory.Definitions.All(d => d.Id != id) || prefs.KeepCategories.Contains(id)) return false;
        prefs.KeepCategories.Add(id);
        KeepCategorySearch.Text = "";
        SavePreferences();
        RefreshOwnRules();
        return true;
    }

    private void KeepAddFile_Click(object sender, RoutedEventArgs e) { if (PickKeepFile() is string path) AddKeep(path, folder: false); }
    private void KeepAddFolder_Click(object sender, RoutedEventArgs e) { if (PickKeepFolder() is string path) AddKeep(path, folder: true); }
    private void KeepCategoryAdd_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is KeepCategoryMatch match) AddKeepCategory(match.Id); }

    private void KeepRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not KeepRow row) return;
        string value = row.Key[(row.Key.IndexOf(':', StringComparison.Ordinal) + 1)..];
        if (row.Key.StartsWith("folder:", StringComparison.Ordinal)) prefs.KeepFolders.RemoveAll(path => path.Equals(value, StringComparison.OrdinalIgnoreCase));
        else if (row.Key.StartsWith("file:", StringComparison.Ordinal)) prefs.KeepFiles.RemoveAll(path => path.Equals(value, StringComparison.OrdinalIgnoreCase));
        else prefs.KeepCategories.Remove(value);
        SavePreferences();
        RefreshOwnRules();
    }

    private void KeepCategorySearch_Changed(object sender, TextChangedEventArgs e) => ShowCategoryMatches();

    // The kinds of item whose name holds what was typed (a few at most), leaving out the ones already kept.
    private void ShowCategoryMatches()
    {
        string text = KeepCategorySearch.Text.Trim();
        KeepCategoryMatches.ItemsSource = text.Length == 0 ? null
            : ReviewCategory.Definitions.Where(d => !prefs.KeepCategories.Contains(d.Id) && d.Title.Contains(text, StringComparison.OrdinalIgnoreCase))
                .Take(CategoryMatchLimit).Select(d => new KeepCategoryMatch(d.Id, d.Title)).ToList();
    }

    private int ChosenOwnAge() => new[] { OwnAge0, OwnAge7, OwnAge30, OwnAge90 }.FirstOrDefault(choice => choice.IsChecked == true)?.Tag is string tag && int.TryParse(tag, out int days) ? days : 30;

    // Adds one of the person's own folders after the same checks the engine makes before every scan and clean. Null = added; otherwise the plain reason,
    // which also shows under the row.
    internal string? AddOwnFolder(string path, string pattern, int days)
    {
        var folder = new OwnFolder { Path = KeepList.Full(path) ?? path, Pattern = string.Join(';', pattern.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)), Days = days };
        string? reason = null;
        if (prefs.OwnFolders.Any(other => other.Path.Equals(folder.Path, StringComparison.OrdinalIgnoreCase))) reason = "This folder is already on your list.";
        else if (!OwnFolders.Check(folder, engine.OwnFolderRules ?? CleanupEngine.CurrentRootRules(), out string why)) reason = why;
        OwnFoldersNote.Text = reason == null ? "" : $"Not added: {reason}";
        OwnFoldersNote.Visibility = reason == null ? Visibility.Collapsed : Visibility.Visible;
        if (reason != null) return reason;
        prefs.OwnFolders.Add(folder);
        SavePreferences();
        RefreshOwnRules();
        return null;
    }

    private void OwnAddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (PickOwnFolder() is string path) AddOwnFolder(path, OwnPatternBox.Text, ChosenOwnAge());
    }

    private void OwnRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not OwnFolderRow row) return;
        prefs.OwnFolders.Remove(row.Folder);
        OwnFoldersNote.Visibility = Visibility.Collapsed;
        SavePreferences();
        RefreshOwnRules();
    }
}
