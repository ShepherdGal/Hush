using System.IO;
using System.Text.RegularExpressions;
using Hush;

// Locks the performance and smoothness rules of the design rules (0.9 audit). Source files are scanned as text, so a new agent cannot add a window-wide effect,
// a bitmap cache, an endless animation, a timer or a blocking wait in the UI without this suite failing and pointing at the rule. When a rule must change,
// change the design rules and the allow-list here in the same commit, after measuring with `Hush.Tests.exe --ui-perf` (scripts/Perf.ps1).
internal static class PerformanceRuleChecks
{
    private static string Relative(string source, string path) => Path.GetRelativePath(source, path).Replace('\\', '/');

    internal static void Run(Action<bool, string> check)
    {
        string testsDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
        string source = Path.GetFullPath(Path.Combine(testsDirectory, "..", "..", "src", "Hush"));
        var files = Directory.EnumerateFiles(source, "*.*", SearchOption.AllDirectories)
            .Where(path => (path.EndsWith(".cs") || path.EndsWith(".xaml")) && !path.Contains(@"\obj\") && !path.Contains(@"\bin\")).ToList();
        string Text(string path) => File.ReadAllText(path);
        // Files (relative to src/Hush) in which a pattern may appear; everything else in the source must not contain it.
        List<string> Where(Regex pattern) => files.Where(path => pattern.IsMatch(Text(path))).Select(path => Relative(source, path)).Order().ToList();
        bool Only(Regex pattern, params string[] allowed) => Where(pattern).All(path => allowed.Contains(path));
        check(files.Count > 40, "The performance rules scan the real source files");

        // 1. No bitmap caching or legacy bitmap effects (a cached fade drew pages at a lower resolution and blurred the text; measured: no gain).
        check(Only(new Regex(@"BitmapCache|CacheMode\b|BitmapEffect\b")), "Rule: no BitmapCache, CacheMode or BitmapEffect anywhere (pages must stay sharp in every frame)");
        // 2. Effects: the popup blur is the one window-wide effect, and it is off by default (it cost 80% of a core on software rendering).
        check(Only(new Regex(@"<BlurEffect|new BlurEffect"), "MainWindow.xaml") && !MainWindow.BackdropBlurEnabled,
            "Rule: no window-wide blur: the only BlurEffect is the popup backdrop one and it is OFF by default (a darker scrim separates popups instead)");
        check(Only(new Regex(@"<DropShadowEffect|new DropShadowEffect"), "MainWindow.xaml", "UI/Motion.cs", "UI/HelpMark.cs"),
            "Rule: a DropShadowEffect exists only in the shared glow (Motion), the lazily built help bubble, the Actions menu and the gauge glow");
        // 3. Looping animations only in the two scan cues (they run only while visible).
        check(Only(new Regex(@"RepeatBehavior.Forever|RepeatBehavior=""Forever"""), "UI/ScanActivity.cs", "UI/ScanRadar.cs", "UI/WaitSteps.cs"), "Rule: endless animations exist only in the two scan cues and the shared waiting arc (WaitSteps), each only while visible");
        // 3b. The monitor's own refresh rate (owner, November 20, 2026, replacing "60 fps native"): the ONE frame-rate setting is UI/RefreshRate.cs, which raises
        //     WPF's 60 fps default to the fastest attached display's rate; nothing else sets or caps a frame rate. The two scan cues stay cheap to draw
        //     (transforms and opacity of pre-built shapes only: no opacity mask, no clip, no effect) with no effect on any ancestor.
        check(Only(new Regex(@"DesiredFrameRate|FrameInterval"), "UI/RefreshRate.cs") && Text(Path.Combine(source, "App.xaml.cs")).Contains("RefreshRate.Apply()"),
            "Rule: animations run at the monitor's own refresh rate, set in one place (RefreshRate) at start; nothing else sets or caps a frame rate");
        check(RefreshRate.Clamp(165) == 165 && RefreshRate.Clamp(144) == 144 && RefreshRate.Clamp(59) == 60 && RefreshRate.Clamp(119) == 120 && RefreshRate.Clamp(143) == 144
            && RefreshRate.Clamp(164) == 165 && RefreshRate.Clamp(239) == 240 && RefreshRate.Clamp(50) == 50 && RefreshRate.Clamp(1) == RefreshRate.Fallback && RefreshRate.Clamp(0) == RefreshRate.Fallback && RefreshRate.Fastest() is 0 or >= 24,
            $"The refresh rate is read from the displays (this PC: {RefreshRate.Fastest()} Hz), a rate one below a round one (59, 119, 143, 164, 239) counts as that one, and an unusable answer falls back to 60");
        check(new[] { "UI/ScanActivity.cs", "UI/ScanRadar.cs" }.All(file => !new Regex(@"OpacityMask|\.Clip\b|Clip =|Effect").IsMatch(Text(Path.Combine(source, file)))),
            "Rule: the scan cues (dust, radar) use no opacity mask, clip or effect: one transform or opacity animation per moving element");
        check(Text(Path.Combine(source, "MainWindow.xaml")).Contains(@"x:Name=""GlowUnderlay"" Width=""250"""),
            "Rule: the gauge button's glow sits on a disc behind the gauge (GlowUnderlay), never on the button, so animation inside the gauge never re-renders through a blur");
        // 4. Timers and per-frame hooks.
        check(Only(new Regex(@"DispatcherTimer"), "MainWindow.xaml.cs", "SmartBoost/MainWindow.SmartBoost.cs", "SmartBoost/MainWindow.BoostChip.cs"), "Rule: DispatcherTimer only in the scan status line, the Smart Boost timers and the Boost chip's 5-second timer (owner-approved, runs only while Hush is in front; no other polling)");
        check(Only(new Regex(@"CompositionTarget\.Rendering"), "UI/SmoothScroll.cs"), "Rule: a per-frame hook (CompositionTarget.Rendering) only in smooth scrolling, and only while a glide runs");
        // 5. One scrolling implementation.
        check(Only(new Regex(@"PreviewMouseWheel|MouseWheel\b"), "UI/SmoothScroll.cs", "MainWindow.xaml", "MainWindow.xaml.cs"), "Rule: mouse-wheel handling lives in SmoothScroll (no per-screen wheel code)");
        // 6. Transparent windows: the main and setup windows, the two popups. Anything else is a new layered window (each costs a full copy per frame).
        check(Only(new Regex(@"AllowsTransparency"), "MainWindow.xaml", "Setup/SetupWindow.xaml", "UI/HelpMark.cs", "UI/WindowGlass.cs"), "Rule: AllowsTransparency only on the app windows and the two popups (each layered window costs a copy of its pixels per frame)");
        // 7. Nothing on the UI path may block: sleeps and waits belong to code that already runs on a worker (the engine, Windows tools), never in window code. Phase 8: the driver search waits for its side-by-side searches on its own worker thread (RunAlone).
        check(Only(new Regex(@"Thread\.Sleep|\.GetAwaiter\(\)\.GetResult\(\)|\.Wait\("), "Cleaning/CleanupEngine.cs", "Cleaning/SystemTools.cs", "SmartBoost/MemoryBooster.cs", "SmartBoost/ProcessManager.cs", "Admin/AdminMode.cs", "WindowsSettings/ServiceTuning.cs", "WindowsSettings/WindowsUpdateSwitch.cs", "Native/ToolRunner.cs", "Tools/DriverUpdates.cs"),
            "Rule: no Thread.Sleep or blocking wait in window code (only the engine and Windows-tool classes, which run on a worker)");
        // 8. The popup/help marks are built when first shown, never per row.
        check(Text(Path.Combine(source, "UI", "HelpMark.cs")).Contains("EnsurePopup()") && !new Regex(@"private readonly Popup popup = new").IsMatch(Text(Path.Combine(source, "UI", "HelpMark.cs"))),
            "Rule: a help mark builds its popup and shadow only when first shown (a Settings page has over a hundred of them)");
        // 9. The run-time settings that keep Hush light.
        string project = Text(Path.Combine(source, "Hush.csproj"));
        check(project.Contains("<TieredPGO>false</TieredPGO>") && project.Contains("<ConcurrentGarbageCollection>false</ConcurrentGarbageCollection>"), "Rule: TieredPGO and the background GC stay off (they cost about a core while a page first opens)");
        // 9b. The window look (the design rules): Glass on Windows 11 in the real app, Layered before it and in every test process, flags override.
        string[] none = [];
        check(WindowGlass.Choose(none, 26200, realApp: true) == WindowLook.Glass && WindowGlass.Choose(none, 22000, true) == WindowLook.Glass
            && WindowGlass.Choose(none, 19045, true) == WindowLook.Layered && WindowGlass.Choose(none, 26200, realApp: false) == WindowLook.Layered,
            "Window look: the real app on Windows 11 gets the Glass window by default, Windows 10 and every test process keep the Layered one");
        check(WindowGlass.Choose(["--layered"], 26200, true) == WindowLook.Layered && WindowGlass.Choose(["--LAYERED", "--glass"], 26200, true) == WindowLook.Layered
            && WindowGlass.Choose(["--glass"], 19045, true) == WindowLook.Glass && WindowGlass.Choose(["--mica"], 26200, true) == WindowLook.Glass,
            "Window look: --layered always wins, --glass forces Glass, and an unknown flag (the parked --mica) changes nothing");
        // 10. Modal popups use the shared dark scrim (Evening #9E060B14).
        string app = Text(Path.Combine(source, "App.xaml"));
        check(Regex.IsMatch(app, @"ModalShadeBrush"" Color=""#[A-F0-9]{2}060B14"""), "Rule: popups sit on the shared ModalShadeBrush scrim");
        // 11. Phase 4A (owner, December 4, 2026): anything that takes time shows eased motion, and anything that can be stopped has a Cancel. Every async method
        // of a window must be listed in UI/LongActions.cs with its motion and its stop decision; what an entry names must exist and be used.
        var asyncMethod = new Regex(@"async (?:void|Task(?:<[^>]+>)?) (\w+)(?:<[^>]+>)?\(");   // a generic method (FillIcons<T>) counts too
        var windowCode = new Dictionary<string, string>();
        foreach (string path in files.Where(path => path.EndsWith(".cs") && Regex.IsMatch(Text(path), @"partial class MainWindow\b|class SetupWindow\b")))
        {
            string text = Text(path);
            string prefix = Relative(source, path).StartsWith("Setup/SetupWindow", StringComparison.Ordinal) ? "SetupWindow." : "";
            foreach (Match match in asyncMethod.Matches(text)) windowCode[prefix + match.Groups[1].Value] = text;
        }
        var listed = LongActions.All.Select(action => action.Method).ToList();
        check(listed.Distinct().Count() == listed.Count, "Rule (4A): UI/LongActions.cs lists each action once");
        var missing = windowCode.Keys.Where(method => !listed.Contains(method)).Order().ToList();
        var stale = listed.Where(method => !windowCode.ContainsKey(method)).ToList();
        check(windowCode.Count > 100 && missing.Count == 0,
            "Rule (4A): every async action in a window is listed in UI/LongActions.cs with its motion and its stop decision" + (missing.Count > 0 ? ": not listed: " + string.Join(", ", missing) : ""));
        check(stale.Count == 0, "Rule (4A): UI/LongActions.cs lists no action that no longer exists" + (stale.Count > 0 ? ": " + string.Join(", ", stale) : ""));
        string windowsXaml = Text(Path.Combine(source, "MainWindow.xaml")) + Text(Path.Combine(source, "Setup", "SetupWindow.xaml"));
        bool Named(string name) => windowsXaml.Contains($"x:Name=\"{name}\"", StringComparison.Ordinal);
        static bool Element(string value) => Regex.IsMatch(value, "^[A-Z][A-Za-z0-9]+$");
        string[] sharedMotions = ["gauge", "row bar", "update bar", "boost sequence", "result popup", ""];
        string allWindowCode = string.Concat(windowCode.Values.Distinct());   // a must-finish line may be set by a shared helper in another window file
        var problems = new List<string>();
        foreach (var action in LongActions.All)
        {
            string code = windowCode.GetValueOrDefault(action.Method, "");
            if (action.Stop is not StopChoice.Cancel && action.Why.Trim().Length == 0) problems.Add(action.Method + ": no written reason");
            if (action.Stop is StopChoice.Cancel or StopChoice.MustFinish && action.Wait.Length == 0) problems.Add(action.Method + ": no motion");
            if (!Element(action.Wait) && !sharedMotions.Contains(action.Wait)) problems.Add(action.Method + ": unknown motion " + action.Wait);
            if (Element(action.Wait) && !Named(action.Wait)) problems.Add(action.Method + ": " + action.Wait + " is not in the window");
            if (Element(action.Wait) && !code.Contains(action.Wait + ".", StringComparison.Ordinal)) problems.Add(action.Method + ": its file never uses " + action.Wait);
            if (action.Stop == StopChoice.Cancel)
            {
                if (action.Cancel.Length == 0) problems.Add(action.Method + ": marked Cancel but names none");
                else if (action.Cancel == "built-in" && !code.Contains(action.Wait + ".AllowCancel(", StringComparison.Ordinal)) problems.Add(action.Method + ": no AllowCancel on " + action.Wait);
                else if (Element(action.Cancel) && !Named(action.Cancel)) problems.Add(action.Method + ": " + action.Cancel + " is not in the window");
            }
            if (action.Stop == StopChoice.MustFinish && Element(action.Wait) && !allWindowCode.Contains(action.Wait + ".MustFinish(", StringComparison.Ordinal) && !allWindowCode.Contains(action.Wait + ".Show(", StringComparison.Ordinal))
                problems.Add(action.Method + ": must finish but never says why on screen");
        }
        check(problems.Count == 0, "Rule (4A): each long action shows motion and either offers Cancel or says on screen why it must finish" + (problems.Count > 0 ? ": " + string.Join("; ", problems.Take(8)) : ""));
        // No bare "Working…" text: a status line or button that only says what is happening (ending in an ellipsis) while nothing moves. The gauge's own status
        // line (MainWindow.xaml.cs) is the one exception: the gauge cue moves beside it.
        var bare = new Regex(@"(?:Status|Note|Summary|Text|Content)\s*=\s*\$?""(?:Running|Measuring|Searching|Checking|Backing up|Restoring|Removing|Installing|Stopping|Ending|Trimming)[^""]*…""");
        check(Only(bare, "MainWindow.xaml.cs", "UI/WaitSteps.cs"), "Rule (4A): no bare \"Working…\" status texts outside the gauge's own status line (use the shared WaitSteps)");

    }
}
