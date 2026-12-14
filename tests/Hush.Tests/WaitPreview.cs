using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Hush;

// `Hush.Tests.exe --preview-waits <folder>` (Phase 4A): every new kind of wait shown in its real place, mid-run, without running anything (the test fakes are
// installed for this mode too, and no scene starts real work: each one puts the shared wait piece on screen by hand). For each interface size (100, 75 and
// 120 %), theme (Evening, Morning) and, at 100 %, width (920 and 800), the scenes are cropped around the wait and stacked into one sheet:
// waits-<size>-<width>-<theme>.png, plus the Setup window on its own.
internal static class WaitPreview
{
    private sealed record Scene(string Name, Func<MainWindow, FrameworkElement[]> Show, Action<MainWindow>? Hide = null);

    private static T Find<T>(MainWindow window, string name) where T : class => (T)window.FindName(name);
    private static void Pump(int milliseconds) => UiLayoutChecks.Wait(milliseconds);
    private static object? Call(MainWindow window, string method, params object[] args) =>
        typeof(MainWindow).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.Invoke(window, args);

    private static FrameworkElement[] Wait(MainWindow window, string name, string title, double seconds, string[] steps, string? mustFinish = null, int now = 0, string detail = "")
    {
        var wait = Find<WaitSteps>(window, name);
        wait.Begin(title, seconds, steps);
        if (now > 0) wait.Now(now, detail);
        if (mustFinish != null) wait.MustFinish(mustFinish); else wait.AllowCancel(() => { });
        return [wait];
    }

