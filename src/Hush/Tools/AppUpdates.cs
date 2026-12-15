using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace Hush;

// ----- Software updates: what Windows' app installer knows (Phase 8, December 14, 2026) -----
// Researched December 14, 2026 on the app installer 1.30 (its own documentation and a read-only run on a real PC): the listing commands print only
// tables (no structured output), so Hush reads every table they print. "upgrade" lists what has a newer version; a second table lists programs that
// "require explicit targeting" (they normally update themselves); pinned programs show only with --include-pinned, and "pin list" says which ones they
// are. "list" shows every installed program, with an id only when the installer could match it to its catalog; the rest are looked up by name with
// "search --name". "show" prints the catalog's "Release Notes" for the newest version, which is the only place the what's-new text comes from.

// Ready: an ordinary update. ByName: the installer could not match the program, Hush found one with the same name in its catalog (check it first).
// HeldBack: pinned in the app installer, so Hush leaves it. OwnUpdater: the catalog says it normally updates itself (Hush can still update it).
// MakerOnly: the catalog has no newer version yet, but the maker's own release page does; Hush shows it and links to that page, it never installs it.
internal enum UpdateKind { Ready, ByName, HeldBack, OwnUpdater, MakerOnly }

internal sealed record AppUpdate(string Name, string Id, string Version, string Available, string Source, UpdateKind Kind = UpdateKind.Ready);

// One installed program as "list" shows it. Matched = the installer knows it from its catalog (its id is not a local ARP/MSIX entry).
internal sealed record InstalledApp(string Name, string Id, string Version, string Available, string Source)
{
    internal bool Matched => Source.Length > 0 && !Id.StartsWith(@"ARP\", StringComparison.OrdinalIgnoreCase) && !Id.StartsWith(@"MSIX\", StringComparison.OrdinalIgnoreCase);
}

// What the maker wrote about the new version (the catalog's release notes), line by line; empty = the maker said nothing.
internal sealed record UpdateNotes(IReadOnlyList<string> Lines)
{
    internal string First => Lines.Count == 0 ? "" : Lines[0].Length > 110 ? Lines[0][..107].TrimEnd() + "…" : Lines[0];
}

// How one install went: Ok only when the installer said so; RestartNeeded when Windows must restart to finish. Message is one plain line.
internal sealed record UpdateResult(bool Ok, string Message, bool RestartNeeded = false);

internal interface ISoftwareUpdater
{
    bool Available { get; }
    Task<IReadOnlyList<AppUpdate>> ListAsync(CancellationToken token);
    Task<UpdateResult> UpdateAsync(AppUpdate update, CancellationToken token);
    // Every installed program (for "Already up to date" and for the ones the installer could not match). Empty when it cannot be read.
    Task<IReadOnlyList<InstalledApp>> InstalledAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<InstalledApp>>([]);
    // An unmatched program looked up by its name in the catalog: an update only when exactly one catalog program has the same name and a newer version.
    Task<AppUpdate?> FindByNameAsync(InstalledApp app, CancellationToken token) => Task.FromResult<AppUpdate?>(null);
    Task<UpdateNotes?> NotesAsync(AppUpdate update, CancellationToken token) => Task.FromResult<UpdateNotes?>(null);
    // The version installed now (asked again after an install). Null = it could not be read.
    Task<string?> VersionNowAsync(AppUpdate update, CancellationToken token) => Task.FromResult<string?>(null);
    // Where the catalog's program comes from, when that is its maker's own public release page. Null = not known, or another kind of download.
    Task<MakerReleases?> MakerReleasesAsync(string id, CancellationToken token) => Task.FromResult<MakerReleases?>(null);
    // Installs the maker's newer release through Windows' app installer, from the catalog's own recipe carried over (MakerInstall). Administrator mode only.
    Task<UpdateResult> UpdateFromMakerAsync(AppUpdate update, MakerReleases source, string newTag, CancellationToken token) =>
        Task.FromResult(new UpdateResult(false, "Updating from the maker's own release is not available here."));
}

// The maker's own release page (owner's pick, December 15, 2026: "Show + link to maker"). Windows' app installer catalog can trail the maker by days (seen
// on December 15, 2026: the catalog's newest was 0.174.0 while the maker's page had 0.177.4), so for programs the catalog downloads from a public release
// page Hush also reads that page's newest stable release, anonymously, and only SHOWS it with a link; Update still installs the newest the catalog has.
// A release counts only when its tag is shaped exactly like the catalog's own tag (same text before and after the version, so a page that also releases
// other things never gives a wrong version) and its version is a plain dotted number newer than the catalog's and the installed one.
internal sealed record MakerReleases(string Owner, string Repo, string TagPrefix, string TagSuffix, string CatalogVersion)
{
    internal string Page => $"https://github.com/{Owner}/{Repo}/releases/latest";

