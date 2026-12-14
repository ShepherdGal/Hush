using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Hush;

// `Hush.Tests.exe --ui-perf`: shows a real Hush window for about half a minute (not activated, not in the taskbar) and measures what it costs:
// CPU share while idle on Home and in Settings, frame times while cards expand and collapse and while a popup opens and closes, and memory.
// Read-only: it uses a synthetic fixture folder, a fake update client and never cleans anything. Run it before and after touching animation or layout.
internal static partial class UiPerf
{
    private sealed class QuietClient : IUpdateClient
    {
        public Task<AppRelease?> CheckAsync(CancellationToken cancellation) => Task.FromResult<AppRelease?>(null);
        public Task<string> DownloadAsync(AppRelease release, IProgress<double>? progress, CancellationToken cancellation, string? stagingRoot = null) => throw new InvalidDataException("no downloads in a perf run");
        public void Dispose() { }
    }

    // Preferences with the terms accepted and the administrator question answered, so no first-run popup (which blurs the app) is open while measuring.
    private static string AcceptedPreferences(string fixture)
    {
        string path = Path.Combine(fixture, "preferences.json");
        new Preferences { TermsAccepted = Terms.Version, RunAsAdmin = false }.Save(path);
        return path;
    }

    // `--ui-perf --weak` (Phase 3, December 4, 2026): the same run as a stand-in for the target PC (an Intel i3 with 8 GB and integrated graphics), and the number
    // that counts: 2 logical processors by affinity, software rendering and no profile-guided tiering (the product's setting; it can only be set before the
    // runtime starts, so this starts a second copy of the tests with it). Real i3 cores are slower still, so read the numbers as a lower bound.
    internal static int RunWeak()
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true };
        start.ArgumentList.Add("--ui-perf");
        start.Environment["HUSH_PERF_CORES"] = "2";
        start.Environment["HUSH_PERF_SW"] = "1";
        start.Environment["DOTNET_TieredPGO"] = "0";
        Console.WriteLine("WEAK PC: 2 logical processors, software rendering, no profile-guided tiering");
        using var child = Process.Start(start)!;
        for (string? line; (line = child.StandardOutput.ReadLine()) != null;) Console.WriteLine(line);
        child.WaitForExit();
        return child.ExitCode;
    }

    // How many logical processors this process may use (HUSH_PERF_CORES limits it by affinity; Environment.ProcessorCount is read once at start).
    private static int UsableProcessors()
    {
        using var me = Process.GetCurrentProcess();
        return Math.Max(1, System.Numerics.BitOperations.PopCount((ulong)(long)me.ProcessorAffinity));
    }
    private static int processors = Environment.ProcessorCount;

    internal static int Run()
    {
        int code = 0;
        var thread = new Thread(() => { try { code = RunOnWindowThread(); } catch (Exception error) { Console.Error.WriteLine(error); code = 1; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
        return code;
    }

    private static string Memory()
    {
        using var me = Process.GetCurrentProcess();
        me.Refresh();
        return $"working set {me.WorkingSet64 / 1048576.0:N0} MB, private {me.PrivateMemorySize64 / 1048576.0:N0} MB, managed heap {GC.GetTotalMemory(false) / 1048576.0:N1} MB";
    }

    // Pumps the window's messages for a fixed time (UiLayoutChecks.Wait gives up after five seconds, which is too short for idle readings).
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    private static int uiThreadId;
    private static Dictionary<int, TimeSpan> ThreadTimes(Process me)
    {
        var result = new Dictionary<int, TimeSpan>();
        me.Refresh();
        foreach (ProcessThread thread in me.Threads) { try { result[thread.Id] = thread.TotalProcessorTime; } catch { } }
        return result;
    }

    // Which controls carry the effects (the button whose template holds them, or the element itself), shown visible ones only: where a scrolled frame pays.
    private static string EffectHosts(DependencyObject root)
    {
        var hosts = new List<string>();
        void Walk(DependencyObject node)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            {
                var child = VisualTreeHelper.GetChild(node, i);
                if (child is FrameworkElement { Effect: not null, IsVisible: true } lit)
                {
                    var owner = lit.TemplatedParent as FrameworkElement ?? lit;
                    hosts.Add(owner.Name.Length > 0 ? owner.Name : owner.GetType().Name + (owner is ContentControl { Content: string text } ? "(" + text + ")" : ""));
                }
                Walk(child);
            }
        }
        Walk(root);
        return string.Join(", ", hosts.GroupBy(name => name).Select(group => group.Count() > 1 ? group.Key + " x" + group.Count() : group.Key));
    }
    private static int CountEffects(DependencyObject parent)
    {
        int count = 0;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is UIElement { Effect: not null } lit)
            {
                count++;
                if (Environment.GetEnvironmentVariable("HUSH_PERF_EFFECTS") == "1")
                {
                    string where = ""; for (var up = VisualTreeHelper.GetParent(child); up != null && where.Length < 80; up = VisualTreeHelper.GetParent(up)) if (up is FrameworkElement { Name.Length: > 0 } named) where += named.Name + "<";
                    Console.WriteLine($"      effect on {child.GetType().Name} {(child as FrameworkElement)?.Name} ({lit.Effect.GetType().Name}) visible={lit.IsVisible} in {where}");
                }
            }
            count += CountEffects(child);
        }
        return count;
    }

    private static readonly Stopwatch pumped = new();
    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => frame.Continue = false;
        bool outer = !pumped.IsRunning;
        if (outer) pumped.Start();
        timer.Start(); try { Dispatcher.PushFrame(frame); } finally { timer.Stop(); if (outer) pumped.Stop(); }
    }
    private static void PumpUntil(Func<bool> done, int limitMilliseconds)
    {
        var clock = Stopwatch.StartNew();
        while (!done() && clock.ElapsedMilliseconds < limitMilliseconds) Pump(30);
    }

    // Listening to CompositionTarget.Rendering itself keeps WPF drawing 60 frames a second, so idle readings are taken WITHOUT it (frames = false).
    // Phase 7 (December 14, 2026): a frame is counted from the last frame drawn BEFORE the action (the listener runs for a moment first), so the time a click
    // itself holds the window thread is part of the first frame, as the person sees it. Before, a freeze inside the click was invisible to this number.
    // The second line says what held the window thread: the action's own code, the longest single piece of window-thread work, layout-and-draw passes,
    // first-time compiling on the window thread, and memory collections (each one stops the window thread: ConcurrentGarbageCollection is off).
    internal static int SlowFrames, MeasuredScenarios;
    internal static double WorstFrame; internal static string WorstScenario = "";
    private static readonly System.Reflection.PropertyInfo? OperationName = typeof(DispatcherOperation).GetProperty("Name", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
    // HUSH_PERF_ONLY=popup,Programs: measure only the actions whose name holds one of these words; the others still happen (so the window ends up in the same
    // state) but are not timed and wait only a moment. For profiling one action without sitting through the whole run.
    private static readonly string[]? only = Environment.GetEnvironmentVariable("HUSH_PERF_ONLY")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static void Measure(string name, Action begin, int milliseconds, bool frames = true)
    {
        if (only is { Length: > 0 } && !only.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)))
        {
            if (frames) { begin(); Pump(Math.Min(milliseconds, 250)); }
            return;
        }
        var intervals = new List<double>();
        var late = new List<string>();
        TimeSpan last = TimeSpan.MinValue;
        var sinceBegin = new Stopwatch();
        void Rendering(object? sender, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            if (now == last) return; // WPF can raise the event twice for one frame
            if (last != TimeSpan.MinValue && sinceBegin.IsRunning)
            {
                double interval = (now - last).TotalMilliseconds;
                intervals.Add(interval);
                if (interval > 33.4) late.Add($"{interval:0} ms at +{sinceBegin.ElapsedMilliseconds}");
            }
            last = now;
        }
        // HUSH_PERF_TRACE=<words>|<go file>: before this action, wait (pumping) until the go file exists, so a profiler can be attached for just this action.
        if (Environment.GetEnvironmentVariable("HUSH_PERF_TRACE") is string trace && trace.Split('|') is [var words, var go] && name.Contains(words, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"TRACE READY {Environment.ProcessId}"); Console.Out.Flush();
            while (!File.Exists(go)) Pump(100);
        }
        if (frames) { CompositionTarget.Rendering += Rendering; Pump(80); }
        using var me = Process.GetCurrentProcess();
        var cpuBefore = me.TotalProcessorTime;
        var threadsBefore = ThreadTimes(me);
        (double Ms, string What) longest = (0, ""); double passes = 0; var opClock = new Stopwatch();
        double layoutDoneAt = 0, longestLayout = 0;
        EventHandler laidOut = (_, _) => layoutDoneAt = opClock.Elapsed.TotalMilliseconds;
        DispatcherHookEventHandler started = (_, _) => { opClock.Restart(); layoutDoneAt = 0; };
        DispatcherHookEventHandler done = (_, e) =>
        {
            double ms = opClock.Elapsed.TotalMilliseconds;
            if (e.Operation.Priority == DispatcherPriority.Render) passes += ms;
            if (ms > longest.Ms) { longest = (ms, e.Operation.Priority + " " + (ms > 4 ? OperationName?.GetValue(e.Operation) as string ?? "" : "")); longestLayout = layoutDoneAt; }
        };
        gcPauses?.Take();
        var jit0 = System.Runtime.JitInfo.GetCompilationTime(currentThread: true); long methods0 = System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true);
        int rows0 = VisibleRowsPanel.RowsCreated, measures0 = VisibleRowsPanel.Measures;
        int gen0 = GC.CollectionCount(0), gen2 = GC.CollectionCount(2); long allocated0 = GC.GetAllocatedBytesForCurrentThread();
        var host = Application.Current?.Windows.OfType<Window>().FirstOrDefault();
        if (frames) { Dispatcher.CurrentDispatcher.Hooks.OperationStarted += started; Dispatcher.CurrentDispatcher.Hooks.OperationCompleted += done; if (host != null) host.LayoutUpdated += laidOut; }
        var clock = Stopwatch.StartNew();
        sinceBegin.Start();
        var pumpedBefore = pumped.Elapsed;
        begin();
        double action = (clock.Elapsed - (pumped.Elapsed - pumpedBefore)).TotalMilliseconds;
        Pump(milliseconds);
        if (frames) { CompositionTarget.Rendering -= Rendering; Dispatcher.CurrentDispatcher.Hooks.OperationStarted -= started; Dispatcher.CurrentDispatcher.Hooks.OperationCompleted -= done; if (host != null) host.LayoutUpdated -= laidOut; }
        clock.Stop();
        me.Refresh();
        double cpu = (me.TotalProcessorTime - cpuBefore).TotalMilliseconds / clock.Elapsed.TotalMilliseconds * 100;
        if (Environment.GetEnvironmentVariable("HUSH_PERF_THREADS") == "1")
        {
            var after = ThreadTimes(me);
            var top = after.Select(pair => (Id: pair.Key, Ms: (pair.Value - (threadsBefore.TryGetValue(pair.Key, out var b) ? b : TimeSpan.Zero)).TotalMilliseconds)).Where(x => x.Ms >= 5).OrderByDescending(x => x.Ms).Take(5);
            Console.WriteLine("      threads: " + string.Join(", ", top.Select(x => $"{(x.Id == uiThreadId ? "UI" : x.Id.ToString())} {x.Ms:0} ms")));
        }
        double worst = intervals.Count == 0 ? 0 : intervals.Max();
        int slow = intervals.Count(f => f > 33.4);
        intervals.Sort();
        string frameText = !frames ? "" : intervals.Count == 0 ? "no frames drawn"
            : $"{intervals.Count} frames, median {intervals[intervals.Count / 2]:0.0} ms, worst {worst:0.0} ms, {slow} slower than 33 ms";
        Console.WriteLine($"{name,-44} CPU {cpu,5:0.0}% of one core ({cpu / processors,4:0.00}% of the PC)   {frameText}");
        if (!frames) return;
        MeasuredScenarios++; SlowFrames += slow;
        if (worst > WorstFrame) { WorstFrame = worst; WorstScenario = name; }
        var (collections, paused, longestPause) = gcPauses?.Take() ?? (0, 0, 0);
        double jit = (System.Runtime.JitInfo.GetCompilationTime(currentThread: true) - jit0).TotalMilliseconds; long methods = System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true) - methods0;
        if (slow > 0 || Environment.GetEnvironmentVariable("HUSH_PERF_WHY") == "1")
            Console.WriteLine($"      why: the action itself {action:0} ms; longest window-thread piece {longest.Ms:0} ms ({longest.What.Trim()}{(longestLayout > 0 ? $", layout done after {longestLayout:0} ms" : "")}); layout-and-draw passes {passes:0} ms; compiling {jit:0} ms ({methods} methods); "
                + $"collections {GC.CollectionCount(0) - gen0} ({GC.CollectionCount(2) - gen2} full), paused {paused:0.0} ms in {collections}, longest {longestPause:0.0} ms; {(GC.GetAllocatedBytesForCurrentThread() - allocated0) / 1048576.0:N1} MB allocated"
                + (late.Count > 0 ? "; late: " + string.Join(", ", late.Take(8)) : "") + (VisibleRowsPanel.Measures > measures0 ? $"; list rows built {VisibleRowsPanel.RowsCreated - rows0} in {VisibleRowsPanel.Measures - measures0} passes" : ""));
    }

    // Every pause the memory collector makes (the window thread stands still for each one), from the runtime's own events.
    private static GcPauses? gcPauses;
    private sealed class GcPauses : System.Diagnostics.Tracing.EventListener
    {
        private DateTime suspended;
        private readonly List<double> pauses = [];
        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Informational, (System.Diagnostics.Tracing.EventKeywords)0x1);
        }
        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
        {
            if (e.EventName == null) return;
            if (e.EventName.StartsWith("GCSuspendEEBegin", StringComparison.Ordinal)) suspended = e.TimeStamp;
            else if (e.EventName.StartsWith("GCRestartEEEnd", StringComparison.Ordinal) && suspended != default) { lock (pauses) pauses.Add((e.TimeStamp - suspended).TotalMilliseconds); suspended = default; }
        }
        internal (int Count, double Total, double Longest) Take()
        {
            lock (pauses) { var result = (pauses.Count, pauses.Sum(), pauses.Count == 0 ? 0 : pauses.Max()); pauses.Clear(); return result; }
        }
    }

    private static int RunOnWindowThread()
    {
        uiThreadId = (int)GetCurrentThreadId();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        string testsRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
        string fixture = Path.Combine(testsRoot, ".fixtures-perf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        try
        {
            // The engine's one cleanup location is its own sub-folder, so the real-size list fixtures beside it are never scanned as junk.
            string temp = Path.Combine(fixture, "temp"); Directory.CreateDirectory(temp);
            string old = Path.Combine(temp, "old.tmp");
            File.WriteAllText(old, "synthetic");
            File.SetCreationTimeUtc(old, DateTime.UtcNow.AddDays(-10)); File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-10));
            var engine = new CleanupEngine([new(temp, "User temp", CleanupKind.Temp, TimeSpan.Zero)], dataDirectory: Path.Combine(fixture, "audit"));
            // Phase 7: lists as long as a real PC's (the small test fakes hid what a long list costs), unless HUSH_PERF_SMALL=1 asks for the old small ones.
            bool realSize = Environment.GetEnvironmentVariable("HUSH_PERF_SMALL") != "1";
            if (realSize) InstallRealSizeLists(fixture);
            gcPauses = new GcPauses();
            Console.WriteLine($"Before Hush loads anything:  {Memory()}");
            var app = new App(); app.InitializeComponent();
            Console.WriteLine($"After the shared styles:     {Memory()}");
            // HUSH_PERF_CORES=n: run on n logical processors only (an Intel i3 has 4 threads; the cores are also slower, so read times as a lower bound).
            if (int.TryParse(Environment.GetEnvironmentVariable("HUSH_PERF_CORES"), out int cores) && cores is > 0 and < 32) { using var self = Process.GetCurrentProcess(); self.ProcessorAffinity = (IntPtr)((1L << cores) - 1); Console.WriteLine($"EXPERIMENT: limited to {cores} logical processors"); }
            if (Environment.GetEnvironmentVariable("HUSH_PERF_SW") == "1") RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            // Phase 7: what the person gets by default: the Glass window on Windows 11 (HUSH_PERF_LAYERED=1 measures the old layered window) and animations at
            // the display's own refresh rate (the app sets it in App.OnStartup, which a test process never runs).
            WindowGlass.Forced = Environment.GetEnvironmentVariable("HUSH_PERF_LAYERED") == "1" || Environment.OSVersion.Version.Build < 22000 ? WindowLook.Layered : WindowLook.Glass;
            // HUSH_PERF_HZ=59 (an experiment, Phase 7): animate at this rate instead, as a display that reports 59 Hz would make Hush do on this 60 Hz one.
            if (int.TryParse(Environment.GetEnvironmentVariable("HUSH_PERF_HZ"), out int hz)) { System.Windows.Media.Animation.Timeline.DesiredFrameRateProperty.OverrideMetadata(typeof(System.Windows.Media.Animation.Timeline), new FrameworkPropertyMetadata { DefaultValue = (int?)hz }); Console.WriteLine($"EXPERIMENT: animations asked for {hz} frames a second"); }
            else RefreshRate.Apply();
            Console.WriteLine($"Animation rate: {RefreshRate.Applied} frames a second (fastest display: {RefreshRate.Fastest()} Hz). Concurrent collection: {(System.Runtime.GCSettings.LatencyMode == System.Runtime.GCLatencyMode.Batch ? "off" : "on")}. "
                + $"An accessibility client listening: {(System.Windows.Automation.Provider.AutomationInteropProvider.ClientsAreListening ? "yes (WPF then reports every change on screen to it, which costs window-thread time)" : "no")}.");
            var buildClock = Stopwatch.StartNew();
            var window = new MainWindow(engine, preferencesPath: AcceptedPreferences(fixture), updateFactory: () => new QuietClient())
            { ShowActivated = false, ShowInTaskbar = false };
            Console.WriteLine($"Building the window (not shown): {buildClock.ElapsedMilliseconds} ms");
            if (Environment.GetEnvironmentVariable("HUSH_PERF_TREE") == "1")
            {
                // How much each page is (elements the XAML builds before anything is shown), for deciding what to build lazily.
                static int Count(object node) { int n = 1; if (node is DependencyObject d) foreach (var child in LogicalTreeHelper.GetChildren(d)) n += Count(child); return n; }
                int all = Count(window);
                foreach (var page in new[] { "ScanPage", "ReviewPage", "SettingsPage", "TweaksPage", "ToolsPage", "ModalOverlay", "WindowsSettingsOverlay", "AboutOverlay", "UninstallOverlay", "ConsentOverlay", "ResultOverlay", "HeaderBar" })
                    Console.WriteLine($"   {page,-24} {Count(window.FindName(page)),6} elements");
                Console.WriteLine($"   {"whole window",-24} {all,6} elements");
                // A second window built in the same process: the cost of the XAML itself once the code is compiled (time, allocations, what stays).
                using var ticks = new AllocationTicks();
                long held0 = GC.GetTotalMemory(true), alloc0 = GC.GetAllocatedBytesForCurrentThread();
                var again = Stopwatch.StartNew();
                var second = new MainWindow(engine, preferencesPath: AcceptedPreferences(fixture), updateFactory: () => new QuietClient()) { ShowActivated = false, ShowInTaskbar = false };
                again.Stop();
                long alloc = GC.GetAllocatedBytesForCurrentThread() - alloc0, held = GC.GetTotalMemory(true) - held0;
                Console.WriteLine($"   a second window, warm: {again.ElapsedMilliseconds} ms, {alloc / 1048576.0:N1} MB allocated, {held / 1048576.0:N1} MB kept   {Memory()}");
                ticks.Print();
                var applyTheme = typeof(MainWindow).GetMethod("ApplyTheme", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
                long themeAlloc0 = GC.GetAllocatedBytesForCurrentThread(); var themeClock = Stopwatch.StartNew();
                applyTheme.Invoke(second, [false]);
                Console.WriteLine($"   applying the theme once more on a built window (two windows open): {themeClock.ElapsedMilliseconds} ms, {(GC.GetAllocatedBytesForCurrentThread() - themeAlloc0) / 1048576.0:N1} MB allocated");
                GC.KeepAlive(second);
                second.Close();
            }
            WindowGlass.Forced = null;
            Console.WriteLine($"Window look: {WindowGlass.Active}");
            // HUSH_PERF_NO_POPUP_SHADOW=1 (an experiment): the popups without their soft shadow, to see what the shadow costs while a popup fades in and out.
            if (Environment.GetEnvironmentVariable("HUSH_PERF_NO_POPUP_SHADOW") == "1")
            {
                int stripped = 0;
                void Strip(object node) { if (node is Border { Effect: System.Windows.Media.Effects.DropShadowEffect { BlurRadius: >= 30 } } plate) { plate.Effect = null; stripped++; } if (node is DependencyObject d) foreach (var child in LogicalTreeHelper.GetChildren(d)) Strip(child); }
                Strip(window);
                Console.WriteLine($"EXPERIMENT: {stripped} popup shadows removed");
            }
            // HUSH_PERF_OPAQUE=1: the same window without per-pixel transparency (an experiment: how much of the cost is the layered window?).
            if (Environment.GetEnvironmentVariable("HUSH_PERF_OPAQUE") == "1") { window.AllowsTransparency = false; window.Background = Brushes.Black; Console.WriteLine("EXPERIMENT: window is NOT transparent"); }
            processors = UsableProcessors();
            Console.WriteLine($"Machine: {processors} of {Environment.ProcessorCount} logical processors usable. Rendering: {(RenderOptions.ProcessRenderMode == System.Windows.Interop.RenderMode.SoftwareOnly ? "software only" : $"tier {RenderCapability.Tier >> 16} (2 = full hardware)")}.");
            Console.WriteLine($"Before the window opens: {Memory()}");
            var showClock = Stopwatch.StartNew();
            window.Show();
            Console.WriteLine($"Show() itself: {showClock.ElapsedMilliseconds} ms");
            Pump(1500);
            Console.WriteLine($"Window open, Home:       {Memory()}");
            // HUSH_PERF_CAPTURE=<script.ps1>|<png>: photograph the window's screen area (what Windows really composes, corners and shadow included).
            // The window is raised above other windows (not activated) for the second the photograph takes, then put back.
            void Capture(string tag)
            {
                if (Environment.GetEnvironmentVariable("HUSH_PERF_CAPTURE") is not string capture || !capture.Contains('|')) return;
                window.Topmost = true; Pump(500);
                var scale = PresentationSource.FromVisual(window)!.CompositionTarget!.TransformToDevice.M11;
                var topLeft = window.PointToScreen(new Point(0, 0));
                int margin = 30, w = (int)(window.ActualWidth * scale) + margin * 2, h = (int)(window.ActualHeight * scale) + margin * 2;
                var parts = capture.Split('|');
                string png = parts[1].Replace(".png", $"-{tag}.png");
                using var shot = Process.Start(new ProcessStartInfo("pwsh", $"-NoProfile -File \"{parts[0]}\" {(int)topLeft.X - margin} {(int)topLeft.Y - margin} {w} {h} \"{png}\"") { UseShellExecute = false, CreateNoWindow = true })!;
                shot.WaitForExit(15000);
                window.Topmost = false;
                Console.WriteLine($"Captured the window area to {png}");
            }
            if (Environment.GetEnvironmentVariable("HUSH_PERF_LIGHT") == "1") { window.ToggleTheme(); Pump(700); } // photograph the light theme
            Capture("home");
            Click(window, "SettingsButton"); // Home -> Settings below; first a quiet Home reading
            if (Environment.GetEnvironmentVariable("HUSH_PERF_CAPTURE") != null) { Pump(1300); Capture("settings"); Click(window, "AboutButton"); Pump(700); Capture("about"); Click(window, "CloseAboutButton"); Pump(500); }
            Click(window, "SettingsBackButton"); Pump(600);

            if (Environment.GetEnvironmentVariable("HUSH_PERF_HOME_TIMELINE") == "1")
            {
                // CPU per half second on Home after the window opened (diagnosis of the first-seconds cost), with the busiest thread of each slice.
                using var me = Process.GetCurrentProcess();
                var shownAt = Stopwatch.StartNew();
                for (int i = 0; i < 16; i++)
                {
                    var before = ThreadTimes(me); var cpu0 = me.TotalProcessorTime;
                    Pump(500); me.Refresh();
                    var after = ThreadTimes(me);
                    var top = after.Select(pair => (Id: pair.Key, Ms: (pair.Value - (before.TryGetValue(pair.Key, out var b) ? b : TimeSpan.Zero)).TotalMilliseconds)).OrderByDescending(x => x.Ms).First();
                    Console.WriteLine($"   +{shownAt.ElapsedMilliseconds,5} ms  CPU {(me.TotalProcessorTime - cpu0).TotalMilliseconds,4:0} ms   busiest {(top.Id == uiThreadId ? "UI" : top.Id.ToString())} {top.Ms:0} ms");
                }
            }
            Measure("Home, idle for 5 s", () => { }, 5000, frames: false);
            if (Environment.GetEnvironmentVariable("HUSH_PERF_TIMELINE") == "1")
            {
                // CPU per half second after Settings opens: a one-time warm-up burst decays, a polling cost repeats with the 2-second timer.
                using var me = Process.GetCurrentProcess();
                for (int round = 1; round <= 6; round++)
                {
                    if (round > 1) { Click(window, "SettingsBackButton"); Pump(1500); }
                    var threadsBefore = ThreadTimes(me);
                    var clickClock = Stopwatch.StartNew();
                    void Swap() { ((UIElement)window.FindName("ScanPage")).Visibility = Visibility.Collapsed; ((UIElement)window.FindName("SettingsPage")).Visibility = Visibility.Visible; }
                    if (round == 4) Swap(); // same page swapped in directly: no click handler (no reading of Windows, no timers) and no fade
                    else if (round == 5)
                    {
                        // the click handler's work, but no fade
                        foreach (var step in new[] { "LoadWindowsSettings", "RefreshWindowsUpdateState", "RefreshAdminSwitch", "StartResourceIndicators", "RefreshTempFiles" })
                            typeof(MainWindow).GetMethod(step, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(window, null);
                        Swap();
                    }
                    else if (round == 6) Motion.EnterPage((FrameworkElement)window.FindName("MainContent"), Swap); // the fade only
                    else Click(window, "SettingsButton");
                    Console.WriteLine($"Settings visit {round}: click handler itself (UI thread, synchronous): {clickClock.ElapsedMilliseconds} ms");
                    int layoutPasses = 0, sizeChanges = 0;
                    EventHandler layout = (_, _) => layoutPasses++;
                    SizeChangedEventHandler resized = (_, _) => sizeChanges++;
                    window.LayoutUpdated += layout; ((FrameworkElement)window.FindName("WindowsSettingsScroll")).SizeChanged += resized;
                    var line = new List<string>(); var last = me.TotalProcessorTime;
                    for (int i = 0; i < 6; i++) { Pump(500); me.Refresh(); var now = me.TotalProcessorTime; line.Add($"{(now - last).TotalMilliseconds:0}"); last = now; }
                    var after = ThreadTimes(me);
                    window.LayoutUpdated -= layout; ((FrameworkElement)window.FindName("WindowsSettingsScroll")).SizeChanged -= resized;
                    Console.WriteLine("   CPU ms per 0.5 s: " + string.Join(" ", line) + $"   layout passes {layoutPasses}, Settings size changes {sizeChanges}");
                    Console.WriteLine("   threads: " + string.Join(", ", after.Select(pair => (Id: pair.Key, Ms: (pair.Value - (threadsBefore.TryGetValue(pair.Key, out var b) ? b : TimeSpan.Zero)).TotalMilliseconds)).Where(x => x.Ms >= 5).OrderByDescending(x => x.Ms).Select(x => $"{(x.Id == uiThreadId ? "UI" : x.Id.ToString())} {x.Ms:0} ms")));
                }
            }
            else Click(window, "SettingsButton");
            Pump(900);
            Measure("Settings page, idle for 6 s (meters running)", () => { }, 6000, frames: false);
            Console.WriteLine($"Settings open:           {Memory()}   effects attached: {CountEffects(window)}");
            Console.WriteLine("   visible effects on: " + EffectHosts(window));
            // Where does the Settings idle cost come from? Stop the 2-second meter timer and read again, then time one process-list refresh on its own.
            var stop = typeof(MainWindow).GetMethod("StopResourceIndicators", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            stop.Invoke(window, null);
            Measure("Settings page, idle 6 s, meter timer stopped", () => { }, 6000, frames: false);
            // The owner felt the index glide stutter (November 20, 2026): an index click from Appearance down to About Hush and back, as a person does it.
            Button IndexEntry(string key) => UiLayoutChecks.Descendants<Button>((FrameworkElement)window.FindName("SettingsIndex")).Single(button => (button.Tag as SettingsIndexItem)?.Key == key);
            Measure("Settings index glide: Appearance to About Hush", () => { IndexEntry("about").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); Pump(700); }, 10);
            Measure("Settings index glide: back to Appearance", () => { IndexEntry("appearance").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); Pump(700); }, 10);
            var listClock = Stopwatch.StartNew();
            using (var me = Process.GetCurrentProcess())
            {
                var cpu0 = me.TotalProcessorTime;
                for (int i = 0; i < 3; i++) new WindowsProcessManager().List();
                me.Refresh();
                Console.WriteLine($"Process list x3: {listClock.ElapsedMilliseconds} ms wall, {(me.TotalProcessorTime - cpu0).TotalMilliseconds:0} ms CPU");
            }
            var start = typeof(MainWindow).GetMethod("StartResourceIndicators", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            start.Invoke(window, null);

            if (Environment.GetEnvironmentVariable("HUSH_PERF_EXPERIMENT") == "1")
            {
                stop.Invoke(window, null);
                var bar = (ScaleTransform)((Border)window.FindName("CpuFill")).RenderTransform;
                void Bars() { for (int i = 0; i < 5; i++) { bar.BeginAnimation(ScaleTransform.ScaleYProperty, new System.Windows.Media.Animation.DoubleAnimation(i % 2 == 0 ? 0.8 : 0.2, TimeSpan.FromMilliseconds(400))); Pump(2000); } }
                var tick = typeof(MainWindow).GetMethod("ResourceTick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
                Measure("EXPERIMENT real ResourceTick x5 in 10 s", () => { for (int i = 0; i < 5; i++) { tick.Invoke(window, [null, EventArgs.Empty]); Pump(2000); } }, 10, frames: false);
                Measure("EXPERIMENT one bar animating 5 times in 10 s, effects on", Bars, 10, frames: false);
                var removed = new List<(UIElement Element, System.Windows.Media.Effects.Effect Effect)>();
                void Strip(DependencyObject parent)
                {
                    for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                    {
                        var child = VisualTreeHelper.GetChild(parent, i);
                        if (child is UIElement element && element.Effect != null) { removed.Add((element, element.Effect)); element.Effect = null; }
                        Strip(child);
                    }
                }
                Strip(window);
                Console.WriteLine($"   (removed {removed.Count} effects in the visual tree)");
                Measure("EXPERIMENT the same with every effect removed", Bars, 10, frames: false);
                foreach (var (element, effect) in removed) element.Effect = effect;
            }
            var boost = (Expander)window.FindName("SettingsBoostSection");
            Measure("Expand Smart Boost card", () => boost.IsExpanded = true, 900);
            Measure("Collapse Smart Boost card", () => boost.IsExpanded = false, 900);
            Measure("Expand, collapse x3 quickly", () => { for (int i = 0; i < 3; i++) { boost.IsExpanded = true; Pump(200); boost.IsExpanded = false; Pump(200); } }, 400);
            // Phase D: the Windows choices are the Tweaks page now. Opening it (with its quiet background read) and smooth scrolling on its longest list (every
            // Privacy topic open): ten wheel notches 90 ms apart, down and back up. The glide is the thing the person feels.
            if (Environment.GetEnvironmentVariable("HUSH_PERF_TWEAKS_SPLIT") == "1")
            {
                // The window thread's longest pieces of work while Tweaks opens (each dispatcher operation timed), to find a frame over 33 ms.
                var pieces = new List<(double Ms, string What)>(); var opClock = new Stopwatch();
                double layoutDoneAt = 0;
        EventHandler laidOut = (_, _) => layoutDoneAt = opClock.Elapsed.TotalMilliseconds;
        DispatcherHookEventHandler started = (_, _) => { opClock.Restart(); layoutDoneAt = 0; };
                DispatcherHookEventHandler done = (_, e) => { double ms = opClock.Elapsed.TotalMilliseconds; if (ms > 8) pieces.Add((ms, e.Operation.Priority + " " + (e.Operation.GetType().GetProperty("Name", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(e.Operation) ?? ""))); };
                Dispatcher.CurrentDispatcher.Hooks.OperationStarted += started; Dispatcher.CurrentDispatcher.Hooks.OperationCompleted += done;
                var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                var service = (WindowsSettingsService)typeof(MainWindow).GetField("windowsSettings", flags)!.GetValue(window)!;
                var tweaks = (WindowsTweaks)typeof(MainWindow).GetProperty("Tweaks", flags)!.GetValue(window)!;
                service.Read(); tweaks.Scan();   // compile first
                var read = Stopwatch.StartNew(); service.Read(); long readMs = read.ElapsedMilliseconds;
                read.Restart(); tweaks.Scan(); long scanMs = read.ElapsedMilliseconds;
                Console.WriteLine($"   reading alone (already compiled): Windows choices {readMs} ms, Windows tweaks {scanMs} ms");
                var click = Stopwatch.StartNew(); Click(window, "TweaksTabButton"); long clickMs = click.ElapsedMilliseconds;
                Pump(1500);
                Dispatcher.CurrentDispatcher.Hooks.OperationStarted -= started; Dispatcher.CurrentDispatcher.Hooks.OperationCompleted -= done;
                Console.WriteLine($"   Tweaks click itself: {clickMs} ms; window-thread pieces over 8 ms: " + string.Join("; ", pieces.Select(p => $"{p.Ms:0} ms {p.What}")));
                Click(window, "SettingsButton"); Pump(900);
            }
            Measure("Open Tweaks page", () => Click(window, "TweaksTabButton"), 900);
            Pump(1500);   // its quiet background read
            if (Environment.GetEnvironmentVariable("HUSH_PERF_TWEAKS_SPLIT") == "1")
            {
                // Where the Privacy entry's first opening goes: the click's own code, then WPF building and laying out what became visible.
                var split = Stopwatch.StartNew(); long a0 = GC.GetAllocatedBytesForCurrentThread();
                window.ShowTweaksTab("Privacy"); long code = split.ElapsedMilliseconds;
                window.UpdateLayout(); long layout = split.ElapsedMilliseconds - code;
                static int Visuals(DependencyObject node) { int n = 1; for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) n += Visuals(VisualTreeHelper.GetChild(node, i)); return n; }
                Console.WriteLine($"   Privacy entry, first time: code {code} ms, layout {layout} ms, {(GC.GetAllocatedBytesForCurrentThread() - a0) / 1048576.0:N1} MB allocated; Tweaks page now {Visuals((DependencyObject)window.FindName("TweaksPage"))} visuals, whole window {Visuals(window)}");
                var byType = new Dictionary<string, int>(); int shown = 0, hidden = 0;
                void Walk(DependencyObject node) { string k = node.GetType().Name; byType[k] = byType.GetValueOrDefault(k) + 1; if (node is UIElement { IsVisible: true }) shown++; else hidden++; for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) Walk(VisualTreeHelper.GetChild(node, i)); }
                Walk((DependencyObject)window.FindName("TweaksPage"));
                Console.WriteLine($"   visible {shown}, not visible {hidden}: " + string.Join(", ", byType.OrderByDescending(p => p.Value).Take(14).Select(p => $"{p.Key} {p.Value}")));
                foreach (var list in new[] { "PrivacyAdjustments", "AdvancedAdjustments", "TweaksList", "ServicesList", "TasksList", "StartupList" })
                    if (window.FindName(list) is ItemsControl items) Console.WriteLine($"   {list}: {items.Items.Count} rows, {UiLayoutChecks.Descendants<ContentPresenter>(items).Count()} presenters, panel {(items.ItemsPanel?.LoadContent()?.GetType().Name ?? "?")}");
                window.ShowTweaksTab("Overview"); Pump(600);
            }
            Measure("Tweaks: open the Privacy entry", () => window.ShowTweaksTab("Privacy"), 900);
            Measure("Tweaks: open the Services entry", () => window.ShowTweaksTab("Services"), 900);
            window.ShowTweaksTab("Privacy"); Pump(600);
            Measure("Tweaks: open every Privacy topic", () => window.SetAllTopicsExpanded(true), 1200);
            var settingsScroll = (ScrollViewer)window.FindName("TweaksScroll");
            void Wheel(int delta) => settingsScroll.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent, Source = settingsScroll });
            Console.WriteLine($"   (the Tweaks Privacy list is {settingsScroll.ExtentHeight:0} DIP tall in a {settingsScroll.ViewportHeight:0} DIP card)");
            Measure("Wheel-scroll Tweaks down, 10 notches", () => { for (int i = 0; i < 10; i++) { Wheel(-120); Pump(90); } Pump(600); }, 10);
            Measure("Wheel-scroll Tweaks up, 10 notches", () => { for (int i = 0; i < 10; i++) { Wheel(120); Pump(90); } Pump(600); }, 10);
            if (Environment.GetEnvironmentVariable("HUSH_PERF_SCROLL_PARTS") is string part && part.Length > 0)
            {
                // HUSH_PERF_SCROLL_PARTS=switch|help|rows|text: which part of a row costs the scrolled frames (hide one kind, scroll again; nothing else changes).
                // Phase 3 finding (weak PC): only the rows' text matters (median 33 ms with it, 17 ms without); text hinting Fixed or Animated changed nothing.
                var hidden = UiLayoutChecks.Descendants<FrameworkElement>(settingsScroll).Where(e => part switch { "switch" => e is CheckBox, "help" => e is HelpMark, "rows" => e is ContentPresenter { Content: OffSwitchChoice or AdjustmentChoice }, "text" => e is TextBlock { DataContext: OffSwitchChoice or AdjustmentChoice }, _ => false }).ToList();
                foreach (var e in hidden) e.Visibility = Visibility.Hidden;
                Pump(300);
                Measure($"  EXPERIMENT scroll with {hidden.Count} {part} hidden", () => { for (int i = 0; i < 10; i++) { Wheel(-120); Pump(90); } Pump(600); for (int i = 0; i < 10; i++) { Wheel(120); Pump(90); } Pump(600); }, 10);
                foreach (var e in hidden) e.Visibility = Visibility.Visible;
            }
            window.SetAllTopicsExpanded(false); Pump(600);
            Click(window, "SettingsBackButton"); Pump(700);

            // The cleaning cue inside the gauge while progress ticks 20 times a second, as a real clean reports it: this is the scene that must feel like 60 fps.
            var setBusy = typeof(MainWindow).GetMethod("SetBusy", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var cleaningDetail = (TextBlock)window.FindName("StatusDetail");
            var cue = (ScanActivity)window.FindName("FileScanActivity");
            Measure("Cleaning cue in the gauge, 5 s", () =>
            {
                setBusy.Invoke(window, [true, "clean"]);
                for (int i = 0; i < 100; i++) { window.AnimateGaugeTo(i); cleaningDetail.Text = $"{i * 50:N0} of 5,000 items processed"; Pump(50); }
            }, 10);
            if (Environment.GetEnvironmentVariable("HUSH_PERF_CUE_PARTS") == "1")
            {
                setBusy.Invoke(window, [true, "clean"]); Pump(300); Console.WriteLine($"   effects attached while cleaning: {CountEffects(window)}"); cue.IsRunning = true;
                Measure("  cue alone (progress still), 3 s", () => { setBusy.Invoke(window, [false, ""]); setBusy.Invoke(window, [true, "clean"]); }, 3000);
                Measure("  progress alone (cue stopped), 3 s", () => { cue.IsRunning = false; for (int i = 0; i < 60; i++) { window.AnimateGaugeTo(i); cleaningDetail.Text = $"{i * 50:N0} of 5,000 items processed"; Pump(50); } }, 10);
            }
            setBusy.Invoke(window, [false, ""]); Pump(600);
            Measure("Open About popup", () => Click(window, "AboutButton"), 900);
            Measure("About popup idle for 3 s", () => { }, 3000, frames: false);
            Measure("Close About popup", () => Click(window, "CloseAboutButton"), 900);
            Measure("Open and close About again", () => { Click(window, "AboutButton"); Pump(500); Click(window, "CloseAboutButton"); }, 900);

            if (realSize) MeasureRealSize(window);
            Pump(3000); // let tiered JIT settle, then read Home again
            Measure("Home, idle for 8 s (warmed up)", () => { }, 8000, frames: false);
            // The Morning / Evening switch on a shown window (every brush of the theme is replaced): the click itself blocks the window thread, then 320 ms of easing.
            foreach (string toTheme in new[] { "Morning", "Evening" })
            {
                var themeClock = new Stopwatch();
                long themeAlloc = 0;
                Measure($"Switch to {toTheme}", () => { long a0 = GC.GetAllocatedBytesForCurrentThread(); themeClock.Start(); window.ToggleTheme(); themeClock.Stop(); themeAlloc = GC.GetAllocatedBytesForCurrentThread() - a0; }, 900);
                Console.WriteLine($"   (the switch itself held the window thread {themeClock.ElapsedMilliseconds} ms and allocated {themeAlloc / 1048576.0:N1} MB)");
            }
            // What the first seconds on Home pay for: the one quiet read of what starts with Windows (the Startup items tile), timed on its own.
            Measure("Startup items tile: one read, alone", () => _ = window.ReadStartupTileAsync(), 3000, frames: false);
            Measure("Safe junk reading: one read, alone", () => _ = window.RefreshBoostChipAsync(), 3000, frames: false);
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Console.WriteLine($"After a full collection: {Memory()}");
            MainWindow.TrimMemoryNow(releasePages: true); Pump(300);
            Console.WriteLine($"After Hush's own trim (what happens a few seconds after it loses focus): {Memory()}");
            Click(window, "SettingsButton"); Pump(900);
            Console.WriteLine($"...and back in use (Settings opened again):      {Memory()}");
            Console.WriteLine($"WHOLE RUN: {MeasuredScenarios} measured actions, {SlowFrames} frames slower than 33 ms, worst {WorstFrame:0.0} ms ({WorstScenario}). Collections: {GC.CollectionCount(0)} ({GC.CollectionCount(1)} gen 1, {GC.CollectionCount(2)} full), paused {GC.GetTotalPauseDuration().TotalMilliseconds:0} ms in all.");
            window.Close();
            return 0;
        }
        finally
        {
            string resolved = Path.GetFullPath(fixture);
            if (resolved.StartsWith(testsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(resolved).StartsWith(".fixtures-perf-") && Directory.Exists(resolved))
            {
                foreach (string file in Directory.EnumerateFiles(resolved, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(resolved, true);
            }
        }
    }

    // `Hush.Tests.exe --cue-bench`: the same timeline as experiments/winui3-spike (idle until 14 s, then the cleaning cue with the percentage changing 20 times a second, exit
    // at 37 s) for the real Hush window, so an outside script (experiments/winui3-spike/Measure.ps1) can compare the CPU, memory and GPU of the two. It cleans nothing.
    internal static int CueBench()
    {
        int code = 0;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                string testsRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
                string fixture = Path.Combine(testsRoot, ".fixtures-bench-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(fixture);
                try
                {
                    var engine = new CleanupEngine([new(fixture, "User temp", CleanupKind.Temp, TimeSpan.Zero)], dataDirectory: Path.Combine(fixture, "audit"));
                    var app = new App(); app.InitializeComponent();
                    var window = new MainWindow(engine, preferencesPath: AcceptedPreferences(fixture), updateFactory: () => new QuietClient());
                    window.Show();
                    var setBusy = typeof(MainWindow).GetMethod("SetBusy", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
                    var detail = (TextBlock)window.FindName("StatusDetail");
                    Pump(14000);
                    setBusy.Invoke(window, [true, "clean"]);
                    for (int tick = 0; tick < 440; tick++) { window.AnimateGaugeTo(tick / 2 % 100); detail.Text = $"{tick * 50:N0} of 5,000 items processed"; Pump(50); }
                    Pump(1000);
                    window.Close();
                }
                finally { try { Directory.Delete(fixture, true); } catch { } }
            }
            catch (Exception error) { Console.Error.WriteLine(error); code = 1; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        return code;
    }

    // `Hush.Tests.exe --preview-cleaning <folder>`: renders the Home page in the middle of a clean (dark and light) as PNGs, using a fixture and no real cleaning.
    internal static int PreviewCleaning(string directory)
    {
        int code = 0;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                string testsRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
                string fixture = Path.Combine(testsRoot, ".fixtures-preview-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(fixture); Directory.CreateDirectory(directory);
                try
                {
                    var engine = new CleanupEngine([new(fixture, "User temp", CleanupKind.Temp, TimeSpan.Zero)], dataDirectory: Path.Combine(fixture, "audit"));
                    var app = new App(); app.InitializeComponent();
                    var window = new MainWindow(engine, preferencesPath: AcceptedPreferences(fixture), updateFactory: () => new QuietClient()) { ShowActivated = false, ShowInTaskbar = false };
                    window.Show(); Pump(700);
                    var setBusy = typeof(MainWindow).GetMethod("SetBusy", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
                    setBusy.Invoke(window, [true, "clean"]);
                    window.GaugePercent = 42;
                    ((TextBlock)window.FindName("StatusTitle")).Text = "Cleaning selected items…";
                    ((TextBlock)window.FindName("StatusDetail")).Text = "2,104 of 5,000 items processed";
                    var root = (FrameworkElement)window.Content;
                    foreach (bool light in new[] { false, true })
                    {
                        if (window.IsLightTheme != light) { window.ToggleTheme(); }
                        Pump(1200);
                        var size = new Size(920, 820);
                        UiLayoutChecks.Layout(root, size);
                        UiLayoutChecks.Save(root, size, Path.Combine(directory, light ? "cleaning-light.png" : "cleaning-dark.png"));
                        // A series through the dust loop (each speck has its own 2.9–3.6 s rhythm): the pumps are in milliseconds.
                        int[] gaps = [1400, 350, 250, 250, 450];
                        for (int extra = 0; extra < gaps.Length; extra++) { Pump(gaps[extra]); UiLayoutChecks.Save(root, size, Path.Combine(directory, $"cleaning-{(light ? "light" : "dark")}-{extra + 2}.png")); }
                        // The fullest level (from 80%): all five dust streams, once they have faded in.
                        var cue = (ScanActivity)window.FindName("FileScanActivity");
                        cue.ShowProgress(95); Pump(2600);
                        UiLayoutChecks.Save(root, size, Path.Combine(directory, $"cleaning-{(light ? "light" : "dark")}-level5.png"));
                        // The finish at 100% (owner's pick "X2": a splash of light and the shockwave rings, no spark lines): just after it lands, and a moment later.
                        window.GaugePercent = 100;
                        var ending = cue.FinishAsync();
                        Pump(110); UiLayoutChecks.Save(root, size, Path.Combine(directory, $"cleaning-{(light ? "light" : "dark")}-finish-1.png"));
                        Pump(260); UiLayoutChecks.Save(root, size, Path.Combine(directory, $"cleaning-{(light ? "light" : "dark")}-finish-2.png"));
                        for (int wait = 0; wait < 40 && !ending.IsCompleted; wait++) Pump(100);
                        setBusy.Invoke(window, [false, ""]); setBusy.Invoke(window, [true, "clean"]); window.GaugePercent = 42;   // the next theme starts a fresh clean
                    }
                    // Every main color the person can choose, in both themes (the cue follows the accent and the muted text color by resource).
                    foreach (var swatch in AccentPalette.All.Skip(1))
                        foreach (bool light in new[] { false, true })
                        {
                            if (window.IsLightTheme != light) window.ToggleTheme();
                            window.ChooseAccent(swatch.Id); Pump(1300);
                            var size = new Size(920, 820);
                            UiLayoutChecks.Layout(root, size);
                            UiLayoutChecks.Save(root, size, Path.Combine(directory, $"cleaning-{swatch.Id}-{(light ? "light" : "dark")}.png"));
                        }
                    window.Close();
                }
                finally { try { Directory.Delete(fixture, true); } catch { } }
            }
            catch (Exception error) { Console.Error.WriteLine(error); code = 1; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        return code;
    }

    // `Hush.Tests.exe --preview-more <folder>`: Settings with Interface size and Services open, and the update popup after a check, in both themes.
    internal static int PreviewMore(string directory)
    {
        int code = 0;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                string testsRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
                string fixture = Path.Combine(testsRoot, ".fixtures-preview-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(fixture); Directory.CreateDirectory(directory);
                try
                {
                    var engine = new CleanupEngine([new(fixture, "User temp", CleanupKind.Temp, TimeSpan.Zero)], dataDirectory: Path.Combine(fixture, "audit"));
                    var app = new App(); app.InitializeComponent();
                    var window = new MainWindow(engine, preferencesPath: AcceptedPreferences(fixture), updateFactory: () => new QuietClient(), serviceSystem: ServiceChecks.BigPc()) { ShowActivated = false, ShowInTaskbar = false, MinimumUpdateCheck = TimeSpan.FromMilliseconds(100) };
                    window.Show(); Pump(700);
                    var root = (FrameworkElement)window.Content;
                    var size = new Size(920, 820);
                    void Shot(string name, bool light) { if (window.IsLightTheme != light) window.ToggleTheme(); Pump(900); UiLayoutChecks.Layout(root, size); UiLayoutChecks.Save(root, size, Path.Combine(directory, $"{name}-{(light ? "light" : "dark")}.png")); }
                    Click(window, "SettingsButton"); Pump(900);
                    ((Expander)window.FindName("SettingsSizeSection")).IsExpanded = true; ((Expander)window.FindName("SettingsServicesSection")).IsExpanded = true; Pump(700);
                    foreach (bool light in new[] { false, true }) Shot("settings-open", light);
                    Click(window, "SettingsBackButton"); Pump(700);
                    Click(window, "AboutButton"); Pump(500); Click(window, "CheckUpdateButton"); Pump(1500);
                    foreach (bool light in new[] { false, true }) Shot("about-uptodate", light);
                    window.Close();
                }
                finally { try { Directory.Delete(fixture, true); } catch { } }
            }
            catch (Exception error) { Console.Error.WriteLine(error); code = 1; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        return code;
    }

    // The runtime's allocation samples (one about every 100 KB, with the type that crossed the line), summed by type: where a build's allocations go.
    private sealed class AllocationTicks : System.Diagnostics.Tracing.EventListener
    {
        private readonly Dictionary<string, long> byType = [];
        private bool on = true;
        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1);
        }
        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
        {
            if (!on || e.EventName == null || !e.EventName.StartsWith("GCAllocationTick", StringComparison.Ordinal) || e.PayloadNames == null) return;
            int t = e.PayloadNames.IndexOf("TypeName"), a = e.PayloadNames.IndexOf("AllocationAmount64");
            if (t < 0 || a < 0) return;
            string type = e.Payload![t] as string ?? "?";
            lock (byType) byType[type] = byType.GetValueOrDefault(type) + Convert.ToInt64(e.Payload[a]);
        }
        internal void Print()
        {
            on = false;
            lock (byType) foreach (var (type, bytes) in byType.OrderByDescending(pair => pair.Value).Take(15)) Console.WriteLine($"      {bytes / 1048576.0,6:N1} MB  {type}");
        }
    }

    private static void Click(MainWindow window, string name) =>
        ((ButtonBase)window.FindName(name)).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
}
