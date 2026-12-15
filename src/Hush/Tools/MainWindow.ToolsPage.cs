using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Hush;

// The Tools page (the Follow bar, Round 3, owner's pick, December 14, 2026): seven category tabs
// (Overview, Apps, Storage, Performance, Registry, Repair, History); the open one's tools sit in the slim row right under it; then ToolFocusCard.
// Tools opens on the Overview; each tool reads data only when opened.
public partial class MainWindow
{
    private sealed record ToolEntry(string Key, string Category, string Title, string Line, string Icon);

    private static readonly ToolEntry[] ToolCatalog =
    [
        // Apps
        new("Programs", "Apps", "Programs", "Remove programs you no longer use, and what they leave behind.", "M3,3.5 H8.5 V9 H3 Z M11.5,3.5 H17 V9 H11.5 Z M3,11 H8.5 V16.5 H3 Z M11.5,11 H17 V16.5 H11.5 Z"),
        new("Store", "Apps", "Store Apps", "Apps from Windows' own Store: remove, reset or close them.", "M4,7 H16 L15,16.5 H5 Z M7.5,7 V5.5 A2.5,2.5 0 0 1 12.5,5.5 V7"),
        new("Extensions", "Apps", "Browser Extensions", "See the add-ons in each browser and remove the ones you don't use.", "M8,3.5 H12 V6.5 A1.5,1.5 0 1 0 12,9.5 H16.5 V16.5 H3.5 V9.5 H8 A1.5,1.5 0 1 1 8,6.5 Z"),
        new("Updates", "Apps", "Software Updates", "Finds newer versions of your programs and drivers, and installs them.", "M10,3.25 A6.75,6.75 0 1 1 9.99,3.25 M10,6.5 V13 M7.2,10.3 L10,13 L12.8,10.3"),
        // Storage
        new("Disk", "Storage", "Disk Check", "Checks that your drives work properly and their files have no errors.", "M3,5 H17 V15 H3 Z M6,12 H10"),
        new("SpaceMap", "Storage", "Space Map", "Shows which folders take the most room.", "M3.5,4.5 H10.5 V10.5 H3.5 Z M12,4.5 H16.5 V8 H12 Z M12,9.5 H16.5 V15.5 H12 Z M3.5,12 H10.5 V15.5 H3.5 Z"),
        new("Duplicates", "Storage", "Duplicate Files", "Finds exact copies and very big files you may not need.", "M6,6.5 H14.5 V16.5 H6 Z M3.5,13.5 V3.5 H12"),
        new("Trim", "Storage", "SSD TRIM", "Tells your SSD which space is free again. Windows does this weekly by itself.", "M4,6 H16 V14 H4 Z M7,10 H13"),
        new("Shredder", "Storage", "Shredder", "Erases files so they cannot be brought back.", "M5,3.5 H12 L15,6.5 V11 H5 Z M6.5,13.5 V16.5 M10,13.5 V16.5 M13.5,13.5 V16.5"),
        // Performance
        new("RamLeaks", "Performance", "Memory", "Shows which programs fill your memory, and what to do about it.", "M4,15 L8,10 L11.5,12.5 L16,5.5"),
        new("GpuShaders", "Performance", "GPU & Shaders", "Clears saved graphics files and restarts the display driver if the screen acts up.", "M3.5,5.5 H16.5 V14.5 H3.5 Z M7,10 H13"),
        new("CpuPower", "Performance", "CPU & Power", "Choose how Windows balances power use, and see what wakes your PC.", "M11,3.5 L6.5,10.5 H10.5 L9,16.5 L13.5,9.5 H9.5 Z"),
        new("UsageNow", "Performance", "Usage Now", "Shows what is using your PC this second, and what is safe to close.", "M3.5,16.5 V11 M7.5,16.5 V7 M11.5,16.5 V9.5 M15.5,16.5 V4.5"),
        new("GameSession", "Performance", "Game Session", "Pauses things you don't need while you play, then turns them back on.", "M5,7 H15 A3,3 0 0 1 15,13 H5 A3,3 0 0 1 5,7 Z M6.5,10 H9 M7.75,8.75 V11.25 M12.5,9.5 H12.51 M14,11 H14.01"),
        // Registry
        new("Registry", "Registry", "Backups & Search", "Finds settings a program left in Windows, by name.", "M4,4 H9 V9 H4 Z M11,4 H16 V9 H11 Z M4,11 H9 V16 H4 Z M13.5,11 V16 M11,13.5 H16"),
        new("RegistrySize", "Registry", "Registry Size", "Measures how much smaller Windows' settings store could be. Nothing changes.", "M4,16.5 V9 M8,16.5 V5 M12,16.5 V11 M16,16.5 V7"),
        new("ContextMenu", "Registry", "Context Menu", "Finds right-click menu entries that are broken or added by programs.", "M4,5 H16 V15 H4 Z M7,8.5 H13 M7,11.5 H11"),
        // Repair
        new("SystemHealth", "Repair", "System Health", "Checks Windows' own files for damage. It only reads; nothing changes.", "M10,3.5 L16,6 V10.5 C16,14 13.4,16.5 10,17.5 C6.6,16.5 4,14 4,10.5 V6 Z M7.5,10.5 L9.3,12.3 L12.8,8.5"),
        new("Repair", "Repair", "Bluetooth", "Fixes Bluetooth that stopped working, gentlest step first.", "M6.5,6.5 L13.5,13.5 L10,17 V3 L13.5,6.5 L6.5,13.5"),
        new("Network", "Repair", "Network", "Fixes a connection that misbehaves, and shows what is online right now.", "M4,14 A8,8 0 0 1 16,14 M6.5,14 A5.5,5.5 0 0 1 13.5,14 M10,14.5 H10.01"),
        // History (Phase 5, features 3 and 4)
        new("Changes", "History", "Changes and Undo", "Everything Hush changed in Windows, with a way to put each back.", "M7,4.5 L4,7.5 L7,10.5 M4,7.5 H12 A4,4 0 0 1 12,15.5 H7.5"),
        new("CleanHistory", "History", "Cleaning History", "What each clean freed, and when, by kind of item.", "M4,5 H16 M4,10 H16 M4,15 H10.5 M14,13 V17 M12,15 H16"),
    ];

