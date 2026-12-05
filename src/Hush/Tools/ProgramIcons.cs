using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Hush;

// Where a program's icon may be found (Phase 4G): the real places on this PC, or a fixture in tests (nothing reads real icons in a test).
internal interface IIconPlaces
{
    IReadOnlyList<(string Path, long Bytes)> ExeFiles(string folder);   // the .exe files directly in a folder
    string? InstallerIcon(string productCode);                           // the icon Windows Installer saved for a product ("{GUID}")
    string? StartMenuShortcut(string name);                              // a Start menu shortcut named exactly like the program
}

// THE one icon source of Hush (Phase 4G, owner's plan "real icons everywhere"; first built November 19, 2026 for Tools > Programs). Every list that shows a
// program, a Store app, an extension or a running program asks here. An icon is named by a "spec": "C:\x\app.exe,0" or an .ico/.dll with an index, a picture
// file (.png .jpg .bmp .gif), a shortcut (.lnk, its own icon without the arrow), or "zip|C:\x\file.xpi|icons/48.png" (a picture inside a zip). Each spec is read
// once (a cache; reading it again costs nothing) and only on a worker thread: the lists show first and the icons fill in. A letter tile in a soft color from
// the name is the last fallback (owner's pick, November 20, 2026), so each item still looks different. Reading an icon never runs the program.
internal static class ProgramIcons
{
    private static Func<string, ImageSource?> loader = Load;
    private static readonly ConcurrentDictionary<string, ImageSource?> cache = new(StringComparer.OrdinalIgnoreCase);

    // Test seam: the test runner replaces the reader (the product reads the real files). Replacing it empties the cache.
    internal static Func<string, ImageSource?> Loader { get => loader; set { loader = value; cache.Clear(); } }
    internal static IIconPlaces Places { get; set; } = new RealIconPlaces();

    // The icon for one spec (cached; null when it has none or cannot be read).
    internal static ImageSource? Get(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return null;
        return cache.GetOrAdd(spec.Trim(), key => { try { return loader(key); } catch (Exception) { return null; } });
    }

    // The first spec that gives an icon.
    internal static ImageSource? First(IEnumerable<string?> specs)
    {
        foreach (string? spec in specs) if (Get(spec) is { } icon) return icon;
        return null;
    }

    // A program file's own icon (Startup, Usage Now, Memory, Open apps).
    internal static ImageSource? ForFile(string? path) => string.IsNullOrWhiteSpace(path) ? null : Get(path.Trim().Trim('"') + ",0");

    // An installed program (Phase 4G, the plan's order): the icon it lists for Settings > Apps, then the main program file in its install folder, then its
    // uninstaller's icon, then the icon Windows Installer saved for it, then a Start menu shortcut with the same name.
    internal static ImageSource? ForProgram(InstalledProgram program) => First(ProgramSpecs(program, Places));

