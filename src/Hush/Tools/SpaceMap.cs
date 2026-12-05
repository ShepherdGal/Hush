using System.IO;
using System.IO.Enumeration;

namespace Hush;

// Storage > Space map (Phase B, read-only; Phase 4E: any folder, the biggest files, a badge per row): fast directory size walker behind ISpaceMapSystem.
// Skips reparse points/symlinks so it never loops, respects cancellation, and deletes nothing.

internal sealed record SpaceMapEntry(string Name, string FullPath, long Bytes, int FileCount, double Share);

internal sealed record SpaceMapFile(string Name, string FullPath, long Bytes);

internal sealed record SpaceMapResult(string Root, long TotalBytes, int TotalFiles, IReadOnlyList<SpaceMapEntry> Folders, bool Stopped)
{
    // Phase 4E: the largest single files found on the way (at most MaxBiggest, largest first).
    internal IReadOnlyList<SpaceMapFile> BiggestFiles { get; init; } = [];
}

// Phase 4E (owner, December 5, 2026, mockup pick A): what each row is, as a badge with one action. Clean = a place Hush's scan cleans (the action opens Clean at
// that group); Yours = the person's own files (open only); System = Windows or programs (no action); Mixed = holds both (open it to see).
internal enum SpaceKind { Yours, Clean, System, Mixed }

internal sealed record SpaceMapRules(IReadOnlyList<(string Root, string Category)> Clean, IReadOnlyList<string> System)
{
    // Only whole folders the scan empties count (recursive, no file pattern): a pattern location such as the Desktop's shortcuts is never "Hush can clean this".
    internal static SpaceMapRules Default()
    {
        var clean = CleanupEngine.DefaultTargets()
            .Where(target => target.Recursive && string.IsNullOrEmpty(target.Pattern))
            .Select(target => (Root: LeftoverPlaces.Normalize(target.Root), Category: ReviewCategory.CategoryFor(target.Kind, target.Group, target.Category)))
            .Where(rule => !ReviewCategory.SettingsOnly.Contains(rule.Category))
            .DistinctBy(rule => rule.Root, StringComparer.OrdinalIgnoreCase).ToList();
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] system = [Environment.GetFolderPath(Environment.SpecialFolder.Windows), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            local, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Path.Combine(Path.GetDirectoryName(local) ?? local, "LocalLow")];
        return new(clean, system.Where(path => path.Length > 0).Select(LeftoverPlaces.Normalize).ToList());
    }

    // Inside a cleaned place = Clean; holding one = Mixed; inside Windows, Program Files, ProgramData or AppData = System; anything else = Yours.
    // A drive root or a folder that holds a system place is Mixed too. Files in a drive root that end in .sys (page, swap, hibernation) are System.
    internal (SpaceKind Kind, string? Category) Classify(string path, bool isFile = false)
    {
        string full = LeftoverPlaces.Normalize(path);
        static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
        foreach (var (root, category) in Clean)
            if (Same(full, root) || LeftoverPlaces.IsInside(full, root)) return (SpaceKind.Clean, category);
        if (isFile && Path.GetDirectoryName(full) is { } parent && Path.GetPathRoot(full) is { } drive && Same(LeftoverPlaces.Normalize(parent), LeftoverPlaces.Normalize(drive))
            && full.EndsWith(".sys", StringComparison.OrdinalIgnoreCase)) return (SpaceKind.System, null);
        if (!isFile && (Clean.Any(rule => LeftoverPlaces.IsInside(rule.Root, full)) || System.Any(root => LeftoverPlaces.IsInside(root, full))
            || Path.GetPathRoot(full) is { } own && Same(LeftoverPlaces.Normalize(own), full))) return (SpaceKind.Mixed, null);
        if (System.Any(root => Same(full, root) || LeftoverPlaces.IsInside(full, root))) return (SpaceKind.System, null);
        return (SpaceKind.Yours, null);
    }
}

internal interface ISpaceMapSystem
{
    IReadOnlyList<DiskDrive> FixedDrives();
    Task<SpaceMapResult> ScanDriveAsync(string root, IProgress<string>? progress, CancellationToken token);
}

internal sealed class RealSpaceMapSystem : ISpaceMapSystem
{
    public IReadOnlyList<DiskDrive> FixedDrives() => MainWindow.DiskDrivesFactory();