    // The version a release tag carries for this program; null when the tag belongs to something else or is not a plain version.
    internal string? VersionOf(string tag)
    {
        if (tag.Length <= TagPrefix.Length + TagSuffix.Length || !tag.StartsWith(TagPrefix, StringComparison.OrdinalIgnoreCase) || !tag.EndsWith(TagSuffix, StringComparison.OrdinalIgnoreCase)) return null;
        string version = tag[TagPrefix.Length..(tag.Length - TagSuffix.Length)];
        return UpdateWords.Compare(version, version) == 0 && char.IsDigit(version[0]) ? version : null;
    }

    // From "show": the catalog's newest version and its installer or release notes address on a public release page. Null when there is none, or when the
    // version cannot be found once in the tag (then Hush cannot tell which releases are this program's).
    internal static MakerReleases? Parse(string output)
    {
        var lines = output.Replace("\r", "", StringComparison.Ordinal).Split('\n');
        string version = lines.FirstOrDefault(line => line.StartsWith("Version:", StringComparison.Ordinal))?["Version:".Length..].Trim() ?? "";
        if (version.Length == 0 || UpdateWords.Compare(version, version) != 0) return null;
        foreach (string line in lines)
        {
            var found = Regex.Match(line.Trim(), @"^(?:Installer|Release Notes) Url:\s*https://github\.com/([A-Za-z0-9][A-Za-z0-9-]{0,38})/([A-Za-z0-9._-]{1,100})/releases/(?:download|tag)/([^/\s?#]+)", RegexOptions.IgnoreCase);
            if (!found.Success) continue;
            string tag = Uri.UnescapeDataString(found.Groups[3].Value);
            int at = tag.IndexOf(version, StringComparison.OrdinalIgnoreCase);
            if (at < 0 || tag.IndexOf(version, at + 1, StringComparison.OrdinalIgnoreCase) >= 0) continue;
            string prefix = tag[..at], suffix = tag[(at + version.Length)..];
            if (prefix.Length > 0 && (char.IsDigit(prefix[^1]) || prefix[^1] == '.')) continue;
            if (suffix.Length > 0 && (char.IsDigit(suffix[0]) || suffix[0] == '.')) continue;
            return new MakerReleases(found.Groups[1].Value, found.Groups[2].Value, prefix, suffix, version);
        }
        return null;
    }
}

internal interface IMakerReleaseReader
{
    // The tag of the newest stable release on the maker's page; null when it cannot be read.
    Task<string?> LatestTagAsync(MakerReleases source, CancellationToken token);
}

// Reads where the page's "latest release" address points to (one anonymous HEAD request, no sign-in, nothing about this PC is sent).
internal sealed class WebMakerReleaseReader : IMakerReleaseReader
{
    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        // The client owns its handler for the life of Hush; the handler is closed again only if building the client fails.
        HttpClientHandler? own = new() { AllowAutoRedirect = false };
        HttpClient client;
        try { client = new HttpClient(own, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(12) }; own = null; }
        finally { own?.Dispose(); }
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Hush");
        return client;
    }

