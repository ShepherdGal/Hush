using System.IO;
using System.IO.Enumeration;

namespace Hush;

// Storage > Space map (Phase B, read-only): fast top-level directory size walker behind ISpaceMapSystem.
// Skips reparse points/symlinks so it never loops, respects cancellation, and deletes nothing.

internal sealed record SpaceMapEntry(string Name, string FullPath, long Bytes, int FileCount, double Share);

internal sealed record SpaceMapResult(string Root, long TotalBytes, int TotalFiles, IReadOnlyList<SpaceMapEntry> Folders, bool Stopped);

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
                    rootFilesBytes += item.Length;
                    rootFilesCount++;
                    totalBytes += item.Length;
                    totalFiles++;
                    continue;
                }

                progress?.Report($"Scanning {item.Name}… ({totalFiles:N0} files)");
                var (bytes, files, folderStopped) = MeasureTree(item.FullPath, progress, ref totalFiles, token);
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

        return new(normalizedRoot, totalBytes, totalFiles, sorted, stopped);
    }

    private static (long Bytes, int Files, bool Stopped) MeasureTree(string folder, IProgress<string>? progress, ref int globalFiles, CancellationToken token)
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
                    globalFiles++;
                    if ((globalFiles & 2047) == 0) progress?.Report($"Scanning {topName}… ({globalFiles:N0} files)");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return (bytes, files, false);
    }
}
