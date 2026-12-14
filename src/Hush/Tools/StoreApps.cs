using System.Diagnostics;
using System.IO;

namespace Hush;

// Tools > Store apps (owner, November 19, 2026; Pro only): the Store (MSIX) apps installed for this account, through Windows' own package manager. Apps that
// Windows itself needs (system-signed packages, frameworks, resource packs) are never listed. Uninstall removes the app for this account; Reset puts it back to
// how it was when installed (its data is cleared, like Settings > Apps > Advanced options > Reset); End closes its running processes. Each one asks first.
// Phase 4G: each app also carries its size, install date, own logo and its Leave alone reason (StoreAppRules).
internal sealed record StoreApp(string FullName, string Name, string Publisher, string Version, string InstallPath,
    long Bytes = 0, DateTime? Installed = null, string? Logo = null, string? LeaveReason = null)
{
    internal string Detail => string.Join(" · ", new[] { Publisher, Version.Length > 0 ? "version " + Version : "" }.Where(part => part.Length > 0));
}

// Phase 4G (owner, December 5, 2026: 'finish it'; recommended option taken): the written rule for each Store app's group. Leave alone = your organization
// installed it, another installed app needs it, or it is one of Windows' own Store parts (the Store, its purchase helper, the app installer Hush itself uses
// for Software Updates, the security app). Check first = every other app: only you know which ones you use. Hush ticks nothing.
internal static class StoreAppRules
{
    // Package family names of Windows' own Store parts (Windows' identifiers, not shown to the person).
    internal static readonly string[] WindowsParts = ["Microsoft.WindowsStore_", "Microsoft.StorePurchaseApp_", "Microsoft.DesktopAppInstaller_"];
    internal static readonly string[] SecurityParts = ["Microsoft.SecHealthUI_"];

    internal static string? LeaveReason(string familyName, bool byOrganization, bool neededByAnother) =>
        byOrganization ? "Your organization installed it"
        : SecurityParts.Any(part => familyName.StartsWith(part, StringComparison.OrdinalIgnoreCase)) ? "Part of Windows' security"
        : WindowsParts.Any(part => familyName.StartsWith(part, StringComparison.OrdinalIgnoreCase)) ? "Windows uses it to install and update apps"
        : neededByAnother ? "Another app needs it"
        : null;

    // Round 2 (owner's pick A, December 14, 2026: "grouped by what you would do"): the extras Windows puts on a new PC that anyone can take off and get back
    // from the Store any time (package family names, Windows' identifiers, never shown). Everything else not left alone is "You may want to keep these":
    // only the person knows what they use, so Hush ticks nothing and suggests nothing beyond this written list.
    internal static readonly string[] ExtraParts =
    [
        "Microsoft.BingWeather_", "Microsoft.BingNews_", "Microsoft.GetHelp_", "Microsoft.Getstarted_", "Microsoft.MicrosoftSolitaireCollection_",
        "Microsoft.WindowsFeedbackHub_", "Microsoft.WindowsMaps_", "Microsoft.People_", "Microsoft.Microsoft3DViewer_", "Microsoft.MixedReality.Portal_",
    ];

    internal static StoreGroup GroupOf(StoreApp app) =>
        app.LeaveReason != null ? StoreGroup.Leave
        : ExtraParts.Any(part => app.FullName.StartsWith(part, StringComparison.OrdinalIgnoreCase)) ? StoreGroup.Extra
        : StoreGroup.Keep;
}

internal enum StoreGroup { Extra, Keep, Leave }

internal interface IStoreAppSystem
{
    IReadOnlyList<StoreApp> List();
    Task<string?> UninstallAsync(StoreApp app);   // null on success, otherwise one plain sentence
    Task<string?> ResetAsync(StoreApp app);
    string? End(StoreApp app);
    // Which of these apps have a program running now (their full names): one pass over the running programs, read when the tool opens.
    IReadOnlySet<string> RunningNow(IReadOnlyList<StoreApp> apps);
}