    public async Task<string?> LatestTagAsync(MakerReleases source, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, source.Page);
        try
        {
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            return (int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is Uri to ? TagFrom(source, to) : null;
        }
        catch (HttpRequestException) { return null; }
        catch (TaskCanceledException) when (!token.IsCancellationRequested) { return null; }   // the page took too long
    }

    // ".../{owner}/{repo}/releases/tag/{tag}" on the same page; anything else (a renamed page, a sign-in page) gives nothing.
    internal static string? TagFrom(MakerReleases source, Uri to)
    {
        string path = to.IsAbsoluteUri ? (to.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ? to.AbsolutePath : "") : to.OriginalString;
        var found = Regex.Match(path, $"^/{Regex.Escape(source.Owner)}/{Regex.Escape(source.Repo)}/releases/tag/([^/?#]+)$", RegexOptions.IgnoreCase);
        return found.Success ? Uri.UnescapeDataString(found.Groups[1].Value) : null;
    }
}

internal static class UpdateWords
{
    // The app installer's documented return codes, each as one plain line (its own list, checked December 14, 2026).
    internal const int RestartToFinish = unchecked((int)0x8A150109), RestartFirst = unchecked((int)0x8A15010A), InUse = unchecked((int)0x8A150101),
        InUseByOther = unchecked((int)0x8A150111), NotApplicable = unchecked((int)0x8A15002B), NotNewer = unchecked((int)0x8A15004F),
        OtherInstaller = unchecked((int)0x8A15008E), Cancelled = unchecked((int)0x8A15010C), ContactSupport = unchecked((int)0x8A150108),
        Busy = unchecked((int)0x8A150102), DiskFull = unchecked((int)0x8A150105), NoNetwork = unchecked((int)0x8A150107), Policy = unchecked((int)0x8A15010F),
        PolicyGeneral = unchecked((int)0x8A15003A), MissingDependency = unchecked((int)0x8A150104), Pinned = unchecked((int)0x8A150068);

    internal static string Of(int code) => code switch
    {
        RestartToFinish => "Restart Windows to finish this update.",
        RestartFirst => "Windows needs a restart first. Restart, then try again.",
        InUse or InUseByOther => "The program is open, so it could not be replaced. Close it, then try again.",
        NotApplicable or NotNewer => "Its installer says this is already the newest version it has.",
        OtherInstaller => "The new version uses a different kind of installer. Remove the program, then install the new version yourself.",
        Cancelled or ContactSupport => "Its installer needs you. Open the program or its own setup to update it.",
        Busy => "Another install is running. Try again when it ends.",
        DiskFull => "There is not enough free space on the drive.",
        NoNetwork => "It needs the internet, and the connection is down.",
        Policy or PolicyGeneral => "A policy on this PC blocks this install.",
        MissingDependency => "Something it needs is missing from Windows.",
        Pinned => "It is held back in Windows' app installer.",
        int.MinValue => "It took too long and was stopped.",
        _ => $"Its installer failed (code 0x{code:X8}).",
    };

    // Compares two versions by their numbers ("1.21.442" < "1.22.0"); null when either is not a plain dotted number (a date, "Unknown").
    internal static int? Compare(string a, string b)
    {
        static long[]? Parts(string text)
        {
            text = text.Trim();
            if (!Regex.IsMatch(text, @"^v?\d+(\.\d+)*$", RegexOptions.IgnoreCase)) return null;
            var parts = Regex.Matches(text, @"\d+").Select(match => long.TryParse(match.Value, out long n) ? n : -1).ToArray();
            return parts.Any(n => n < 0) ? null : parts;
        }
        if (Parts(a) is not { } x || Parts(b) is not { } y) return null;
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            long left = i < x.Length ? x[i] : 0, right = i < y.Length ? y[i] : 0;
            if (left != right) return left.CompareTo(right);
        }
        return 0;
    }

    // A program's name without the parts that differ between its entry and its catalog name: the architecture in brackets and a trailing version
    // ("Bevel EQ 1.3.0" -> "Bevel EQ", "Guitar version 4.0.1" -> "Guitar").
    internal static string BareName(string name)
    {
        string bare = Regex.Replace(name, @"\s*\((x64|x86|64-bit|32-bit|arm64)\)\s*", " ", RegexOptions.IgnoreCase);
        bare = Regex.Replace(bare, @"\s+(version\s+)?v?\d+(\.\d+)+\s*$", "", RegexOptions.IgnoreCase);
        return bare.Trim();
    }

    // Letters and digits only, lower case: the key two names are compared by.
    internal static string Key(string name) => new(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}

