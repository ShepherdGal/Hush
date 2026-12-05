using System.IO;
using System.Windows;
using System.Windows.Controls;
using Hush;

// Phase D: Context Menu cleaner (Tools > Registry > Context Menu), HAGS/MPO/Game Mode tweaks,
// and Startup boot impact summary. Fakes only in UI tests; never touches real HKLM/HKCU or Event Log.
internal static class PhaseDChecks
{
    internal sealed class FakeContextMenu : IContextMenuSystem
    {
        public bool Admin = true;
        public List<string> Calls = [];
        public List<ContextMenuEntry> Entries =
        [
            new("HKCU:DeadVerb", "Current User", "Folders", @"Software\Classes\Directory\shell\DeadVerb", false, "DeadVerb", "Open in OldEditor", @"C:\Missing\oldeditor.exe", @"C:\Missing\oldeditor.exe", true),
            new("HKCU:CustomVerb", "Current User", "All Files", @"Software\Classes\*\shell\CustomVerb", false, "CustomVerb", "Inspect File", @"C:\Tools\inspector.exe", @"C:\Tools\inspector.exe", false),
        ];
        public bool IsAdministrator => Admin;
        public Task<IReadOnlyList<ContextMenuEntry>> ScanAsync(CancellationToken token)
        {
            Calls.Add("scan");
            return Task.FromResult<IReadOnlyList<ContextMenuEntry>>(Entries.ToList());
        }
        public Task<ContextMenuRemoveResult> RemoveAsync(IReadOnlyList<ContextMenuEntry> selected, string backupFolder, CancellationToken token)
        {
            Calls.Add("remove:" + selected.Count);
            Entries.RemoveAll(e => selected.Any(s => s.Id == e.Id));
            return Task.FromResult(new ContextMenuRemoveResult(selected.Count, 0, Path.Combine(backupFolder, "context-menu-test.reg"), $"Removed {selected.Count} context menu entry (backup saved)."));
        }
        public Task<(bool Ok, string Message)> UndoAsync(string backupFile, CancellationToken token)
        {
            Calls.Add("undo");
            return Task.FromResult((true, "Restored removed context menu entries from backup."));
        }
    }

    internal sealed class FakeStartupImpact : IStartupImpactSystem
    {
        public BootTimingSnapshot ReadLastBoot() => RealStartupImpactSystem.FromMilliseconds(14_200);
    }

    internal static void RunEngine(Action<bool, string> check)
    {
        // Verify HAGS, MPO, and Game Mode exist in WindowsTweaks.Catalog with exact registry targets.
        var hags = WindowsTweaks.Catalog.FirstOrDefault(t => t.Id == "gpu-scheduling");
        var mpo = WindowsTweaks.Catalog.FirstOrDefault(t => t.Id == "disable-mpo");
        var game = WindowsTweaks.Catalog.FirstOrDefault(t => t.Id == "game-mode");
        check(hags != null && hags.NeedsAdministrator && hags.Values.Any(v => v.Name == "HwSchMode" && Equals(v.On, 2)),
            "WindowsTweaks.Catalog includes HAGS (HwSchMode = 2, requires admin)");
        check(mpo != null && mpo.NeedsAdministrator && mpo.Values.Any(v => v.Name == "OverlayTestMode" && Equals(v.On, 5)),
            "WindowsTweaks.Catalog includes Disable MPO (OverlayTestMode = 5, requires admin)");
        check(game != null && !game.NeedsAdministrator && game.Values.Any(v => v.Name == "AutoGameModeEnabled" && Equals(v.On, 1)),
            "WindowsTweaks.Catalog includes Windows Game Mode (AutoGameModeEnabled = 1)");
        check(ContextMenuScanner.ExtractExecutable("\"C:\\Program Files\\Tool\\app.exe\" \"%1\"") == @"C:\Program Files\Tool\app.exe",
            "ContextMenuScanner extracts quoted executable paths accurately");

        // Remove + Undo on a throw-away fixture key: every value type (text, expandable text, binary, number) comes back exactly.
        string fixtureKey = @"Software\Hush.TestFixtures\" + Guid.NewGuid().ToString("N");
        string backups = Path.Combine(Path.GetTempPath(), "hush-cm-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var verb = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(fixtureKey + @"\Software\Classes\*\shell\HushTestVerb"))
            {
                verb.SetValue("MUIVerb", "Hush test");
                verb.SetValue("Icon", @"%SystemRoot%\hush.ico", Microsoft.Win32.RegistryValueKind.ExpandString);
                verb.SetValue("Blob", new byte[] { 1, 2, 3 }, Microsoft.Win32.RegistryValueKind.Binary);
                verb.SetValue("Order", 7, Microsoft.Win32.RegistryValueKind.DWord);
                using var command = verb.CreateSubKey("command");
                command.SetValue("", "\"C:\\Gone\\tool.exe\" \"%1\"");
            }
            using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(fixtureKey)!;
            var found = ContextMenuScanner.Scan(root, "", root, "", false, CancellationToken.None);
            var entry = found.SingleOrDefault(e => e.VerbName == "HushTestVerb");
            check(entry != null && entry.TargetMissing, "The context menu scan finds a fixture verb whose program is gone");
            var removed = ContextMenuScanner.Remove(root, "", root, "", [entry!], backups, false, CancellationToken.None);
            bool gone = root.OpenSubKey(@"Software\Classes\*\shell\HushTestVerb") == null;
            var (restored, _) = ContextMenuScanner.Restore(removed.BackupFile ?? "");
            using var back = root.OpenSubKey(@"Software\Classes\*\shell\HushTestVerb");
            check(removed.Removed == 1 && gone && restored && back != null
                && back.GetValueKind("Icon") == Microsoft.Win32.RegistryValueKind.ExpandString
                && (back.GetValue("Icon", null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) as string) == @"%SystemRoot%\hush.ico"
                && back.GetValue("Blob") is byte[] { Length: 3 } && Equals(back.GetValue("Order"), 7)
                && back.OpenSubKey("command")?.GetValue("") as string == "\"C:\\Gone\\tool.exe\" \"%1\"",
                "Removing a context menu entry backs it up with every value type and Undo restores it exactly");
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(fixtureKey, throwOnMissingSubKey: false);
            try { Directory.Delete(backups, recursive: true); } catch (IOException) { }
        }
    }