    private static readonly (string Key, string Title, string Line, string Icon)[] CategoryCatalog =
    [
        ("Apps", "Apps", "Remove, reset and update the programs and apps on your PC.", "M3,3.5 H8.5 V9 H3 Z M11.5,3.5 H17 V9 H11.5 Z M3,11 H8.5 V16.5 H3 Z M11.5,11 H17 V16.5 H11.5 Z"),
        ("Storage", "Storage", "See what fills your drives, check that they are well, and free space.", "M3,5 H17 V15 H3 Z M6,12 H10"),
        ("Performance", "Performance", "See what uses your PC right now, and free memory when you need it.", "M4,15 L8,10 L11.5,12.5 L16,5.5"),
        ("Registry", "Registry", "Windows' settings store: back it up, search it, and see its size.", "M4,4 H9 V9 H4 Z M11,4 H16 V9 H11 Z M4,11 H9 V16 H4 Z M13.5,11 V16 M11,13.5 H16"),
        ("Repair", "Repair", "Check Windows and fix Bluetooth or a network that stopped working.", "M10,3.5 L16,6 V10.5 C16,14 13.4,16.5 10,17.5 C6.6,16.5 4,14 4,10.5 V6 Z M7.5,10.5 L9.3,12.3 L12.8,8.5"),
        ("History", "History", "What Hush changed and cleaned, and how to put changes back.", "M4.5,10 A5.5,5.5 0 1 0 6.1,6.1 M3.8,3.6 V6.6 H6.8 M10,7 V10 L12.2,11.4"),
    ];

    private static readonly Dictionary<string, Geometry> ToolIcons = ToolCatalog
        .Select(t => (t.Key, t.Icon))
        .Concat(CategoryCatalog.Select(c => (c.Key, c.Icon)))
        .GroupBy(x => x.Key)
        .ToDictionary(g => g.Key, g => { var icon = Geometry.Parse(g.First().Icon); icon.Freeze(); return icon; });

    private bool showingTool;
    internal string OpenTool { get; private set; } = "";
    internal string OpenToolCategory { get; private set; } = "Overview";
    internal bool ToolsHomeShown => OpenTool == "Overview";