    public Task<SpaceMapResult> ScanDriveAsync(string root, IProgress<string>? progress, CancellationToken token) =>
        Task.Run(() => SpaceMapScanner.ScanDirectory(root, progress, token), token);
}

internal static class SpaceMapScanner
{
    internal static SpaceMapResult ScanDirectory(string root, IProgress<string>? progress, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return new(root, 0, 0, [], false);

        string normalizedRoot = Path.GetFullPath(root);
        var entries = new List<(string Name, string FullPath, long Bytes, int Files)>();
        long totalBytes = 0;
        int totalFiles = 0;
        bool stopped = false;

        var topOptions = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        long rootFilesBytes = 0;
        int rootFilesCount = 0;
        var biggest = new PriorityQueue<SpaceMapFile, long>();

        try
        {
            var topItems = new FileSystemEnumerable<(string Name, string FullPath, bool IsDirectory, long Length)>(
                normalizedRoot,
                (ref FileSystemEntry entry) => (entry.FileName.ToString(), entry.ToFullPath(), entry.IsDirectory, entry.Length),
                topOptions);

            foreach (var item in topItems)
            {
                if (token.IsCancellationRequested) { stopped = true; break; }
                if (!item.IsDirectory)
                {
                    Keep(biggest, new(item.Name, item.FullPath, item.Length));
                    rootFilesBytes += item.Length;
                    rootFilesCount++;
                    totalBytes += item.Length;
                    totalFiles++;
                    continue;
                }

                progress?.Report($"Scanning {item.Name}… ({totalFiles:N0} files)");
                var (bytes, files, folderStopped) = MeasureTree(item.FullPath, progress, ref totalFiles, token, biggest);
                totalBytes += bytes;
                entries.Add((item.Name, item.FullPath, bytes, files));
                if (folderStopped) { stopped = true; break; }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        if (rootFilesCount > 0)
            entries.Add(("Files in root", normalizedRoot, rootFilesBytes, rootFilesCount));

        long maxBytes = entries.Count > 0 ? Math.Max(1L, entries.Max(e => e.Bytes)) : 1L;
        var sorted = entries
            .OrderByDescending(e => e.Bytes)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Select(e => new SpaceMapEntry(e.Name, e.FullPath, e.Bytes, e.Files, (double)e.Bytes / maxBytes))
            .ToList();

        var largest = new List<SpaceMapFile>();
        while (biggest.Count > 0) largest.Add(biggest.Dequeue());
        largest.Reverse();
        return new(normalizedRoot, totalBytes, totalFiles, sorted, stopped) { BiggestFiles = largest };
    }

    internal const int MaxBiggest = 40;
    private static void Keep(PriorityQueue<SpaceMapFile, long> biggest, SpaceMapFile file)
    {
        if (biggest.Count < MaxBiggest) { biggest.Enqueue(file, file.Bytes); return; }
        if (biggest.TryPeek(out _, out long smallest) && file.Bytes > smallest) biggest.EnqueueDequeue(file, file.Bytes);
    }

    private static (long Bytes, int Files, bool Stopped) MeasureTree(string folder, IProgress<string>? progress, ref int globalFiles, CancellationToken token, PriorityQueue<SpaceMapFile, long> biggest)
    {
        long bytes = 0;
        int files = 0;
        var stack = new Stack<string>();
        stack.Push(folder);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        string topName = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        while (stack.Count > 0)
        {
            if (token.IsCancellationRequested) return (bytes, files, true);
            string current = stack.Pop();
            try
            {
                var items = new FileSystemEnumerable<(string FullPath, bool IsDirectory, long Length)>(
                    current,
                    (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.IsDirectory, entry.Length),
                    options);
                foreach (var item in items)
                {
                    if (token.IsCancellationRequested) return (bytes, files, true);
                    if (item.IsDirectory) { stack.Push(item.FullPath); continue; }
                    bytes += item.Length;
                    files++;
                    if (item.Length > 0) Keep(biggest, new(Path.GetFileName(item.FullPath), item.FullPath, item.Length));
                    globalFiles++;
                    if ((globalFiles & 2047) == 0) progress?.Report($"Scanning {topName}… ({globalFiles:N0} files)");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return (bytes, files, false);
    }
}
