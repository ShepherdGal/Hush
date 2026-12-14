using System.IO;
using System.Text.Json;

namespace Hush;

// Smart Boost choices. Everything is off by default; nothing here ever closes an application, clears RAM or changes a Windows service.
public sealed class BoostSettings
{
    // Look for Safe junk now and then while Hush is open (also minimized) and show what was found. Nothing is deleted.
    public bool MonitorJunk { get; set; }
    // Clean Safe items by itself when the junk passes the threshold. Needs the one-time consent below.
    public bool AutoBoost { get; set; }
    public bool AutoBoostConsent { get; set; }
    // Phase 5 (owner, December 5, 2026: "recommended features"): clean Safe items on a schedule while Hush is closed ("off", "weekly" or "daily"; see
    // ScheduledClean). Needs its own one-time consent; without it the schedule reads as off.
    public string Schedule { get; set; } = "off";
    public bool ScheduleConsent { get; set; }
    public int ThresholdMb { get; set; } = 1000;
    public int CheckEveryMinutes { get; set; } = 60;
    // Hush runs at below-normal priority with Windows efficiency mode and reports progress less often.
    public bool LowResource { get; set; }
    // Optional extras for manual Boost (all off by default). Phase 4D: Boost frees memory only; the old browser-caches extra was removed (an old settings file that still names it is read without it). Automatic clean (code name AutoBoost) stays Safe temporary files only.
    public bool BoostTrimStandby { get; set; }
    public bool BoostEndLeftovers { get; set; }
    public bool BoostFlushDns { get; set; }

    public static readonly int[] ThresholdChoices = [500, 1000, 2000, 5000];
    public static readonly int[] IntervalChoices = [15, 60, 360, 1440];

    // Settings files can be edited by hand: out-of-range values snap to the nearest offered choice (never faster than every 15 minutes),
    // and Automatic clean or a schedule without the recorded consent is switched off.
    public BoostSettings Normalized()
    {
        static int Nearest(int value, int[] choices) => choices.OrderBy(choice => Math.Abs(choice - value)).First();
        return new BoostSettings { MonitorJunk = MonitorJunk || (AutoBoost && AutoBoostConsent), AutoBoost = AutoBoost && AutoBoostConsent, AutoBoostConsent = AutoBoostConsent,
            ThresholdMb = Nearest(ThresholdMb, ThresholdChoices), CheckEveryMinutes = Nearest(CheckEveryMinutes, IntervalChoices), LowResource = LowResource,
            BoostTrimStandby = BoostTrimStandby, BoostEndLeftovers = BoostEndLeftovers, BoostFlushDns = BoostFlushDns,
            Schedule = ScheduleConsent ? ScheduledClean.Id(ScheduledClean.Parse(Schedule)) : "off", ScheduleConsent = ScheduleConsent };
    }
}

// The one small settings file (theme and Smart Boost). Reads never throw; writes are atomic so a crash cannot leave half a file.
public sealed class Preferences
{
    public bool Light { get; set; }
    // The version of the terms of use the person accepted ("Use at your own risk"); empty until they accept.
    public string TermsAccepted { get; set; } = "";
    // Interface size: "smart" (fits the screen), "75", "100" or "120" (percent). Anything else reads as smart.
    public string UiSize { get; set; } = UiScale.Smart;
    // Pro mode (owner, November 11, 2026): off = Simple mode (the default for everyone, old and new users): Safe items only and a short Settings page; on = everything.
    public bool ProMode { get; set; }
    // Tools > Registry (owner, November 19, 2026): a full registry backup before each registry clean. On unless the person turns it off.
    public bool RegistryBackupBeforeClean { get; set; } = true;
    // The main color of both themes (an id from AccentPalette; anything else reads as the default, the icon's blue).
    public string Accent { get; set; } = AccentPalette.DefaultId;
    // Administrator mode (0.9): null until the person has been asked once; true = Hush always runs elevated, false = never ask again.
    public bool? RunAsAdmin { get; set; }
    // Settings > Administrator (0.9, user request): minimizing hides Hush in the notification area instead of the taskbar, and Hush may open when Windows starts.
    public bool MinimizeToTray { get; set; }
    public bool StartWithWindows { get; set; }
    public BoostSettings Boost { get; set; } = new();
    // Home's status tiles (Phase D): the last result of Tools > Software updates and Tools > Disk check, kept between starts; null until that tool has run once.
    public int? AppUpdatesCount { get; set; }
    public DateTime? AppUpdatesCheckedUtc { get; set; }
    // Tools > Software Updates options (Phase 8, December 14, 2026): a restore point before the first update of a run, look for drivers too, the versions
    // the person chose to skip ("id|version") and the programs never to update (ids). Each can be undone in the tool.
    public bool UpdatesRestorePoint { get; set; } = true;
    public bool UpdatesDrivers { get; set; } = true;
    public List<string> UpdateSkips { get; set; } = [];
    public List<string> UpdateNever { get; set; } = [];
    public string? DiskHealth { get; set; }
    // The Tools page reopens on the tool used last (owner, November 20, 2026); null = Programs.
    public string? LastTool { get; set; }
    // The Tweaks page reopens on the sub-tab used last (owner, November 20, 2026); null = Privacy.
    public string? LastTweaksTab { get; set; }
    public DateTime? DiskHealthCheckedUtc { get; set; }
    // Settings > Cleaning rules (Phase 5, owner, December 5, 2026: "recommended features"): a clean removes the folders it left empty (on by default), the
    // person's keep-list (files, folders, category ids every scan and clean skips) and their own folders to clean (Review, opt-in). See Cleaning/OwnRules.cs.
    public bool RemoveEmptyFolders { get; set; } = true;
    public List<string> KeepFiles { get; set; } = [];
    public List<string> KeepFolders { get; set; } = [];
    public List<string> KeepCategories { get; set; } = [];
    public List<OwnFolder> OwnFolders { get; set; } = [];

    public static Preferences Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(path));
                if (loaded != null) { loaded.KeepFiles ??= []; loaded.KeepFolders ??= []; loaded.KeepCategories ??= []; loaded.UpdateSkips = (loaded.UpdateSkips ?? []).Where(entry => entry != null).ToList(); loaded.UpdateNever = (loaded.UpdateNever ?? []).Where(entry => entry != null).ToList(); loaded.OwnFolders = (loaded.OwnFolders ?? []).Where(folder => folder != null).ToList(); loaded.Boost = (loaded.Boost ?? new()).Normalized(); loaded.UiSize = UiScale.Normalize(loaded.UiSize); loaded.Accent = AccentPalette.Normalize(loaded.Accent); return loaded; }
            }
        }
        catch { }
        return new();
    }

    // Never throws, but a failed save is noted in the crash log (otherwise the Terms or the administrator question would silently come back next start).
    public void Save(string path, string? dataDirectory = null)
    {
        try
        {
            string directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            if (!CleanupEngine.SafePath(directory, directory)) return;
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            File.Move(temp, path, true);
        }
        catch (Exception ex) { CrashLog.Write("settings", ex, dataDirectory); }
    }
}
