using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace Hush;

// Registry > Context Menu (Phase D): scans user & machine shell context-menu verbs for broken/missing targets
// or custom right-click entries, exports a .reg backup before removal, supports Undo, and skips core Windows verbs.

internal sealed record ContextMenuEntry(
    string Id,
    string Scope,
    string LocationLabel,
    string RegistryKeyPath,
    bool IsMachine,
    string VerbName,
    string DisplayLabel,
    string Command,
    string TargetPath,
    bool TargetMissing);

internal sealed record ContextMenuRemoveResult(int Removed, int Failed, string? BackupFile, string Message);

internal interface IContextMenuSystem
{
    bool IsAdministrator { get; }
    Task<IReadOnlyList<ContextMenuEntry>> ScanAsync(CancellationToken token);
    Task<ContextMenuRemoveResult> RemoveAsync(IReadOnlyList<ContextMenuEntry> selected, string backupFolder, CancellationToken token);
    Task<(bool Ok, string Message)> UndoAsync(string backupFile, CancellationToken token);
}

internal sealed class RealContextMenuSystem : IContextMenuSystem
{
    public bool IsAdministrator => WindowsSystemTools.IsElevated();

    public Task<IReadOnlyList<ContextMenuEntry>> ScanAsync(CancellationToken token) =>
        Task.Run(() =>
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            return ContextMenuScanner.Scan(Registry.CurrentUser, "", machine, "", IsAdministrator, token);
        }, token);

    public Task<ContextMenuRemoveResult> RemoveAsync(IReadOnlyList<ContextMenuEntry> selected, string backupFolder, CancellationToken token) =>
        Task.Run(() =>
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            return ContextMenuScanner.Remove(Registry.CurrentUser, "", machine, "", selected, backupFolder, IsAdministrator, token);
        }, token);

    public Task<(bool Ok, string Message)> UndoAsync(string backupFile, CancellationToken token) =>
        Task.Run(() => ContextMenuScanner.Restore(backupFile), token);
}

