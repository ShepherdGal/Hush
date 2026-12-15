using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Hush;

// Software Updates (Phase 8, owner's pick, December 14, 2026: "A layout calm and organized, B's white to newer blue and what it changed, C what is already
// updated", all inside the tool's one card). One row per update: the version you have in the normal text colour, an arrow, the new one in the accent
// colour, and one short line on what changed (from the maker's own notes in the app installer's catalog, never made up).
internal enum UpdateState { Ready, Queued, Updating, Failed, Restart, Unconfirmed, Done, NeedsAdmin, HeldBack, SkipVersion, Never }

internal abstract class UpdateRow : ToolRow
{
    private UpdateState state = UpdateState.Ready;
    private string reason = "", step = "", runAction = "", fill = "idle";
    private UpdateNotes? notes;
    private bool notesAsked;

    internal UpdateState State { get => state; set { if (state == value) return; state = value; ChangedAll(); } }
    // Why it did not update (a failure, a restart, not confirmed): one plain line.
    internal string Reason { get => reason; set { reason = value; ChangedAll(); } }
    // What it is doing now while it updates ("Downloading and installing…").
    internal string Step { get => step; set { step = value; Changed(nameof(NewsLine)); } }
    internal UpdateNotes? Notes { get => notes; set { notes = value; notesAsked = true; ChangedAll(); } }
    internal bool NotesAsked { get => notesAsked; set { notesAsked = value; ChangedAll(); } }
    internal bool Skipped { get; set; }
    internal abstract string Key { get; }
    // A program whose maker's own release is newer than Windows' catalog (UpdateKind.MakerOnly): Update installs that release (MakerInstall).
    internal virtual bool MakerOnly => false;

    public abstract bool IsDriver { get; }
    public abstract string From { get; }
    public abstract string To { get; }
    // The muted end of the versions line: its size, or "updated just now".
    public abstract string Tail { get; }
    public override string Detail => From.Length > 0 ? $"{From} → {To}" : To;
    public virtual Geometry? Icon => null;
    public Brush TileBrush => ProgramIcons.TileFor(Name);
    private ImageSource? programIcon;
    public ImageSource? ProgramIcon { get => programIcon; internal set { programIcon = value; Changed(nameof(ProgramIcon)); Changed(nameof(HasProgramIcon)); } }
    public bool HasProgramIcon => programIcon != null;
    public Visibility FromVisibility => From.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    // The row's own bar (EasedProgress): idle, queued, working, done or failed.
    public string FillState { get => fill; internal set { if (fill == value) return; fill = value; Changed(nameof(FillState)); } }
    public double ExpectedSeconds => IsDriver ? 90 : 40;
    // Phase 4A (kept): while a run installs, the updating program offers "Stop after this" (it finishes, the rest are skipped), a waiting one "Skip";
    // a driver batch that has started offers nothing (it must finish).
    internal string RunAction { get => runAction; set { if (runAction == value) return; runAction = value; ChangedAll(); } }
    public string RunText => runAction switch { "stop" => "Stop after this", "skip" => "Skip", "stopping" => "Stopping after this", _ => "" };
    public string RunName => runAction switch { "stop" => "Stop after " + Name + " finishes", "skip" => "Skip " + Name, _ => RunText };
    public Visibility RunVisibility => runAction.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public bool CanRun => runAction is "stop" or "skip";
    public Visibility BarVisibility => state is UpdateState.Updating ? Visibility.Visible : Visibility.Collapsed;
    public Visibility WaitingVisibility => state is UpdateState.Queued ? Visibility.Visible : Visibility.Collapsed;