    internal static IEnumerable<string> ProgramSpecs(InstalledProgram program, IIconPlaces places)
    {
        if (!string.IsNullOrWhiteSpace(program.DisplayIcon)) yield return program.DisplayIcon!;
        if (!string.IsNullOrWhiteSpace(program.InstallLocation) && MainExe(program.Name, places.ExeFiles(program.InstallLocation!.Trim().Trim('"'))) is string exe) yield return exe + ",0";
        if (!string.IsNullOrWhiteSpace(program.UninstallCommand))
        {
            string uninstaller = ContextMenuScanner.ExtractExecutable(program.UninstallCommand!);
            string file = Path.GetFileName(uninstaller);
            // Windows' own helpers would give Windows' icon, not the program's: the Installer's saved icon below is the right one for those.
            if (Path.IsPathFullyQualified(uninstaller) && !file.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase) && !file.Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase))
                yield return uninstaller + ",0";
        }
        if (Guid.TryParse(program.KeyName, out _) && places.InstallerIcon(program.KeyName) is string saved) yield return saved;
        if (places.StartMenuShortcut(program.Name) is string shortcut) yield return shortcut;
    }

    // The main program file of an install folder: the one whose name matches the program's, else the largest that is not an uninstaller, setup, updater
    // or crash helper.
    internal static string? MainExe(string programName, IReadOnlyList<(string Path, long Bytes)> exes)
    {
        static string Key(string text) => new(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        string[] helpers = ["unins", "uninstall", "setup", "update", "crash", "helper", "report", "install"];
        var usable = exes.Where(exe => !helpers.Any(word => Path.GetFileNameWithoutExtension(exe.Path).Contains(word, StringComparison.OrdinalIgnoreCase))).ToList();
        if (usable.Count == 0) return null;
        string name = Key(programName);
        var named = usable.Where(exe => Key(Path.GetFileNameWithoutExtension(exe.Path)) is { Length: >= 3 } file && name.Length >= 3 && (name.StartsWith(file, StringComparison.Ordinal) || file.StartsWith(name, StringComparison.Ordinal))).ToList();
        return (named.Count > 0 ? named : usable).MaxBy(exe => exe.Bytes).Path;
    }

    // ----- Reading one spec -----

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint ExtractIconEx(string file, int index, IntPtr[]? large, IntPtr[]? small, uint count);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyIcon(IntPtr icon);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo { public IntPtr Icon; public int IconIndex; public uint Attributes; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref ShFileInfo info, uint size, uint flags);
    private const uint ShgfiIcon = 0x100, ShgfiLargeIcon = 0x0;

    private static readonly string[] Pictures = [".png", ".jpg", ".jpeg", ".bmp", ".gif"];

    internal static ImageSource? Load(string spec)
    {
        string text = spec.Trim();
        if (text.StartsWith("zip|", StringComparison.OrdinalIgnoreCase))
        {
            var parts = text.Split('|');
            return parts.Length == 3 ? FromZip(parts[1], parts[2]) : null;
        }
        int index = 0, comma = text.LastIndexOf(',');
        if (comma > 0 && int.TryParse(text[(comma + 1)..].Trim(), out int parsed)) { index = parsed; text = text[..comma]; }
        text = Environment.ExpandEnvironmentVariables(text.Trim().Trim('"'));
        if (!Path.IsPathFullyQualified(text) || !File.Exists(text)) return null;
        string extension = Path.GetExtension(text);
        if (Pictures.Contains(extension, StringComparer.OrdinalIgnoreCase)) return FromPicture(() => File.OpenRead(text));
        if (extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return FromShortcut(text);
        var large = new IntPtr[1];
        try
        {
            if (ExtractIconEx(text, index, large, null, 1) == 0 || large[0] == IntPtr.Zero) return null;
            var source = Imaging.CreateBitmapSourceFromHIcon(large[0], Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(32, 32));
            source.Freeze();
            return source;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or IOException or UnauthorizedAccessException or ExternalException) { return null; }
        finally { if (large[0] != IntPtr.Zero) DestroyIcon(large[0]); }
    }

    // A shortcut's own icon (no arrow: the arrow is only added on request).
    private static ImageSource? FromShortcut(string path)
    {
        var info = new ShFileInfo();
        try
        {
            if (SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<ShFileInfo>(), ShgfiIcon | ShgfiLargeIcon) == IntPtr.Zero || info.Icon == IntPtr.Zero) return null;
            var source = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(32, 32));
            source.Freeze();
            return source;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or ExternalException) { return null; }
        finally { if (info.Icon != IntPtr.Zero) DestroyIcon(info.Icon); }
    }

    // A picture decoded at most 64 px wide (the tiles are 32-38 DIP), frozen, the file closed at once.
    private static ImageSource? FromPicture(Func<Stream> open)
    {
        try
        {
            using var stream = open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            copy.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.DecodePixelWidth = 64;
            image.StreamSource = copy;
            image.EndInit();
            // Copy the decoded pixels out now, so nothing keeps the stream and the picture can be frozen and handed to the window.
            var pixels = new WriteableBitmap(image);
            pixels.Freeze();
            return pixels;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or InvalidOperationException or COMException or FileFormatException) { return null; }
    }

    private static ImageSource? FromZip(string zip, string entry)
    {
        try
        {
            if (!File.Exists(zip)) return null;
            using var archive = ZipFile.OpenRead(zip);
            var found = archive.GetEntry(entry.TrimStart('/'));
            if (found == null || found.Length > 2 << 20 || !Pictures.Contains(Path.GetExtension(found.Name), StringComparer.OrdinalIgnoreCase)) return null;
            return FromPicture(found.Open);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException) { return null; }
    }

    // ----- Choosing the right size -----

    // A browser extension's "icons" ({"16": "a.png", "48": "b.png", "128": "c.png"}): the size nearest to the tile, a larger one when two are as near.
    internal static string? BestExtensionIcon(JsonElement icons, int target = 48)
    {
        if (icons.ValueKind == JsonValueKind.String) return icons.GetString();
        if (icons.ValueKind != JsonValueKind.Object) return null;
        var sizes = icons.EnumerateObject()
            .Where(entry => entry.Value.ValueKind == JsonValueKind.String && int.TryParse(entry.Name, out _))
            .Select(entry => (Size: int.Parse(entry.Name, System.Globalization.CultureInfo.InvariantCulture), File: entry.Value.GetString() ?? ""))
            .Where(entry => entry.File.Length > 0 && Pictures.Contains(Path.GetExtension(entry.File), StringComparer.OrdinalIgnoreCase)).ToList();
        return sizes.Count == 0 ? null : sizes.OrderBy(entry => Math.Abs(entry.Size - target)).ThenByDescending(entry => entry.Size).First().File.TrimStart('/');
    }

    // A Store app's logo (the manifest names "Assets\Square44x44Logo.png"; the files on disk carry the size: ".scale-200.png", ".targetsize-48.png",
    // "_altform-unplated" for the one without a colored plate). Picks the file nearest to the tile, preferring the unplated one; null when none exists.
    // nominal = the logo's size at scale 100 (44 for the list logo, 50 for the Store logo).
    internal static string? BestStoreLogo(string folder, string relative, int nominal, int target = 48, IEnumerable<string>? filesForTests = null)
    {
        string full = Path.Combine(folder, relative);
        string directory = Path.GetDirectoryName(full) ?? folder, stem = Path.GetFileNameWithoutExtension(full), extension = Path.GetExtension(full);
        IEnumerable<string> files;
        try { files = filesForTests ?? (Directory.Exists(directory) ? Directory.EnumerateFiles(directory, stem + "*" + extension).Select(path => Path.GetFileName(path)!).ToList() : []); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        (string File, int Size, bool Unplated)? best = null;
        foreach (string file in files)
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (!name.StartsWith(stem, StringComparison.OrdinalIgnoreCase) || !Path.GetExtension(file).Equals(extension, StringComparison.OrdinalIgnoreCase)) continue;
            string qualifiers = name[stem.Length..].ToLowerInvariant();
            if (qualifiers.Contains("contrast-", StringComparison.Ordinal) || qualifiers.Contains("lightunplated", StringComparison.Ordinal)) continue;   // high-contrast and light-theme copies
            int size = nominal;
            var target_ = System.Text.RegularExpressions.Regex.Match(qualifiers, @"targetsize-(\d+)");
            var scale = System.Text.RegularExpressions.Regex.Match(qualifiers, @"scale-(\d+)");
            if (target_.Success) size = int.Parse(target_.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            else if (scale.Success) size = nominal * int.Parse(scale.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) / 100;
            else if (qualifiers.Length > 0 && !qualifiers.Contains("altform-unplated", StringComparison.Ordinal)) continue;
            bool unplated = qualifiers.Contains("altform-unplated", StringComparison.Ordinal);
            if (best is not { } current
                || Math.Abs(size - target) < Math.Abs(current.Size - target)
                || Math.Abs(size - target) == Math.Abs(current.Size - target) && (unplated && !current.Unplated || unplated == current.Unplated && size > current.Size))
                best = (file, size, unplated);
        }
        return best is { } chosen ? Path.Combine(directory, chosen.File) : null;
    }

    // Soft tile colors, all in the blue-to-violet range: never the risk colors (green, amber) and never anything near the one Hush red.
    private static readonly Brush[] Tiles = new[] { "#5B8DEF", "#7C6CF2", "#3FA9D9", "#8A7FD8", "#4F8FC7", "#6C7FE4", "#5A9FD6", "#9A86E8" }
        .Select(hex => { var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); brush.Freeze(); return (Brush)brush; }).ToArray();

    // The same name always gets the same color (a stable hash, not string.GetHashCode, which changes per run).
    internal static Brush TileFor(string name)
    {
        uint hash = 2166136261;
        foreach (char letter in name.ToUpperInvariant()) hash = (hash ^ letter) * 16777619;
        return Tiles[hash % (uint)Tiles.Length];
    }
}

