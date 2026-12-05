using System.Windows;
using System.Windows.Controls;

namespace Hush;

// Phase 4B (owner, December 5, 2026): every Tools section, tool, Tweaks tab and Settings section has ONE plain sentence under its title, at most
// 14 everyday words, always visible; the long text stays in the "?". The lines live in the catalogs (ToolCatalog and CategoryCatalog in
// MainWindow.ToolsPage.cs, TweaksTabLines and SettingsSectionLines here) and reach the screen through PlainLine.Key, so one check
// (`PlainLineChecks` in the tests) fails when a tool has none, a line is too long, or a title shows none.
public partial class MainWindow
{
    internal const int PlainLineMaxWords = 14;

    internal static readonly IReadOnlyDictionary<string, string> TweaksTabLines = new Dictionary<string, string>
    {
        ["Overview"] = "A few things worth a look right now.",
        ["Privacy"] = "Stop Windows sending data about how you use your PC.",
        ["Tweaks"] = "Quieter menus and taskbar, with fewer ads and tips in Windows.",
        ["Services"] = "Turn off background parts of Windows most home PCs never use.",
        ["Tasks"] = "Turn off scheduled jobs that send data or look for updates.",
        ["Startup"] = "Choose what starts with Windows when you sign in.",
    };

    internal static readonly IReadOnlyDictionary<string, string> SettingsSectionLines = new Dictionary<string, string>
    {
        ["Appearance"] = "Change the size of everything in Hush, and its main color.",
        ["Administrator"] = "Run Hush as administrator, keep it in the tray, or start it with Windows.",
        ["SmartBoost"] = "Watch for junk while Hush is open, and clean safe files by itself.",
        ["BrowserData"] = "Clean browser history or cookies. Passwords and bookmarks are never touched.",
        ["CleaningRules"] = "Choose what Hush never cleans, and add folders of your own.",
        ["OpenApps"] = "Apps running right now, and helpers that closed apps left behind.",
        ["About"] = "Your version, updates, the terms of use, and how to support Hush.",
    };

    // Every plain line Hush has, by its key: "Tool:<key>", "Category:<key>", "Tweaks:<key>", "Settings:<key>".
    internal static IEnumerable<(string Key, string Line)> AllPlainLines() =>
        ToolCatalog.Select(t => ("Tool:" + t.Key, t.Line))
            .Concat(CategoryCatalog.Select(c => ("Category:" + c.Key, c.Line)))
            .Concat(TweaksTabLines.Select(p => ("Tweaks:" + p.Key, p.Value)))
            .Concat(SettingsSectionLines.Select(p => ("Settings:" + p.Key, p.Value)));

    internal static string PlainLineOf(string key) => AllPlainLines().FirstOrDefault(p => p.Key == key).Line ?? "";

    internal static int WordCount(string line) => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
}

// Shows a catalog's plain line in a TextBlock: <TextBlock Style="{StaticResource PlainLine}" local:PlainLine.Key="Tool:Disk"/>.
public static class PlainLine
{
    public static readonly DependencyProperty KeyProperty = DependencyProperty.RegisterAttached("Key", typeof(string), typeof(PlainLine),
        new PropertyMetadata("", (d, e) => { if (d is TextBlock text) text.Text = MainWindow.PlainLineOf((string)e.NewValue); }));

    public static string GetKey(DependencyObject element) => (string)element.GetValue(KeyProperty);
    public static void SetKey(DependencyObject element, string value) => element.SetValue(KeyProperty, value);
}