    // The one button on the right: Update, Try again, Same program, update, Restart as administrator (or none).
    internal bool ByName { get; init; }
    public string PrimaryText => state switch
    {
        UpdateState.Ready => ByName ? "Same program, update" : "Update",
        UpdateState.Failed or UpdateState.Unconfirmed => "Try again",
        UpdateState.NeedsAdmin => "Restart as administrator",
        _ => "",
    };
    public string PrimaryName => PrimaryText + ": " + Name;
    public Visibility PrimaryVisibility => PrimaryText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    // "…" (skip this version, never update): offered while a program's update waits for the person.
    public Visibility MoreVisibility => state is UpdateState.Ready && !IsDriver && !MakerOnly ? Visibility.Visible : Visibility.Collapsed;
    public string MoreName => "More for " + Name;

    public string BadgeText => state switch
    {
        UpdateState.Failed => "Not updated",
        UpdateState.Restart => "Restart to finish",
        UpdateState.Unconfirmed => "Not confirmed",
        UpdateState.Done => "Updated",
        UpdateState.HeldBack => "Held back",
        UpdateState.Ready when ByName => "Check",
        _ => "",
    };
    public BadgeTone BadgeTone => state switch
    {
        UpdateState.Failed => BadgeTone.Risk,
        UpdateState.Done => BadgeTone.Good,
        UpdateState.HeldBack => BadgeTone.Neutral,
        _ => BadgeTone.Check,
    };
    public Visibility BadgeVisibility => BadgeText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    // The third line: what it is doing, why it did not update, or what changed. Tone: "text", "faint", "warn" or "muted" (the template colours it).
    public string NewsLine => state switch
    {
        UpdateState.Updating => step,
        UpdateState.Failed or UpdateState.Restart or UpdateState.Unconfirmed => reason,
        UpdateState.NeedsAdmin => IsDriver ? "Drivers install only in administrator mode." : "Updating from the maker's own release needs administrator mode.",
        UpdateState.HeldBack => "You held it back in Windows' app installer, so Hush leaves it as it is.",
        _ => WhatChanged,
    };
    public string NewsTone => state switch
    {
        UpdateState.Updating or UpdateState.HeldBack => "muted",
        UpdateState.Failed or UpdateState.Restart or UpdateState.Unconfirmed or UpdateState.NeedsAdmin => "warn",
        _ => notes is { Lines.Count: > 0 } || IsDriver || MakerOnly ? "text" : "faint",
    };
    protected virtual string WhatChanged => notes is { Lines.Count: > 0 } found ? found.First : notesAsked ? "The maker did not say what changed." : "Reading what changed…";
    public Visibility NotesLinkVisibility => notes is { Lines.Count: > 0 } && state == UpdateState.Ready ? Visibility.Visible : Visibility.Collapsed;
    public string NotesLinkName => "What's new in " + Name;

    private void ChangedAll() => Changed("");
}

internal sealed class AppUpdateRow(AppUpdate update) : UpdateRow
{
    internal AppUpdate Update { get; } = update;
    internal override string Key => Update.Id;
    // A program matched by name shows its name without the version its entry carries ("Woodgrove Sync 4.2" -> "Woodgrove Sync").
    public override string Name => Update.Kind == UpdateKind.ByName ? UpdateWords.BareName(Update.Name) : Update.Name;
    public override bool IsDriver => false;
    // After an update the row keeps the version it came from, so "Updated just now" still says old → new.
    internal string? UpdatedFrom { get; set; }
    public override string From => UpdatedFrom ?? Update.Version;
    public override string To => Update.Available;
    protected override string WhatChanged => MakerOnly ? $"Not in Windows' app installer yet (it has {CatalogNewest}); Hush installs the maker's own release."
        : Update.Kind == UpdateKind.OwnUpdater && Notes is not { Lines.Count: > 0 } ? "It normally updates itself. Hush can update it too." : base.WhatChanged;
    internal override bool MakerOnly => Update.Kind == UpdateKind.MakerOnly;
    // MakerOnly: the newest version Windows' catalog has (the one installed). Otherwise empty.
    internal string CatalogNewest { get; init; } = "";
    // MakerOnly: where the newer release comes from and its tag (owner's pick, December 15, 2026: Update installs it).
    internal MakerReleases? MakerSource { get; init; }
    internal string MakerTag { get; init; } = "";
    private long installedBytes;
    public long InstalledBytes { get => installedBytes; internal set { installedBytes = value; Changed(nameof(Tail)); } }
    public override string Tail => State == UpdateState.Done ? "· updated just now" : installedBytes > 0 ? "· takes " + InstalledProgram.FormatBytes(installedBytes) : "";
}