    // The category pill bar: Overview first, then Apps, Storage, Performance, Registry, Repair, History.
    private readonly List<TweaksTab> toolRail =
    [
        new("Overview", "Overview") { RailIcon = OverviewIcon, Hint = "A few things worth a look right now", CountIsWaiting = false },
        .. CategoryCatalog.Select(c => new TweaksTab(c.Key, c.Title) { RailIcon = ToolIcons[c.Key], Hint = c.Line, CountIsWaiting = false }),
    ];
    private readonly Dictionary<string, List<TweaksTab>> toolSubTabsByCategory = CategoryCatalog.ToDictionary(
        c => c.Key,
        c => ToolCatalog.Where(t => t.Category == c.Key)
            .Select(t => new TweaksTab(t.Key, t.Title) { IconGeometry = ToolIcons[t.Key], Hint = t.Line, CountIsWaiting = false })
            .ToList());
    private readonly Dictionary<string, string> lastSubTabByCategory = new();

    internal IReadOnlyList<TweaksTab> ToolRail => toolRail;
    internal IReadOnlyList<TweaksTab> ToolSubTabsShown => ToolSubTabs.ItemsSource as IReadOnlyList<TweaksTab> ?? [];
    internal IReadOnlyList<Suggestion> ToolSuggestions => ToolsSuggestions.ItemsSource as IReadOnlyList<Suggestion> ?? [];

    internal void ShowToolsHome() => ShowTool("Overview", remember: false);

    private static string CategoryOf(string toolKey) =>
        ToolCatalog.FirstOrDefault(t => t.Key == toolKey)?.Category ?? "Apps";

    private string DefaultToolForCategory(string categoryKey)
    {
        if (lastSubTabByCategory.TryGetValue(categoryKey, out var last) && ToolCatalog.Any(t => t.Key == last && t.Category == categoryKey))
            return last;
        return ToolCatalog.FirstOrDefault(t => t.Category == categoryKey)?.Key ?? "Programs";
    }

    // Owner's pick B + Option B status strip (November 25, 2026): updates the 3-column Overview status strip (Software updates | Drive health | Installed apps)
    // and at most three suggested starting points from what the tools already know (nothing is read to fill it).
    private void RefreshToolSuggestions()
    {
        if (prefs.AppUpdatesCount is int uCount)
        {
            ToolsOverviewUpdatesValue.Text = $"{uCount:N0}";
            ToolsOverviewUpdatesValue.SetResourceReference(TextBlock.ForegroundProperty, uCount > 0 ? "TealTextBrush" : "GoodBrush");
            ToolsOverviewUpdatesNote.Text = uCount == 0 ? "Up to date" : uCount == 1 ? "1 update ready" : $"{uCount:N0} updates ready";
        }
        else
        {
            ToolsOverviewUpdatesValue.Text = "—";
            ToolsOverviewUpdatesValue.SetResourceReference(TextBlock.ForegroundProperty, "HeadingBrush");
            ToolsOverviewUpdatesNote.Text = "Not checked yet";
        }

        if (prefs.DiskHealth is string dHealth)
        {
            bool healthy = dHealth.Equals("good", StringComparison.OrdinalIgnoreCase);
            ToolsOverviewDiskValue.Text = healthy ? "Good" : "Check";
            ToolsOverviewDiskValue.SetResourceReference(TextBlock.ForegroundProperty, healthy ? "GoodBrush" : "MeterWarnBrush");
            ToolsOverviewDiskNote.Text = healthy ? "Healthy on last check" : "Worth a look";
        }
        else
        {
            ToolsOverviewDiskValue.Text = "—";
            ToolsOverviewDiskValue.SetResourceReference(TextBlock.ForegroundProperty, "HeadingBrush");
            ToolsOverviewDiskNote.Text = "Not checked yet";
        }

        if (programRows.Count > 0)
        {
            ToolsOverviewAppsValue.Text = $"{programRows.Count:N0}";
            ToolsOverviewAppsNote.Text = StoreAppRows.Count > 0 ? $"Plus {StoreAppRows.Count:N0} Store apps" : "Desktop programs";
        }
        else
        {
            ToolsOverviewAppsValue.Text = "—";
            ToolsOverviewAppsNote.Text = "Open Programs to read";
        }

        var found = new List<Suggestion>();
        void Add(string key, string title, string line, string action = "Open") => found.Add(new(key, ToolIcons[key], title, line, action, () => { ShowTool(key); Motion.Reveal(ToolFocusCard); }));
        if (prefs.AppUpdatesCount is int updates && updates > 0) Add("Updates", $"{updates} update{(updates == 1 ? " is" : "s are")} ready", "Newer versions of your programs and drivers, from your last check");
        if (prefs.DiskHealth is string health && !health.Equals("good", StringComparison.OrdinalIgnoreCase)) Add("Disk", "Your disk health is worth a look", "Health in plain words and a read-only file system check");
        if (prefs.AppUpdatesCount is null) Add("Updates", "See if your programs have newer versions", "Programs and drivers, looked up only when you open it");
        if (prefs.DiskHealth is null) Add("Disk", "Your disk hasn't been checked yet", "Health first, then a read-only check of each drive");
        Add("Programs", "Remove a program cleanly", "Its own uninstaller first, then what it left behind, backed up");
        Add("SpaceMap", "See what takes up space", "Fast read-only folder size map for any drive");
        Add("SystemHealth", "Check Windows system files", "Read-only DISM and SFC check without changing anything");
        ShowSuggestions(ToolsSuggestions, found.Take(3).ToList());
    }