internal static class ContextMenuScanner
{
    private static readonly HashSet<string> BuiltInVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "open", "edit", "print", "printto", "runas", "runasuser", "properties", "find", "explore",
        "opennewtab", "opennewwindow", "pintohome", "powershell", "cmd", "UpdateEncryptionSettings",
        "openas", "play", "preview", "cut", "copy", "delete", "rename"
    };

    private static readonly (string SubKey, string Label)[] ShellRoots =
    [
        (@"Software\Classes\*\shell", "All Files"),
        (@"Software\Classes\Directory\shell", "Folders"),
        (@"Software\Classes\Directory\Background\shell", "Folder Background"),
    ];

    internal static IReadOnlyList<ContextMenuEntry> Scan(
        RegistryKey userRoot, string userPrefix,
        RegistryKey machineRoot, string machinePrefix,
        bool elevated, CancellationToken token)
    {
        var found = new List<ContextMenuEntry>();
        ScanHive(userRoot, userPrefix, false, "Current User", found, token);
        if (elevated)
            ScanHive(machineRoot, machinePrefix, true, "All Users", found, token);

        return found
            .OrderByDescending(e => e.TargetMissing)
            .ThenBy(e => e.DisplayLabel, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void ScanHive(
        RegistryKey root, string prefix, bool isMachine, string scope,
        List<ContextMenuEntry> found, CancellationToken token)
    {
        foreach (var (subKey, locationLabel) in ShellRoots)
        {
            if (token.IsCancellationRequested) break;
            string fullShellPath = prefix + subKey;
            try
            {
                using var shellKey = root.OpenSubKey(fullShellPath);
                if (shellKey == null) continue;
                foreach (string verb in shellKey.GetSubKeyNames())
                {
                    if (token.IsCancellationRequested) break;
                    if (BuiltInVerbs.Contains(verb)) continue;

                    string verbRelPath = subKey + "\\" + verb;
                    using var verbKey = shellKey.OpenSubKey(verb);
                    if (verbKey == null) continue;
                    using var cmdKey = verbKey.OpenSubKey("command");
                    if (cmdKey == null) continue;
                    if (cmdKey.GetValue("DelegateExecute") != null) continue;

                    string command = cmdKey.GetValue("") as string ?? "";
                    if (string.IsNullOrWhiteSpace(command)) continue;

                    string label = verbKey.GetValue("MUIVerb") as string
                        ?? verbKey.GetValue("") as string
                        ?? verb;
                    if (label.StartsWith('@')) label = verb;

                    string exe = ExtractExecutable(command);
                    bool missing = exe.Length > 0 && !File.Exists(exe) && !IsSystemCommand(exe);
                    string id = (isMachine ? "HKLM:" : "HKCU:") + verbRelPath;
                    found.Add(new ContextMenuEntry(id, scope, locationLabel, verbRelPath, isMachine, verb, label, command, exe, missing));
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
    }

    // Each entry is exported by Windows' own reg.exe (every value type, exactly as Registry Editor writes it) into one backup folder BEFORE it is deleted;
    // an entry whose export fails is left alone. Undo imports every file of that folder.
    internal static ContextMenuRemoveResult Remove(
        RegistryKey userRoot, string userPrefix,
        RegistryKey machineRoot, string machinePrefix,
        IReadOnlyList<ContextMenuEntry> selected,
        string backupFolder,
        bool elevated,
        CancellationToken token)
    {
        if (selected.Count == 0) return new(0, 0, null, "Nothing selected.");
        string backupDir = Path.Combine(backupFolder, $"context-menu-{DateTime.Now:yyyyMMdd-HHmmss-fff}");
        Directory.CreateDirectory(backupDir);
        int removed = 0, failed = 0, index = 0;
        foreach (var entry in selected)
        {
            if (token.IsCancellationRequested) break;
            if (entry.IsMachine && !elevated) { failed++; continue; }
            var root = entry.IsMachine ? machineRoot : userRoot;
            string prefix = entry.IsMachine ? machinePrefix : userPrefix;
            string fullPath = prefix + entry.RegistryKeyPath;
            try
            {
                using (var key = root.OpenSubKey(fullPath))
                    if (key == null) { failed++; continue; }
                string file = Path.Combine(backupDir, $"{++index:000}.reg");
                if (RegTool("export", $"\"{root.Name}\\{fullPath}\" \"{file}\" /y /reg:64") != 0 || !File.Exists(file)) { failed++; continue; }
                int cut = fullPath.LastIndexOf('\\');
                string parentPath = fullPath[..cut];
                string childName = fullPath[(cut + 1)..];
                using var parent = root.OpenSubKey(parentPath, writable: true);
                if (parent == null) { failed++; continue; }
                parent.DeleteSubKeyTree(childName, throwOnMissingSubKey: false);
                removed++;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                failed++;
            }
        }
        if (removed == 0) { try { Directory.Delete(backupDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        string msg = removed == 0
            ? "Could not remove the selected context menu entries."
            : failed == 0
                ? $"Removed {removed:N0} context menu entr{(removed == 1 ? "y" : "ies")} (backup saved)."
                : $"Removed {removed:N0} entr{(removed == 1 ? "y" : "ies")}; {failed:N0} could not be changed.";
        return new(removed, failed, removed > 0 ? backupDir : null, msg);
    }

    // Puts a removal back: imports every exported file of its backup folder (a single .reg file is accepted too).
    internal static (bool Ok, string Message) Restore(string backup)
    {
        string[] files = Directory.Exists(backup) ? Directory.GetFiles(backup, "*.reg").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray()
            : File.Exists(backup) ? [backup] : [];
        if (files.Length == 0) return (false, "Backup file was not found.");
        int failed = files.Count(file => RegTool("import", $"\"{file}\" /reg:64") != 0);
        return failed == 0
            ? (true, "Restored removed context menu entries from backup.")
            : (false, "Could not restore all entries (administrator mode may be required).");
    }

    // reg.exe exports and imports exactly what Registry Editor does; it runs hidden.
    private static int RegTool(string verb, string arguments) => ToolRunner.Reg(verb, arguments, TimeSpan.FromSeconds(30));

    internal static string ExtractExecutable(string command)
    {
        string trimmed = Environment.ExpandEnvironmentVariables(command.Trim());
        if (trimmed.StartsWith('"'))
        {
            int end = trimmed.IndexOf('"', 1);
            return end > 1 ? trimmed[1..end] : trimmed.Trim('"');
        }
        int exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx >= 0) return trimmed[..(exeIdx + 4)];
        int space = trimmed.IndexOf(' ', StringComparison.Ordinal);
        return space > 0 ? trimmed[..space] : trimmed;
    }

    private static bool IsSystemCommand(string exe)
    {
        if (!Path.IsPathRooted(exe)) return true; // bare command like "notepad.exe"
        string sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
        return exe.StartsWith(sys, StringComparison.OrdinalIgnoreCase);
    }
}