internal sealed class WindowsStoreAppSystem : IStoreAppSystem
{
    public IReadOnlyList<StoreApp> List()
    {
        var manager = new Windows.Management.Deployment.PackageManager();
        var packages = manager.FindPackagesForUser(string.Empty).ToList();
        // Which apps another installed app depends on (Leave alone).
        var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in packages)
        {
            try { foreach (var dependency in package.Dependencies) if (!dependency.IsFramework) needed.Add(dependency.Id.FamilyName); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or ArgumentException) { }
        }
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var apps = new List<StoreApp>();
        foreach (var package in packages)
        {
            try
            {
                if (package.IsFramework || package.IsResourcePackage || package.IsBundle) continue;
                if (package.SignatureKind == Windows.ApplicationModel.PackageSignatureKind.System) continue;
                string name = package.DisplayName;
                if (string.IsNullOrWhiteSpace(name) || name.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) continue;
                var v = package.Id.Version;
                string path = package.InstalledLocation?.Path ?? "";
                string family = package.Id.FamilyName;
                // Its size: the app's own folder plus the data it keeps for this account.
                long bytes = FolderBytes(path) + FolderBytes(Path.Combine(local, "Packages", family));
                DateTime? installed = null;
                try { installed = package.InstalledDate.LocalDateTime; } catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException) { }
                apps.Add(new(package.Id.FullName, name, package.PublisherDisplayName ?? "", $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}", path,
                    bytes, installed, Logo(path), StoreAppRules.LeaveReason(family, package.SignatureKind == Windows.ApplicationModel.PackageSignatureKind.Enterprise, needed.Contains(family))));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or ArgumentException) { }
        }
        return apps.OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    // The logo named in the app's own manifest: the list logo of its first app (Square44x44Logo), else the package's Store logo; the file on disk nearest
    // to the tile's size (ProgramIcons.BestStoreLogo). Reading it never starts the app.
    internal static string? Logo(string installPath)
    {
        if (installPath.Length < 4) return null;
        try
        {
            string manifest = Path.Combine(installPath, "AppxManifest.xml");
            if (!File.Exists(manifest)) return null;
            var document = System.Xml.Linq.XDocument.Load(manifest);
            var elements = document.Descendants().ToList();
            string? square = elements.Where(e => e.Name.LocalName == "VisualElements").Select(e => (string?)e.Attribute("Square44x44Logo")).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            if (square != null && ProgramIcons.BestStoreLogo(installPath, square, 44) is string list) return list;
            string? store = elements.Where(e => e.Name.LocalName == "Logo" && e.Parent?.Name.LocalName == "Properties").Select(e => e.Value.Trim()).FirstOrDefault(value => value.Length > 0);
            return store != null ? ProgramIcons.BestStoreLogo(installPath, store, 50) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or ArgumentException or NotSupportedException) { return null; }
    }

    private static long FolderBytes(string folder)
    {
        if (folder.Length < 4 || !Directory.Exists(folder)) return 0;
        try
        {
            return new System.IO.Enumeration.FileSystemEnumerable<long>(folder, (ref System.IO.Enumeration.FileSystemEntry entry) => entry.Length,
                new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
            { ShouldIncludePredicate = (ref System.IO.Enumeration.FileSystemEntry entry) => !entry.IsDirectory }.Sum();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return 0; }
    }

    public async Task<string?> UninstallAsync(StoreApp app)
    {
        try
        {
            var result = await new Windows.Management.Deployment.PackageManager().RemovePackageAsync(app.FullName).AsTask();
            return result.ExtendedErrorCode == null ? null : "Windows could not uninstall it: " + result.ErrorText;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or ArgumentException) { return "Windows could not uninstall it: " + ex.Message; }
    }

    public async Task<string?> ResetAsync(StoreApp app)
    {
        // Windows' own Reset-AppxPackage (the same as Settings > Apps > Advanced options > Reset), run hidden. The package name is checked to be a plain name first.
        if (!System.Text.RegularExpressions.Regex.IsMatch(app.FullName, @"^[A-Za-z0-9._~-]+$")) return "Its package name is unusual, so Hush does not pass it on.";
        try
        {
            var result = await ToolRunner.RunAsync(new ToolStart
            {
                File = WindowsTool.PowerShell,
                Arguments = ["-NoProfile", "-NonInteractive", "-Command", $"Get-AppxPackage | Where-Object PackageFullName -eq '{app.FullName}' | Reset-AppxPackage -ErrorAction Stop"],
                Limit = TimeSpan.FromMinutes(5),
            });
            if (!result.Exited) return "Windows took too long to reset it.";
            string error = result.Error.Trim();
            return result.ExitCode == 0 && error.Length == 0 ? null : "Windows could not reset it." + (error.Length > 0 ? " " + error.Split('\n')[0].Trim() : "");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { return "Windows could not reset it: " + ex.Message; }
    }

    // Ends only processes whose program file lives in the app's own folder.
    public string? End(StoreApp app)
    {
        if (app.InstallPath.Length < 4) return "Its folder is unknown, so Hush cannot tell which programs are its own.";
        int ended = 0;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                string? path = WindowsProcessManager.PathOf(process.Id);
                if (path == null || !LeftoverPlaces.IsInside(path, app.InstallPath)) continue;
                try { process.Kill(); ended++; } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        return ended == 0 ? "It was not running." : null;
    }

    public IReadOnlySet<string> RunningNow(IReadOnlyList<StoreApp> apps)
    {
        var known = apps.Where(app => app.InstallPath.Length >= 4).ToList();
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (known.Count == 0) return running;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                string? path = WindowsProcessManager.PathOf(process.Id);
                if (path == null) continue;
                foreach (var app in known) if (LeftoverPlaces.IsInside(path, app.InstallPath)) running.Add(app.FullName);
            }
        }
        return running;
    }
}
