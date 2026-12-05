using System.IO;
using Hush;

// 0.9 (user direction): Hush uses NO Windows cleanup tool (no Disk Cleanup, no DISM): Windows' tools often removed nothing. The previous Windows installation is
// removed by Hush itself. Only fixture folders are ever removed here; the real Windows.old is never touched by a test.
internal static class SilentToolChecks
{
    internal static void Run(string fixture, Action<bool, string> check)
    {
        string source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Hush"));
        var files = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories).Where(path => !path.Contains(@"\obj\") && !path.Contains(@"\bin\")).ToList();
        check(!files.Any(path => { string text = File.ReadAllText(path); bool isHealthRepair = path.EndsWith(@"\Tools\SystemHealth.cs", StringComparison.OrdinalIgnoreCase); return text.Contains("cleanmgr") || text.Contains("/sagerun") || text.Contains("StartComponentCleanup") || (!isHealthRepair && text.Contains("dism.exe")); }),
            "No Windows cleanup tool (Disk Cleanup, DISM cleanup) is used anywhere in Hush (DISM health repair lives only in Tools\\SystemHealth.cs)");
        // The one place DISM may appear repairs, never cleans: every start uses exactly /CheckHealth or /RestoreHealth, and no cleanup switch appears at all.
        string health = File.ReadAllText(Path.Combine(source, "Tools", "SystemHealth.cs"));
        var starts = System.Text.RegularExpressions.Regex.Matches(health, "\"dism\\.exe\",\\s*\"([^\"]*)\"");
        check(starts.Count == 2 && starts.All(m => System.Text.RegularExpressions.Regex.IsMatch(m.Groups[1].Value, "^/Online /English /Cleanup-Image /(CheckHealth|RestoreHealth)$"))
            && !new[] { "StartComponentCleanup", "ResetBase", "SPSuperseded", "AnalyzeComponentStore", "Remove-Package", "Disable-Feature" }.Any(health.Contains),
            "DISM is only ever started to check or repair Windows (/CheckHealth, /RestoreHealth), never to clean");
        // Phase 1 hardening: a tool started by a bare name ("sc.exe") is looked for in Hush's own folder and the current folder before System32, so a planted
        // file there would run with Hush's rights. Every start names a full path (WindowsTool.In, a known folder or a path read from Windows), and the shared
        // runner refuses anything else; native imports are limited to System32 by one assembly attribute.
        var bareStart = new System.Text.RegularExpressions.Regex(@"new\s+(?:System\.Diagnostics\.)?ProcessStartInfo\(\s*""|Process\.Start\(\s*""|ToolStart\s*\{\s*File\s*=\s*""");
        var bare = files.Where(path => bareStart.IsMatch(File.ReadAllText(path))).Select(Path.GetFileName).ToList();
        bool refused = false;
        try { ToolRunner.Run(new ToolStart { File = "cmd.exe", Arguments = ["/c", "exit"] }); } catch (ArgumentException) { refused = true; }
        var searchPaths = typeof(ToolRunner).Assembly.GetCustomAttributes(typeof(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute), false)
            .Cast<System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute>().SingleOrDefault();
        check(bare.Count == 0 && refused && searchPaths?.Paths == System.Runtime.InteropServices.DllImportSearchPath.System32,
            "No Windows tool is started by a bare name (" + (bare.Count == 0 ? "none" : string.Join(", ", bare)) + "), the tool runner refuses one, and native imports load only from System32");
        check(!ReviewCategory.Definitions.Any(d => d.Id is "ComponentStore" or "ComponentReset") && !ReviewCategory.Definitions.Any(d => d.Description.Contains("Disk Cleanup") || d.Description.Contains("DISM /") || d.Description.Contains("DISM component")),
            "No Review category is run by a Windows cleanup tool, so nothing says \"By Windows\" any more");
        check(WindowsOldRemoval.ExpectedPath().EndsWith(@"\Windows.old", StringComparison.OrdinalIgnoreCase) && Path.GetPathRoot(WindowsOldRemoval.ExpectedPath()) == Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)),
            "The one folder Hush may remove as the previous Windows installation is Windows.old at the root of the system drive");