// The real places: folders, Windows Installer's saved icons and the Start menus of this account and of all users.
internal sealed class RealIconPlaces : IIconPlaces
{
    private Dictionary<string, string>? shortcuts;
    private readonly object gate = new();

    public IReadOnlyList<(string Path, long Bytes)> ExeFiles(string folder)
    {
        try
        {
            if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder)) return [];
            return new DirectoryInfo(folder).EnumerateFiles("*.exe", SearchOption.TopDirectoryOnly).Take(200).Select(file => (file.FullName, file.Length)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return []; }
    }

    // Windows Installer keeps products under a "packed" code (each group of the GUID reversed); its ProductIcon value names the saved icon file.
    public string? InstallerIcon(string productCode)
    {
        string? packed = Packed(productCode);
        if (packed == null) return null;
        foreach (string key in new[] { $@"HKCU\Software\Microsoft\Installer\Products\{packed}", $@"HKLM\SOFTWARE\Classes\Installer\Products\{packed}" })
        {
            try
            {
                using var products = RegistryPaths.Open(key);
                if (products?.GetValue("ProductIcon") is string icon && icon.Length > 0) return icon;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        return null;
    }

    internal static string? Packed(string productCode)
    {
        if (!Guid.TryParse(productCode, out var guid)) return null;
        string n = guid.ToString("N").ToUpperInvariant();
        static string Reverse(string text) => new(text.Reverse().ToArray());
        string tail = string.Concat(Enumerable.Range(0, 8).Select(i => Reverse(n.Substring(16 + i * 2, 2))));
        return Reverse(n[..8]) + Reverse(n[8..12]) + Reverse(n[12..16]) + tail;
    }

    public string? StartMenuShortcut(string name)
    {
        lock (gate)
        {
            if (shortcuts == null)
            {
                shortcuts = new(StringComparer.OrdinalIgnoreCase);
                foreach (var special in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
                {
                    try
                    {
                        string root = Environment.GetFolderPath(special);
                        if (root.Length == 0 || !Directory.Exists(root)) continue;
                        foreach (string link in Directory.EnumerateFiles(root, "*.lnk", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 4 }))
                            shortcuts.TryAdd(Path.GetFileNameWithoutExtension(link), link);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
                }
            }
            return shortcuts.GetValueOrDefault(name.Trim());
        }
    }
}
