using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Hush;

// Updating a program to its maker's newer release (owner, December 15, 2026: "don't send me to the maker's page, just make the update"; owner's pick:
// "Through Windows' installer"). Windows' app installer catalog can trail the maker by days. For a program the catalog downloads from the maker's own public
// release page, Hush takes the catalog's own install recipe for the version it has (its manifest files), changes only the version, the download address
// (the same file in the maker's newer release) and that file's checksum (the one the maker's release page publishes), and lets Windows' app installer
// install it the normal way; the installer checks the download against that checksum before it runs anything. The recipe is refused (nothing installs)
// whenever it holds anything Hush cannot carry over with certainty: a file the newer release does not have, an installer address elsewhere, a product
// code, or the old version anywhere else. Windows' app installer installs from a recipe on this PC only while its administrator setting
// "LocalManifestFiles" is on: Hush turns it on just for the install and always puts it back, so this needs administrator mode.
internal static class MakerInstall
{
    // Test seam: the anonymous reads (the catalog's recipe, the release's file list).
    internal static Func<string, CancellationToken, Task<string?>> Fetch = FetchAsync;

    private const string CatalogRoot = "https://raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests/";
    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Hush");
        return client;
    }

    private static async Task<string?> FetchAsync(string url, CancellationToken token)
    {
        try
        {
            using var response = await Client.GetAsync(url, token);
            return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(token) : null;
        }
        catch (HttpRequestException) { return null; }
        catch (TaskCanceledException) when (!token.IsCancellationRequested) { return null; }
    }

    // The catalog's folder for one version of a program: manifests/<first letter>/<id, one folder per dotted part>/<version>/.
    internal static string CatalogFolder(string id, string version) => CatalogRoot + char.ToLowerInvariant(id[0]) + "/" + id.Replace('.', '/') + "/" + version + "/";

    // The release's files and their checksums, from the release page's public description ({"assets":[{"name":..,"digest":"sha256:.."}]}).
    internal static Dictionary<string, string> ParseAssets(string json)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return files;
            foreach (var asset in assets.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                string digest = asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";
                if (name.Length > 0 && Regex.IsMatch(digest, "^sha256:[0-9a-fA-F]{64}$")) files[name] = digest[7..].ToUpperInvariant();
            }
        }
        catch (JsonException) { files.Clear(); }
        return files;
    }

    // The one line the version and language files of the newer recipe change: the version.
    internal static string WithVersion(string yaml, string version, out bool changed)
    {
        bool found = false;
        var lines = yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(line =>
        {
            if (!line.StartsWith("PackageVersion:", StringComparison.Ordinal)) return line;
            found = true;
            return "PackageVersion: " + version;
        }).ToList();
        changed = found;
        return string.Join("\n", lines);
    }

    // The installer recipe for the newer release, or null with the plain reason it cannot be carried over.
    internal static string? RewriteInstaller(string yaml, MakerReleases source, string newTag, IReadOnlyDictionary<string, string> files, out string refusal)
    {
        refusal = "";
        string oldVersion = source.CatalogVersion;
        string? newVersion = source.VersionOf(newTag);
        if (newVersion == null) { refusal = "the maker's release is not shaped like the catalog's"; return null; }
        string oldTag = source.TagPrefix + oldVersion + source.TagSuffix;
        string page = $"https://github.com/{source.Owner}/{source.Repo}/releases/download/";
        var output = new List<string>();
        string? pendingSum = null;
        int addresses = 0;
        foreach (string raw in yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            string trimmed = raw.TrimStart(' ', '-').TrimEnd();
            string indent = raw[..(raw.Length - raw.TrimStart(' ', '-').Length)];
            if (trimmed.StartsWith("ProductCode:", StringComparison.Ordinal) || trimmed.StartsWith("AppsAndFeaturesEntries:", StringComparison.Ordinal))
            { refusal = "its installer records a product code for each version"; return null; }
            if (trimmed.StartsWith("ReleaseDate:", StringComparison.Ordinal)) continue;
            if (trimmed.StartsWith("PackageVersion:", StringComparison.Ordinal)) { output.Add(indent + "PackageVersion: " + newVersion); continue; }
            if (trimmed.StartsWith("InstallerUrl:", StringComparison.Ordinal))
            {
                if (pendingSum != null) { refusal = "its recipe lists a download without its checksum"; return null; }
                string url = trimmed["InstallerUrl:".Length..].Trim();
                if (!url.StartsWith(page + oldTag + "/", StringComparison.OrdinalIgnoreCase)) { refusal = "it downloads from somewhere other than the maker's release page"; return null; }
                string file = Uri.UnescapeDataString(url[(page.Length + oldTag.Length + 1)..]);
                string newFile = file.Replace(oldVersion, newVersion, StringComparison.Ordinal);
                if (!files.TryGetValue(newFile, out var sum)) { refusal = "the maker's newer release does not have the same file (" + newFile + ")"; return null; }
                output.Add(indent + "InstallerUrl: " + page + Uri.EscapeDataString(newTag) + "/" + Uri.EscapeDataString(newFile));
                pendingSum = sum; addresses++;
                continue;
            }
            if (trimmed.StartsWith("InstallerSha256:", StringComparison.Ordinal))
            {
                if (pendingSum == null) { refusal = "its recipe lists a checksum before its download"; return null; }
                output.Add(indent + "InstallerSha256: " + pendingSum);
                pendingSum = null;
                continue;
            }
            if (trimmed.StartsWith("RelativeFilePath:", StringComparison.Ordinal)) { output.Add(raw.Replace(oldVersion, newVersion, StringComparison.Ordinal)); continue; }
            if (raw.Contains(oldVersion, StringComparison.Ordinal)) { refusal = "its recipe names the old version in a place Hush cannot change safely"; return null; }
            output.Add(raw);
        }
        if (pendingSum != null || addresses == 0) { refusal = "its recipe has no download Hush can carry over"; return null; }
        return string.Join("\n", output);
    }

    // The catalog recipe of the version the catalog has, carried over to the maker's newer release: (file name, text) per manifest file, or a refusal.
    internal static async Task<(List<(string File, string Text)>? Files, string Refusal)> NewerRecipeAsync(string id, MakerReleases source, string newTag, CancellationToken token)
    {
        string folder = CatalogFolder(id, source.CatalogVersion);
        string? versionFile = await Fetch(folder + id + ".yaml", token);
        if (versionFile == null) return (null, "Windows' app installer catalog did not give its install recipe");
        string locale = Regex.Match(versionFile, @"(?m)^DefaultLocale:\s*(\S+)").Groups[1].Value;
        if (!Regex.IsMatch(locale, @"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$")) return (null, "the catalog's recipe has no language file");
        string? localeFile = await Fetch(folder + id + ".locale." + locale + ".yaml", token);
        string? installerFile = await Fetch(folder + id + ".installer.yaml", token);
        if (localeFile == null || installerFile == null) return (null, "Windows' app installer catalog did not give its whole install recipe");
        string? assetsJson = await Fetch($"https://api.github.com/repos/{source.Owner}/{source.Repo}/releases/tags/{Uri.EscapeDataString(newTag)}", token);
        var files = assetsJson == null ? [] : ParseAssets(assetsJson);
        if (files.Count == 0) return (null, "the maker's release page did not list its files and checksums");
        string? installer = RewriteInstaller(installerFile, source, newTag, files, out string refusal);
        if (installer == null) return (null, refusal);
        string newVersion = source.VersionOf(newTag)!;
        string versionText = WithVersion(versionFile, newVersion, out bool v), localeText = WithVersion(localeFile, newVersion, out bool l);
        if (!v || !l) return (null, "the catalog's recipe has no version line");
        return ([(id + ".yaml", versionText), (id + ".locale." + locale + ".yaml", localeText), (id + ".installer.yaml", installer)], "");
    }

    // Writes the recipe into a folder: the administrator-only staging folder when Hush is elevated (an elevated install never reads a file other programs
    // can change), else a new folder of the person's own. Returns the folder.
    internal static string WriteRecipe(IReadOnlyList<(string File, string Text)> recipe, bool elevated)
    {
        string root = elevated
            ? AdminOnlyDirectory.Ensure(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Hush", "Maker updates"))
            : Directory.CreateDirectory(Path.Combine(CleanupEngine.DataDirectory, "Maker updates")).FullName;
        string folder = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
        foreach (var (file, text) in recipe)
        {
            if (file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new IOException("A recipe file name is not usable.");
            File.WriteAllText(Path.Combine(folder, file), text);
        }
        return folder;
    }

    internal static void Remove(string? folder)
    {
        if (folder == null) return;
        try { Directory.Delete(folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a staging folder left behind is cleaned the next time */ }
    }

    // Whether Windows' app installer may install from a recipe on this PC ("settings export" -> adminSettings.LocalManifestFiles); null when unknown.
    internal static bool? LocalRecipesAllowed(string export)
    {
        try
        {
            using var document = JsonDocument.Parse(export[export.IndexOf('{', StringComparison.Ordinal)..]);
            return document.RootElement.TryGetProperty("adminSettings", out var admin) && admin.TryGetProperty("LocalManifestFiles", out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.GetBoolean() : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentOutOfRangeException) { return null; }
    }
}