// One table the app installer printed: the line above it (a title such as "require explicit targeting") and its rows (column name -> text).
internal sealed record WingetTable(string Title, IReadOnlyList<IReadOnlyDictionary<string, string>> Rows);

internal sealed class WingetUpdater : ISoftwareUpdater
{
    private static string? Exe => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\winget.exe") is var path && File.Exists(path) ? path : null;
    public bool Available => Exe != null;
    private const string Quiet = "--accept-source-agreements --disable-interactivity";

    public async Task<IReadOnlyList<AppUpdate>> ListAsync(CancellationToken token)
    {
        var listing = Runner($"upgrade --include-unknown --include-pinned {Quiet}", token, TimeSpan.FromMinutes(3));
        var pins = Runner($"pin list {Quiet}", token, TimeSpan.FromMinutes(1));
        var (code, output) = await listing;
        if (code == int.MinValue) throw new IOException("Windows' app installer did not answer in time.");
        var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try { var (_, pinOutput) = await pins; foreach (var row in ParseTables(pinOutput).SelectMany(table => table.Rows)) if (Cell(row, "Id") is { Length: > 0 } id) pinned.Add(id); }
        catch (IOException) { }   // no pin list: nothing is marked held back
        return ParseTable(output).Select(update => pinned.Contains(update.Id) ? update with { Kind = UpdateKind.HeldBack } : update).ToList();
    }

    public async Task<IReadOnlyList<InstalledApp>> InstalledAsync(CancellationToken token)
    {
        var (code, output) = await Runner($"list {Quiet}", token, TimeSpan.FromMinutes(3));
        if (code == int.MinValue) return [];
        return ParseTables(output).Take(1).SelectMany(table => table.Rows)
            .Select(row => new InstalledApp(Cell(row, "Name"), Cell(row, "Id"), Cell(row, "Version"), Cell(row, "Available"), Cell(row, "Source")))
            .Where(app => app.Name.Length > 0 && app.Id.Length > 0).ToList();
    }

    public async Task<AppUpdate?> FindByNameAsync(InstalledApp app, CancellationToken token)
    {
        string bare = UpdateWords.BareName(app.Name);
        if (UpdateWords.Key(bare).Length < 3 || bare.Contains('"', StringComparison.Ordinal)) return null;
        var (code, output) = await Runner($"search --name \"{bare}\" --source winget {Quiet}", token, TimeSpan.FromSeconds(40));
        return code == int.MinValue ? null : PickByName(app, ParseTables(output));
    }

    // The one catalog program with the same name (compared without version and architecture) and a newer version; null when none or more than one.
    internal static AppUpdate? PickByName(InstalledApp app, IReadOnlyList<WingetTable> tables)
    {
        string key = UpdateWords.Key(UpdateWords.BareName(app.Name));
        var same = tables.Take(1).SelectMany(table => table.Rows).Where(row => UpdateWords.Key(UpdateWords.BareName(Cell(row, "Name"))) == key && Cell(row, "Id").Length > 0)
            .GroupBy(row => Cell(row, "Id"), StringComparer.OrdinalIgnoreCase).ToList();
        if (same.Count != 1) return null;
        var row = same[0].First();
        string newest = Cell(row, "Version");
        return UpdateWords.Compare(newest, app.Version) > 0 ? new AppUpdate(app.Name, Cell(row, "Id"), app.Version, newest, "winget", UpdateKind.ByName) : null;
    }