// One driver update: the device, the version you have and the new one, who makes it and when it came out.
internal sealed class DriverUpdateRow(DriverUpdate driver) : UpdateRow
{
    internal DriverUpdate Driver { get; } = driver;
    internal override string Key => "driver:" + Driver.UpdateId;
    public override string Name => Driver.Device;
    public override bool IsDriver => true;
    public override Geometry? Icon => UpdateIcons.Of(Driver.Category);
    public override string From => Driver.InstalledVersion is string have && have != Driver.NewVersion ? have : "";
    public override string To => Driver.NewVersion.Length > 0 ? Driver.NewVersion : "a newer driver";
    public override string Tail => State == UpdateState.Done ? "· installed just now" : Driver.Bytes > 0 ? "· " + InstalledProgram.FormatBytes(Driver.Bytes) : "";
    protected override string WhatChanged
    {
        get
        {
            var parts = new List<string> { Driver.Category + " driver" };
            if (Driver.Manufacturer.Length > 0) parts.Add("from " + Driver.Manufacturer);
            if (Driver.Released is DateTime released) parts.Add("released " + released.ToString("d MMM yyyy", System.Globalization.CultureInfo.CurrentCulture));
            return string.Join(", ", parts) + ".";
        }
    }
}

// The plain-text label over one group ("Ready to update · 5", "Needs you · 2 · one step from you first").
internal sealed record UpdateGroupHead(string Title, int Count, string Why)
{
    public string CountWhy => $"· {Count}" + (Why.Length > 0 ? " · " + Why : "");
}

// A small label inside "Up to date": "Updated just now", "Already up to date", "Not updated by Hush" (Dim = the grey dot).
internal sealed record UpdateSubHead(string Title, bool Dim)
{
    public Visibility GoodDot => Dim ? Visibility.Collapsed : Visibility.Visible;
    public Visibility DimDot => Dim ? Visibility.Visible : Visibility.Collapsed;
}

// One small entry of "Up to date": a program already on its newest version, or one Hush was told to leave (with Undo).
internal sealed class UpToDateEntry(string name, string line, string undoKey = "") : ToolRow
{
    public override string Name => name;
    public override string Detail => line;
    // The skip or never entry this Undo removes ("" = nothing to undo).
    internal string UndoKey { get; } = undoKey;
    public Visibility UndoVisibility => UndoKey.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string UndoName => "Undo for " + name;
    public Brush TileBrush => ProgramIcons.TileFor(name);
}

// Two small entries side by side, so the visible-rows panel still lays out whole lines.
internal sealed record UpToDatePair(UpToDateEntry Left, UpToDateEntry? Right)
{
    public Visibility RightVisibility => Right == null ? Visibility.Hidden : Visibility.Visible;
}

// The honest Store apps line at the bottom (Phase 4G): Hush does not check them; the button opens the Store's own updates page.
internal sealed record StoreUpdatesLine;

// Picks the template for each kind of line in the one Software Updates list.
public sealed class UpdateLineTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Row { get; set; }
    public DataTemplate? Head { get; set; }
    public DataTemplate? SubHead { get; set; }
    public DataTemplate? Pair { get; set; }
    public DataTemplate? Store { get; set; }
    public override DataTemplate? SelectTemplate(object item, DependencyObject container) => item switch
    {
        UpdateGroupHead => Head,
        UpdateSubHead => SubHead,
        UpToDatePair => Pair,
        StoreUpdatesLine => Store,
        _ => Row,
    };
}