    private static void Tool(MainWindow window, string key)
    {
        if (window.FindName("ToolsPage") is UIElement { Visibility: not Visibility.Visible }) ((ButtonBase)window.FindName("ToolsButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Pump(500); window.ShowTool(key); Pump(900);
    }

    private static readonly Scene[] Scenes =
    [
        new("RAM read with Cancel", window => { Tool(window, "RamLeaks"); return Wait(window, "RamWait", "Measuring memory", 4, ["Windows memory and each program"]); }),
        new("GPU clear (doing, ticking steps)", window => { Tool(window, "GpuShaders"); return Wait(window, "GpuWait", "Clearing 2 shader caches", 6, ["Graphics driver cache", "DirectX shader cache"], now: 1, detail: "410 MB freed"); }),
        new("Registry backup must finish", window => { Tool(window, "Registry"); return Wait(window, "RegistryBackupWait", "Backing up the registry", 45, ["Your account's settings", "Packing the copy"], "Windows' export runs in one go, so a backup can't be stopped halfway. It changes nothing on your PC."); }),
        new("SSD Trim row", window =>
        {
            Tool(window, "Trim");
            var row = window.TrimDriveRows[0]; row.State = "working"; row.Status = "Trimming this drive. Stopping is safe.";
            Pump(500);
            return [Find<FrameworkElement>(window, "TrimDrivesList")];
        }, window => { window.TrimDriveRows[0].State = "idle"; }),
        new("Software Updates run", window =>
        {
            Tool(window, "Updates"); Pump(1200);
            var rows = window.AppUpdateRows.OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            rows[0].RunAction = "stop"; rows[0].State = UpdateState.Updating; rows[0].Step = "Downloading and installing…"; rows[0].FillState = "working";
            rows[1].RunAction = "skip"; rows[1].State = UpdateState.Queued; rows[1].FillState = "queued";
            Find<MustFinishLine>(window, "UpdatesMustFinish").Show("Drivers that have started installing must finish. Stopping halfway could leave a device without a working driver.");
            Pump(600);
            return [Find<FrameworkElement>(window, "UpdatesList"), Find<FrameworkElement>(window, "UpdatesMustFinish")];
        }, window =>
        {
            foreach (var row in window.AppUpdateRows) { row.RunAction = ""; row.FillState = "idle"; row.State = UpdateState.Ready; }
            Find<MustFinishLine>(window, "UpdatesMustFinish").Hide();
        }),
        new("System health repair", window =>
        {
            Tool(window, "SystemHealth");
            window.HealthSteps[0].State = "done"; window.HealthSteps[1].State = "working"; window.HealthSteps[1].Line = "Repairing protected Windows system files";
            var line = Find<MustFinishLine>(window, "SystemHealthMustFinish");
            line.Show("This repair must finish. Stopping it halfway could leave Windows' files half-repaired.");
            Pump(500);
            return [(FrameworkElement)VisualTreeHelper.GetParent(line)];
        }, window => { Find<MustFinishLine>(window, "SystemHealthMustFinish").Hide(); window.HealthSteps[1].State = "pending"; }),
        new("Network reset must finish", window => { Tool(window, "Network"); return Wait(window, "NetworkResetWait", "Resetting the network settings", 8, ["Network sockets", "Internet settings"], "A network reset must finish once it has started, or the connection settings could be left half-reset."); }),
        new("Review changes popup, working", window =>
        {
            _ = Call(window, "AskConsentThenWork", "Apply 4 changes?", "Windows settings (2)\n• Turn off advertising ID\n• Turn off tips\n\nServices to turn off (1)\n• Fax\n\nNothing is uninstalled or deleted.", "Apply changes", "Cancel");
            Pump(500);
            _ = Call(window, "CompleteConsent", true);
            Pump(200);
            Wait(window, "ConsentWait", "Applying your changes", 30, ["Making a restore point", "Windows settings", "Services", "Startup items"], "Changing Windows must finish once it has started.", now: 1);
            Pump(500);
            return [Find<FrameworkElement>(window, "ConsentCard")];
        }, window => { _ = Call(window, "EndConsentWorkAsync"); Pump(500); }),
        new("Windows popup, working", window =>
        {
            var overlay = Find<FrameworkElement>(window, "WindowsSettingsOverlay");
            overlay.Visibility = Visibility.Visible; overlay.Opacity = 1;
            Find<TextBlock>(window, "WindowsConfirmTitle").Text = "Turn off Windows Update?";
            Call(window, "ShowWindowsApplyWait", "Turning off Windows Update", 30.0, new[] { "Making a restore point", "Update policies, services and tasks" });
            Pump(500);
            return [overlay];
        }, window =>
        {
            _ = Call(window, "EndWindowsApplyWait", false);
            var overlay = Find<FrameworkElement>(window, "WindowsSettingsOverlay"); overlay.Visibility = Visibility.Collapsed;
        }),
        new("Uninstall popup, removing", window =>
        {
            var overlay = Find<FrameworkElement>(window, "UninstallOverlay");
            overlay.Visibility = Visibility.Visible; overlay.Opacity = 1;
            Find<TextBlock>(window, "UninstallTitle").Text = "Uninstall Contoso Editor";
            Find<TextBlock>(window, "UninstallText").Text = "Removing 4 items. A backup is made first.";
            Find<FrameworkElement>(window, "UninstallDepthPanel").Visibility = Visibility.Collapsed;
            Wait(window, "UninstallWait", "Removing what you chose", 6, ["Backing up", "Removing"], "Removing must finish once it has started, so the backup always matches what was removed.", now: 1);
            Pump(500);
            return [overlay];
        }, window => { Find<WaitSteps>(window, "UninstallWait").Cancel(); Find<FrameworkElement>(window, "UninstallOverlay").Visibility = Visibility.Collapsed; }),
        new("Tweaks > Services change", window =>
        {
            window.OpenTweaksPage("Services"); Pump(1200);
            var waits = Wait(window, "ServicesWait", "Changing the services", 10, ["Saving the originals, then changing each one"], "Changing Windows services must finish once it has started, so every one is either changed or as it was.");
            waits[0].BringIntoView(); Pump(700);
            return waits;
        }),
        new("Settings > Administrator", window =>
        {
            ((ButtonBase)window.FindName("SettingsButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); Pump(900);
            var waits = Wait(window, "AdminWait", "Setting up administrator mode", 8, ["Waiting for Windows' permission", "Setting it up"], "This must finish once Windows has given permission.");
            waits[0].BringIntoView(); Pump(700);
            return waits;
        }),
        new("Settings > About Hush update check", window =>
        {
            var waits = Wait(window, "SettingsUpdateWait", "Checking for updates", 3, ["Asking Hush's release page for the newest version"]);
            waits[0].BringIntoView(); Pump(700);
            return waits;
        }),
    ];

    internal static int Run(string directory)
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
                    var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown }; app.InitializeComponent();   // three windows one after another
                    foreach (string size in new[] { "100", "75", "120" })
                    {
                        var engine = new CleanupEngine([new(fixture, "User temp", CleanupKind.Temp, TimeSpan.Zero)], dataDirectory: Path.Combine(fixture, "audit-" + size));
                        string preferences = Path.Combine(fixture, $"preferences-{size}.json");
                        new Preferences { TermsAccepted = Terms.Version, RunAsAdmin = false, UiSize = size }.Save(preferences);
                        var window = new MainWindow(engine, preferencesPath: preferences, serviceSystem: ServiceChecks.BigPc()) { ShowActivated = false, ShowInTaskbar = false };
                        window.Show(); Pump(900);
                        double scale = window.UiScaleValue;
                        var root = (FrameworkElement)window.Content;
                        int[] widths = size == "100" ? [920, 800] : [920];
                        foreach (bool light in new[] { false, true })
                        {
                            if (window.IsLightTheme != light) { window.ToggleTheme(); Pump(900); }
                            var crops = widths.ToDictionary(width => width, _ => new List<(string, BitmapSource)>());
                            foreach (var scene in Scenes)
                            {
                                var targets = scene.Show(window);
                                foreach (int width in widths)
                                {
                                    var surface = new Size(width * scale, 820 * scale);
                                    UiLayoutChecks.Layout(root, surface); Pump(150); UiLayoutChecks.Layout(root, surface);
                                    crops[width].Add((scene.Name, Crop(root, surface, targets)));
                                }
                                UiLayoutChecks.Layout(root, new Size(920 * scale, 820 * scale));
                                scene.Hide?.Invoke(window);
                                foreach (var target in targets) if (target is WaitSteps wait) wait.Cancel();
                                Pump(200);
                            }
                            foreach (int width in widths)
                                for (int part = 0; part * 4 < crops[width].Count; part++)   // four scenes per sheet, so each shows at full size
                                    Sheet(crops[width].Skip(part * 4).Take(4).ToList(), Path.Combine(directory, $"waits-{size}-{width}-{(light ? "morning" : "evening")}-{part + 1}.png"));
                        }
                        window.Close();
                    }
                    // The Setup window installing (nothing is installed: the wait is put on screen by hand).
                    var locations = new SetupLocations(Path.Combine(fixture, "user", "Programs", "Hush"), Path.Combine(fixture, "StartMenu"), Path.Combine(fixture, "Desktop"),
                        @"Software\Hush.TestFixtures\preview-" + Guid.NewGuid().ToString("N"), Path.Combine(fixture, "data"), Path.Combine(fixture, "pf", "Hush"));
                    var setup = new SetupWindow(SetupMode.Install, locations, sourceExe: Path.Combine(fixture, "none.exe"), openInstalled: _ => { }, runPortable: () => { }) { ShowActivated = false, ShowInTaskbar = false };
                    setup.Show(); Pump(700);
                    var setupWait = (WaitSteps)setup.FindName("SetupWait");
                    ((UIElement)setup.FindName("PrimaryButton")).IsEnabled = false;
                    setupWait.Begin("Installing Hush", 4, "Copying Hush and checking the copy", "Shortcuts and the Apps entry");
                    setupWait.Now(1);
                    setupWait.MustFinish("Installing must finish once it has started.");
                    Pump(600);
                    var setupRoot = (FrameworkElement)setup.Content;
                    var setupSize = new Size(setupRoot.ActualWidth, setupRoot.ActualHeight);
                    UiLayoutChecks.Save(setupRoot, setupSize, Path.Combine(directory, "waits-setup-evening.png"));
                    setupWait.Cancel();
                    setup.Close();
                }
                finally { try { Directory.Delete(fixture, true); } catch { } }
            }
            catch (Exception error) { Console.Error.WriteLine(error); code = 1; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        return code;
    }

    // `--preview-update-check <folder>`: Settings > About Hush > Check for updates with the app's REAL update service (one anonymous, read-only look at Hush's
    // public release page, exactly what the button does), captured while it checks and after the answer.
    internal static int UpdateCheck(string directory)
    {
        int code = 0;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                string fixture = Path.Combine(Path.GetTempPath(), "Hush.Tests.UpdateCheck." + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(fixture); Directory.CreateDirectory(directory);
                try
                {
                    var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown }; app.InitializeComponent();
                    var engine = new CleanupEngine([new(fixture, "User temp", CleanupKind.Temp, TimeSpan.Zero)], dataDirectory: Path.Combine(fixture, "audit"));
                    string preferences = Path.Combine(fixture, "preferences.json");
                    new Preferences { TermsAccepted = Terms.Version, RunAsAdmin = false }.Save(preferences);
                    var window = new MainWindow(engine, preferencesPath: preferences) { ShowActivated = false, ShowInTaskbar = false };   // the real update client
                    window.Show(); Pump(900);
                    var root = (FrameworkElement)window.Content; var size = new Size(920, 820);
                    ((ButtonBase)window.FindName("SettingsButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); Pump(900);
                    var wait = (WaitSteps)window.FindName("SettingsUpdateWait");
                    ((ButtonBase)window.FindName("SettingsCheckUpdateButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    wait.BringIntoView(); Pump(250);
                    Console.WriteLine($"While checking: steps shown = {wait.IsVisible}, Cancel shown = {wait.CancelShown}");
                    UiLayoutChecks.Layout(root, size); UiLayoutChecks.Save(root, size, Path.Combine(directory, "update-check-running.png"));
                    UiLayoutChecks.PumpUntil(() => ((UIElement)window.FindName("SettingsCheckUpdateButton")).IsEnabled);
                    Pump(800);
                    Console.WriteLine("Answer: " + ((TextBlock)window.FindName("SettingsVersionText")).Text + " | button: " + ((ContentControl)window.FindName("SettingsCheckUpdateButton")).Content);
                    UiLayoutChecks.Layout(root, size); UiLayoutChecks.Save(root, size, Path.Combine(directory, "update-check-done.png"));
                    window.Close();
                }
                finally { try { Directory.Delete(fixture, true); } catch { } }
            }
            catch (Exception error) { Console.Error.WriteLine(error); code = 1; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        return code;
    }

    // The window rendered whole, then cut to the full width and the height of the targets (with a margin).
    private static BitmapSource Crop(FrameworkElement root, Size size, FrameworkElement[] targets)
    {
        var bitmap = UiLayoutChecks.Render(root, size);
        Rect area = Rect.Empty;
        foreach (var target in targets.Where(target => target.IsVisible))
            area.Union(target.TransformToAncestor(root).TransformBounds(new Rect(target.RenderSize)));
        if (area.IsEmpty) area = new Rect(0, 0, size.Width, 60);
        int height = bitmap.PixelHeight;
        int top = Math.Clamp((int)area.Top - 28, 0, height - 1), bottom = Math.Clamp((int)area.Bottom + 28, top + 1, height);
        return new CroppedBitmap(bitmap, new Int32Rect(0, top, bitmap.PixelWidth, bottom - top));
    }

    // The crops one under another, each with its scene name above it.
    private static void Sheet(List<(string Name, BitmapSource Image)> crops, string path)
    {
        const int label = 26, gap = 14;
        int width = crops.Max(crop => crop.Image.PixelWidth), height = crops.Sum(crop => crop.Image.PixelHeight + label + gap);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.Black, null, new Rect(0, 0, width, height));
            double y = 0;
            var face = new Typeface("Segoe UI");
            foreach (var (name, image) in crops)
            {
                context.DrawText(new FormattedText(name, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 15, Brushes.Yellow, 1), new Point(8, y + 4));
                y += label;
                context.DrawImage(image, new Rect(0, y, image.PixelWidth, image.PixelHeight));
                y += image.PixelHeight + gap;
            }
        }
        var sheet = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); sheet.Render(visual);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(sheet));
        using var stream = File.Create(path); encoder.Save(stream);
    }
}