    public async Task<UpdateNotes?> NotesAsync(AppUpdate update, CancellationToken token)
    {
        if (!SafeId(update.Id)) return null;
        var (code, output) = await Runner($"show --id \"{update.Id}\" --exact {Quiet}", token, TimeSpan.FromSeconds(40));
        return code == int.MinValue ? null : ParseNotes(output);
    }

    public async Task<MakerReleases?> MakerReleasesAsync(string id, CancellationToken token)
    {
        if (!SafeId(id)) return null;
        var (code, output) = await Runner($"show --id \"{id}\" --exact {Quiet}", token, TimeSpan.FromSeconds(40));
        return code == int.MinValue ? null : MakerReleases.Parse(output);
    }

    // The "Release Notes:" block of "show": its indented lines, without headings, bullets and links; an empty list when the maker wrote none.
    internal static UpdateNotes ParseNotes(string output)
    {
        var lines = output.Replace("\r", "", StringComparison.Ordinal).Split('\n');
        int start = Array.FindIndex(lines, line => line.StartsWith("Release Notes:", StringComparison.Ordinal));
        var notes = new List<string>();
        if (start < 0) return new UpdateNotes(notes);
        void Add(string raw)
        {
            string text = Regex.Replace(raw.Trim(), @"^([-*•#]+|\d+[.)])\s*", "").Trim();
            text = Regex.Replace(text, @"\[([^\]]+)\]\([^)]+\)", "$1");   // [words](link) -> words
            if (text.Length < 3 || text.EndsWith(':') || Regex.IsMatch(text, @"^https?://", RegexOptions.IgnoreCase)
                || Regex.IsMatch(text, @"^(what'?s new|changes|changelog|remarks|release notes|new features|bug fixes|fixes|improvements)$", RegexOptions.IgnoreCase)) return;
            notes.Add(text);
        }
        Add(lines[start]["Release Notes:".Length..]);
        foreach (string line in lines.Skip(start + 1))
        {
            if (line.Length == 0) continue;
            if (!char.IsWhiteSpace(line[0]) || notes.Count == 12) break;   // the next field ("Release Notes Url:", "Tags:")
            Add(line);
        }
        return new UpdateNotes(notes);
    }

    public async Task<string?> VersionNowAsync(AppUpdate update, CancellationToken token)
    {
        string arguments;
        if (update.Kind == UpdateKind.ByName) { if (update.Name.Contains('"', StringComparison.Ordinal)) return null; arguments = $"list --name \"{update.Name}\" --exact {Quiet}"; }
        else { if (!SafeId(update.Id)) return null; arguments = $"list --id \"{update.Id}\" --exact {Quiet}"; }
        var (code, output) = await Runner(arguments, token, TimeSpan.FromMinutes(1));
        if (code == int.MinValue) return null;
        var rows = ParseTables(output).Take(1).SelectMany(table => table.Rows).ToList();
        return rows.Count > 0 && Cell(rows[0], "Version") is { Length: > 0 } version ? version : null;
    }