        // ---- the deletion itself, on a fixture ----
        string root = Path.Combine(fixture, "windows-old-fixture", "Windows.old");
        string outside = Path.Combine(fixture, "windows-old-outside");
        Directory.CreateDirectory(Path.Combine(root, "Users", "Old", "Documents")); Directory.CreateDirectory(Path.Combine(root, "Windows", "System32")); Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(root, "Users", "Old", "Documents", "note.txt"), "x");
        string locked = Path.Combine(root, "Windows", "System32", "readonly.dll"); File.WriteAllText(locked, "x"); File.SetAttributes(locked, FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(root, "root-file.bin"), "x");
        string survivor = Path.Combine(outside, "must-survive.txt"); File.WriteAllText(survivor, "keep");
        string junction = Path.Combine(root, "Users", "Old", "link-to-outside");
        using (var command = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") { Arguments = $"/c mklink /J \"{junction}\" \"{outside}\"", CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true }))
        { command!.WaitForExit(); check(command.ExitCode == 0, "Junction fixture created"); }
        var owned = new List<string>();
        var result = WindowsOldRemoval.RemoveTree(root, CancellationToken.None, (path, directory) => owned.Add(path));
        check(!Directory.Exists(root) && result.Failed == 0 && result.Removed >= 8, $"The whole tree is removed, read-only files included ({result.Removed} items)");
        check(File.Exists(survivor) && Directory.Exists(outside), "A junction inside is removed as a link: its target and everything outside the folder survive");
        check(owned.Count == 0, "Ownership is taken only for an entry Windows refused to delete (none here)");

        // ---- unsafe roots and cancellation ----
        bool rejected = false;
        // Never aimed at a real drive: a fixture folder that is not named Windows.old (and so, by the same rule, a drive root) is refused before anything is touched.
        string notOld = Path.Combine(fixture, "windows-old-wrongname", "Other"); Directory.CreateDirectory(notOld); File.WriteAllText(Path.Combine(notOld, "keep.txt"), "x");
        try { WindowsOldRemoval.RemoveTree(notOld, CancellationToken.None, (_, _) => { }); } catch (IOException) { rejected = true; }
        check(rejected && File.Exists(Path.Combine(notOld, "keep.txt")) && Directory.Exists(outside), "Only a folder named exactly Windows.old can be removed: any other folder (a drive root included) is refused and untouched");
        string linkRoot = Path.Combine(fixture, "windows-old-link");
        using (var command = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") { Arguments = $"/c mklink /J \"{linkRoot}\" \"{outside}\"", CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true }))
            command!.WaitForExit();
        bool linkRejected = false;
        try { WindowsOldRemoval.RemoveTree(linkRoot, CancellationToken.None, (_, _) => { }); } catch (IOException) { linkRejected = true; }
        check(linkRejected && File.Exists(survivor), "A root that is a link is refused and its target is untouched");
        Directory.Delete(linkRoot);
        Directory.CreateDirectory(Path.Combine(root, "a")); File.WriteAllText(Path.Combine(root, "a", "f.txt"), "x");
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        bool canceled = false;
        try { WindowsOldRemoval.RemoveTree(root, cancel.Token, (_, _) => { }); } catch (OperationCanceledException) { canceled = true; }
        check(canceled && File.Exists(Path.Combine(root, "a", "f.txt")), "A canceled removal stops before deleting");
        // Without administrator rights the real removal refuses before touching anything.
        if (!WindowsSystemTools.IsElevated())
        {
            bool needsAdmin = false;
            try { WindowsOldRemoval.RemoveWindowsOld(CancellationToken.None); } catch (IOException ex) { needsAdmin = ex.Message.Contains("administrator"); }
            check(needsAdmin, "Without administrator mode the removal refuses and changes nothing");
        }
    }
}