    private Expander ToolSection(string key) => (Expander)FindName("Tools" + key + "Section");
    private static string ToolKey(Expander section) => section.Name.Length > 12 ? section.Name[5..^7] : "";

    // Shows one tool in the focus card: maps category keys or tool keys to their parent category pill + sub-tab.
    internal void ShowTool(string key, bool remember = true)
    {
        bool overview = key == "Overview";
        if (!overview)
        {
            if (CategoryCatalog.Any(c => c.Key == key) && !ToolCatalog.Any(t => t.Key == key))
                key = DefaultToolForCategory(key);
            else if (!ToolCatalog.Any(t => t.Key == key))
                key = "Programs";
        }

        string category = overview ? "Overview" : CategoryOf(key);
        showingTool = true;
        try
        {
            foreach (var tool in ToolCatalog)
                ToolSection(tool.Key).Visibility = tool.Key == key ? Visibility.Visible : Visibility.Collapsed;
            if (!overview && !ToolSection(key).IsExpanded)
                ToolSection(key).IsExpanded = true;   // opening is what reads a tool's data (lazily)
        }
        finally { showingTool = false; }

        bool newCategory = OpenToolCategory != category;
        OpenTool = key;
        OpenToolCategory = category;
        if (!overview) lastSubTabByCategory[category] = key;

        // The second level under the open category (Round 3, the Follow bar): its tools, or on the Overview one plain line (the suggestions are on the page, said once). The category's line is its tab's tooltip;
        // each tool's own plain line heads its card.
        ToolsOverview.Visibility = overview ? Visibility.Visible : Visibility.Collapsed;
        if (!overview && toolSubTabsByCategory.TryGetValue(category, out var subs))
        {
            foreach (var sub in subs) sub.Open = sub.Key == key;
            ToolSubTabs.ItemsSource = subs;
        }
        ToolSubTrack.Visibility = overview ? Visibility.Collapsed : Visibility.Visible;   // the small capsule goes with its tools
        ToolsTrayLine.Visibility = overview ? Visibility.Visible : Visibility.Collapsed;

        if (overview) RefreshToolSuggestions();
        RefreshToolTiles();
        if (newCategory && IsLoaded) Motion.Reveal(ToolsSubRow);   // the bar stays; the new row of tools fades in as it slides under its tab
        ToolsScroll.ScrollToTop();
        if (remember && !overview && prefs.LastTool != key) { prefs.LastTool = key; SavePreferences(); }
    }