    public async Task<UpdateResult> UpdateAsync(AppUpdate update, CancellationToken token)
    {
        if (!SafeId(update.Id)) return new(false, "Its id is unusual, so Hush does not pass it on.");
        // A program matched by name is installed from the catalog over the one on the PC (the person said it is the same program).
        string verb = update.Kind == UpdateKind.ByName ? "install" : "upgrade";
        string arguments = $"{verb} --id \"{update.Id}\" --exact --silent --accept-package-agreements {Quiet}";
        var (code, _) = await Runner(arguments, token, TimeSpan.FromMinutes(20));
        // A program installed for the person's own account cannot be changed by an administrator process (0x8A15007D). Hush then runs the same update as the
        // person, with normal rights (owner, November 20, 2026).
        if (code == AdminContextRefused && IsElevated())
        {
            try { (code, _) = await UserRunner(Exe ?? throw new IOException("Windows app installer is not on this PC."), arguments, token, TimeSpan.FromMinutes(20)); }
            catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception) { return new(false, "Not updated: it is installed for your account only, and Hush could not run the update as you (" + ex.Message + ")."); }
        }
        if (code == 0) return new(true, $"Updated to {update.Available}.");
        return new(false, UpdateWords.Of(code), RestartNeeded: code == UpdateWords.RestartToFinish);
    }

    // The maker's newer release (owner's pick "Through Windows' installer", December 15, 2026; see MakerInstall). The catalog's recipe is carried over and
    // checked first; "install from a recipe on this PC" is turned on only if it was off, for this one install, and always turned off again; each step is logged.
    public async Task<UpdateResult> UpdateFromMakerAsync(AppUpdate update, MakerReleases source, string newTag, CancellationToken token)
    {
        if (!SafeId(update.Id)) return new(false, "Its id is unusual, so Hush does not pass it on.");
        if (!IsElevated()) return new(false, "Updating from the maker's own release needs administrator mode.");
        string newVersion = source.VersionOf(newTag) ?? update.Available;
        var (recipe, refusal) = await MakerInstall.NewerRecipeAsync(update.Id, source, newTag, token);
        if (recipe == null) return new(false, "Not updated: " + refusal + ". Windows' app installer will offer it once its list has the new version.");
        string? folder = null, userFolder = null;
        bool turnedOn = false;
        static string Install(string dir) => $"install --manifest \"{dir}\" --silent --accept-package-agreements {Quiet}";
        try
        {
            folder = MakerInstall.WriteRecipe(recipe, elevated: true);
            var (_, export) = await Runner("settings export", token, TimeSpan.FromSeconds(30));
            if (MakerInstall.LocalRecipesAllowed(export) != true)
            {
                var (setCode, _) = await Runner("settings --enable LocalManifestFiles", CancellationToken.None, TimeSpan.FromSeconds(30));
                if (setCode != 0) return new(false, "Not updated: Windows' app installer did not allow installing from a recipe on this PC.");
                turnedOn = true;
                CareTools.Log("maker-update", new { step = "allowed install from a recipe on this PC", id = update.Id });
            }
            var (code, _) = await Runner(Install(folder), CancellationToken.None, TimeSpan.FromMinutes(20));
            if (code == AdminContextRefused)
            {
                // Installed for the person's own account: the same install runs as the person, from a copy of the recipe in their own folder.
                userFolder = MakerInstall.WriteRecipe(recipe, elevated: false);
                (code, _) = await UserRunner(Exe ?? throw new IOException("Windows app installer is not on this PC."), Install(userFolder), CancellationToken.None, TimeSpan.FromMinutes(20));
            }
            CareTools.Log("maker-update", new { step = "installed", id = update.Id, from = update.Version, to = newVersion, code });
            if (code == 0) return new(true, $"Updated to {newVersion} from the maker's release.");
            return new(false, UpdateWords.Of(code), RestartNeeded: code == UpdateWords.RestartToFinish);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return new(false, "Not updated: " + ex.Message); }
        finally
        {
            if (turnedOn)
            {
                var (offCode, _) = await Runner("settings --disable LocalManifestFiles", CancellationToken.None, TimeSpan.FromSeconds(30));
                CareTools.Log("maker-update", new { step = offCode == 0 ? "turned install from a recipe off again" : "could not turn install from a recipe off again", id = update.Id, code = offCode });
            }
            MakerInstall.Remove(folder);
            MakerInstall.Remove(userFolder);
        }
    }

    private static bool SafeId(string id) => Regex.IsMatch(id, @"^[A-Za-z0-9._+\-]{2,128}$");

    // The update tables of "upgrade": the first holds ordinary updates; one titled "require explicit targeting" holds programs that update themselves.
    internal static List<AppUpdate> ParseTable(string output)
    {
        var updates = new List<AppUpdate>();
        foreach (var table in ParseTables(output))
        {
            var kind = table.Title.Contains("explicit", StringComparison.OrdinalIgnoreCase) ? UpdateKind.OwnUpdater : UpdateKind.Ready;
            foreach (var row in table.Rows)
            {
                string id = Cell(row, "Id"), available = Cell(row, "Available");
                if (id.Length == 0 || id.Contains(' ', StringComparison.Ordinal) || available.Length == 0) continue;
                updates.Add(new(Cell(row, "Name"), id, Cell(row, "Version"), available, Cell(row, "Source"), kind));
            }
        }
        return updates;
    }

    // Every table in the output: a header line, a line of dashes, rows until a blank or summary line. Columns are cut where the header's words start.
    internal static List<WingetTable> ParseTables(string output)
    {
        var lines = output.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal).Split('\n').Select(line => line.TrimEnd()).ToList();
        var tables = new List<WingetTable>();
        for (int i = 1; i < lines.Count; i++)
        {
            if (!Regex.IsMatch(lines[i].Trim(), @"^-{10,}$")) continue;
            string header = lines[i - 1];
            var columns = Regex.Matches(header, @"\S+").Select(match => (Name: match.Value, Start: match.Index)).ToList();
            if (columns.Count < 2 || columns[0].Start > 2) continue;
            string title = "";
            for (int back = i - 2; back >= 0; back--) { if (lines[back].Trim().Length == 0) continue; title = lines[back].Trim(); break; }
            var rows = new List<IReadOnlyDictionary<string, string>>();
            int r = i + 1;
            for (; r < lines.Count; r++)
            {
                string line = lines[r];
                if (line.Trim().Length == 0 || line.Length <= columns[1].Start || Regex.IsMatch(line, @"^\d+ (upgrades?|packages?)\b", RegexOptions.IgnoreCase)) break;
                var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int c = 0; c < columns.Count; c++)
                {
                    int from = columns[c].Start, to = c + 1 < columns.Count ? columns[c + 1].Start : line.Length;
                    row[columns[c].Name] = from >= line.Length ? "" : line[from..Math.Min(line.Length, Math.Max(from, to))].Trim();
                }
                rows.Add(row);
            }
            tables.Add(new WingetTable(title, rows));
            i = r;
        }
        return tables;
    }

    private static string Cell(IReadOnlyDictionary<string, string> row, string column) => row.TryGetValue(column, out var value) ? value : "";

    // Windows app installer: "not permitted from an administrator context on packages installed within the user scope".
    internal const int AdminContextRefused = unchecked((int)0x8A15007D);
    // Test seams: how winget runs normally, as the signed-in person, and whether Hush is elevated.
    internal static Func<string, CancellationToken, TimeSpan, Task<(int Code, string Output)>> Runner = Run;
    internal static Func<string, string, CancellationToken, TimeSpan, Task<(int Code, string Output)>> UserRunner = DeElevated.RunAsync;
    internal static Func<bool> IsElevated = WindowsSystemTools.IsElevated;

    private static async Task<(int Code, string Output)> Run(string arguments, CancellationToken token, TimeSpan limit)
    {
        string exe = Exe ?? throw new IOException("Windows' app installer is not on this PC.");
        var result = await ToolRunner.RunAsync(new ToolStart { File = exe, CommandLine = arguments, Limit = limit, OutputEncoding = Encoding.UTF8 }, token);
        if (result.End == ToolEnd.Canceled) throw new OperationCanceledException(token);
        return result.Exited ? (result.ExitCode, result.Output + result.Error) : (int.MinValue, "");
    }
}