    internal static void RunUi(CleanupEngine engine, string fixture, Action<bool, string> check)
    {
        string folder = Path.Combine(fixture, "phase-d-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var fakeMenu = new FakeContextMenu();
        var oldMenu = MainWindow.ContextMenuFactory;
        var oldImpact = MainWindow.StartupImpactFactory;
        MainWindow.ContextMenuFactory = () => fakeMenu;
        MainWindow.StartupImpactFactory = () => new FakeStartupImpact();
        var window = new MainWindow(engine, preferencesPath: Path.Combine(folder, "preferences.json")) { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            var root = (FrameworkElement)window.Content;
            T Find<T>(string name) where T : class => (T)window.FindName(name);
            void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

            // D1. Context Menu
            Click("ToolsButton");
            UiLayoutChecks.PumpUntil(() => !window.IsPageTransitioning);
            window.ShowTool("ContextMenu");
            UiLayoutChecks.PumpUntil(() => window.ContextMenuRows.Count == 2);
            check(window.OpenToolCategory == "Registry" && window.ContextMenuRows[0].Checked && !window.ContextMenuRows[1].Checked
                && Find<Button>("ContextMenuRemoveButton").IsEnabled,
                "Context Menu selects Registry category, auto-ticks missing-target entries, and enables Remove Selected");

            if (Environment.GetEnvironmentVariable("HUSH_PREVIEW_DIRECTORY") is string shots)
            {
                Find<FrameworkElement>("ToolFocusCard").BeginAnimation(UIElement.OpacityProperty, null);
                UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(shots, "tools-contextmenu-dark.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500); UiLayoutChecks.Layout(root, new Size(920, 820));
                UiLayoutChecks.Save(root, new Size(920, 820), Path.Combine(shots, "tools-contextmenu-light.png"));
                window.ToggleTheme(); UiLayoutChecks.Wait(500);
            }

            Click("ContextMenuRemoveButton");
            UiLayoutChecks.PumpUntil(() => Find<FrameworkElement>("ConsentOverlay").Visibility == Visibility.Visible);
            UiLayoutChecks.Wait(340);
            Click("ConsentConfirmButton");
            UiLayoutChecks.PumpUntil(() => fakeMenu.Calls.Contains("remove:1") && Find<Button>("ContextMenuUndoButton").Visibility == Visibility.Visible);
            check(Find<TextBlock>("ContextMenuStatus").Text.Contains("Removed 1"), "Removing context menu entry exports backup and shows Undo Last Remove");

            // D3. Startup Boot Impact
            window.OpenTweaksPage("Startup");
            UiLayoutChecks.PumpUntil(() => Find<Border>("StartupBootSummaryBar").Visibility == Visibility.Visible);
            check(Find<TextBlock>("StartupBootText").Text == $"Last Windows boot: {14.2.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture)} s"
                && window.FindName("StartupBootImpactBadge") == null,
                "Tweaks → Startup shows Windows' own last boot time (14,200 ms reads 14.2 s) and no guessed impact labels");
        }
        finally
        {
            window.Close();
            MainWindow.ContextMenuFactory = oldMenu;
            MainWindow.StartupImpactFactory = oldImpact;
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }
}