    private void ToolSubTab_Select(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not TweaksTab tab) return;
        ShowTool(tab.Key);
        Motion.Reveal(ToolsSectionsPanel);
    }

    // Code (and the tests) may still open a tool by its Expander: that shows it in the card too.
    private void ToolSection_Expanded(object sender, RoutedEventArgs e)
    {
        if (showingTool || e.OriginalSource is not Expander section || !ReferenceEquals(section.Parent, ToolsSectionsPanel)) return;
        ShowTool(ToolKey(section));
    }

    // Updates the category pill bar's open state and hints.
    private void RefreshToolTiles()
    {
        ToolTiles.ItemsSource ??= toolRail;
        foreach (var entry in toolRail)
        {
            entry.Open = entry.Key == OpenToolCategory;
        }
    }

    // ----- Programs: the sort switch (owner's pick: largest first, with a switch to name or date installed) -----

    private string programsSort = "size";
    internal string ProgramsSort => programsSort;

    private void ProgramsSort_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string sort || sort == programsSort) return;
        programsSort = sort;
        ShowProgramsSort();
        if (programRows.Count > 0) ApplyProgramsView();
    }

    private void ShowProgramsSort()
    {
        var buttons = new[] { SortBySizeButton, SortByNameButton, SortByDateButton, SortByUsedButton };
        foreach (var button in buttons)
            button.SetResourceReference(ForegroundProperty, (string)button.Tag == programsSort ? "TealTextBrush" : "MutedBrush");
        foreach (var button in buttons) if ((string)button.Tag != programsSort) SegmentPanel.SetIsSelected(button, false);
        foreach (var button in buttons) if ((string)button.Tag == programsSort) SegmentPanel.SetIsSelected(button, true);
    }

    private IEnumerable<ProgramRow> SortPrograms(IEnumerable<ProgramRow> rows) => programsSort switch
    {
        "name" => rows.OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase),
        "date" => rows.OrderByDescending(row => row.Program.Installed ?? DateTime.MinValue).ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase),
        // Least recently used first; programs with no record follow (no record does not prove a program is unused), then by name.
        "used" => rows.OrderBy(row => row.LastUsed == null ? 1 : 0).ThenBy(row => row.LastUsed ?? DateTime.MaxValue).ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase),
        _ => rows.OrderByDescending(row => row.Program.Bytes).ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
    };

    // When each program was last started, read on a worker thread once the list is on screen (Windows' UserAssist and, in administrator mode, Prefetch).
    private async void LoadProgramUsage(IReadOnlyList<ProgramRow> rows)
    {
        var programs = rows.Select(row => row.Program).ToList();
        var found = await Task.Run(() =>
        {
            var userAssist = ProgramUsage.UserAssist(); var prefetch = ProgramUsage.Prefetch();
            return programs.Select(program => ProgramUsage.LastUsed(program, userAssist, prefetch, ProgramUsage.ExesIn)).ToList();
        });
        if (!ReferenceEquals(rows, programRows)) return;   // the list was read again meanwhile
        for (int i = 0; i < rows.Count; i++) rows[i].SetLastUsed(found[i]);
        int unused = rows.Count(row => row.UnusedFor(TimeSpan.FromDays(60)));
        if (unused > 0 && !ProgramsSummary.Text.Contains("not used", StringComparison.Ordinal)) ProgramsSummary.Text += $" · {unused} not used in 2 months";
        if (programsSort == "used") ApplyProgramsView();
    }

    // Phase 4G: the one way every list gets its icons. The list shows first; the icons are read on a worker thread through the shared, cached ProgramIcons
    // and each row shows its own as they arrive (a letter tile until then, or when there is none). Nothing polls; it runs once per list.
    internal async void FillIcons<T>(IReadOnlyList<T> rows, Func<T, System.Windows.Media.ImageSource?> read, Action<T, System.Windows.Media.ImageSource> set)
    {
        if (rows.Count == 0) return;
        var list = rows.ToList();
        var icons = await Task.Run(() => list.Select(row => { try { return read(row); } catch (Exception) { return null; } }).ToList());
        for (int i = 0; i < list.Count; i++) if (icons[i] is { } icon) set(list[i], icon);
    }

    // Each program's own icon, read on a worker thread once the list is on screen; the rows show it as it arrives.
    private async void LoadProgramIcons(IReadOnlyList<ProgramRow> rows)
    {
        // Phase 4G: the shared chain (listed icon, main program file, uninstaller, Installer's saved icon, Start menu shortcut); the letter tile stays last.
        var wanted = rows.Where(row => row.Icon == null).ToList();
        if (wanted.Count == 0) return;
        var icons = await Task.Run(() => wanted.Select(row => ProgramIcons.ForProgram(row.Program)).ToList());
        for (int i = 0; i < wanted.Count; i++) if (icons[i] != null) wanted[i].Icon = icons[i];
    }
}
