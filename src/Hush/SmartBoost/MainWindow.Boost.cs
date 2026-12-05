using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace Hush;

// The Boost button (This PC card: memory and quick relief only since Phase 4D), the "Temporary files" meter (it opens the gauge), and the Settings > Browser data flow.
public partial class MainWindow
{
    private IMemoryBooster memoryBooster = new WindowsMemoryBooster();
    private bool boosting, tempMeasuring, browserDataPending;
    internal bool IsBoosting => boosting;
    // How long each Boost stage stays on screen at least (so the animation reads as a calm sequence even when the work is instant) and how
    // long "Done" is held. Tests set both to zero.
    internal TimeSpan BoostStageMinimum { get; set; } = TimeSpan.FromMilliseconds(800);
    internal TimeSpan BoostDoneHold { get; set; } = TimeSpan.FromMilliseconds(1500);
    // The few seconds after a Boost (or an automatic one) during which the Info card's single line reports it instead of the usual reading.
    private DateTime infoNoteUntilUtc = DateTime.MinValue;

    // ----- Temporary files bar -----
    private async void RefreshTempFiles()
    {
        if (tempMeasuring) return;
        tempMeasuring = true;
        try
        {
            var reading = await Task.Run(() => boostController.Measure(CancellationToken.None));
            lastReading = reading;
            ShowTempFiles(reading);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { TempText.Text = "—"; }
        finally { tempMeasuring = false; }
    }

    private double TempFraction(long bytes) => Math.Min(1.0, bytes / (Boost.ThresholdMb * 1048576.0));

    private void ShowTempFiles(JunkReading reading, int milliseconds = 400)
    {
        ShowTempMeter(reading, milliseconds);
        chipReading = reading;
        UpdateBoostChip(null);
    }

    // The Temporary files bar on the This PC card: full when the Safe junk reaches the cleanup threshold chosen in Smart Boost.
    private void ShowTempMeter(JunkReading reading, int milliseconds = 400)
    {
        ShowMeter(TempFill, TempText, TempFraction(reading.Bytes) * 100, reading.Files == 0 ? "0 B" : Sizes.Format(reading.Bytes), ResourceSnapshot.TempAmber, ResourceSnapshot.TempRed, milliseconds);
        TempText.ToolTip = (reading.Files == 0 ? "No Safe temporary files are ready to clean." : $"{reading.Files:N0} Safe temporary files ({Sizes.Format(reading.Bytes)}) are ready to clean.");
    }

    // The Info card's one line normally reads the PC ("Everything looks light."); for a few seconds after a Boost it reports the result.
    // The longer explanation (including that memory can refill) is the tooltip.
    private void ShowInfoNote(string text, string detail)
    {
        infoNoteUntilUtc = DateTime.UtcNow.AddSeconds(12);
        InfoSummary.Text = text; InfoSummary.Tag = null; InfoSummary.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        InfoSummary.ToolTip = detail.Length == 0 ? null : detail;
    }

    // ----- Boost -----
    // Boost (Phase 4D, owner, December 5, 2026: "memory and quick relief only"): asks Windows to release idle memory, then runs the extras the person turned on
    // (standby trim, helpers left behind by closed apps, DNS). It removes NO files: all cleaning is the gauge's (the Temporary files meter opens it).
    // One calm sequence: the bar under the title fills over the stage, the Memory bar and number ease down, the button settles on "Done".
    private async void Boost_Click(object sender, RoutedEventArgs e)
    {
        if (boosting || busy) return;
        boosting = true;
        BoostButton.IsEnabled = false;
        try
        {
            var extras = new List<string>();
            if (Boost.BoostTrimStandby) extras.Add(MemoryInspector.IsAdministrator ? "Purge Windows' standby memory cache." : "Standby memory trim needs administrator mode, so it is skipped this time.");
            if (Boost.BoostEndLeftovers) extras.Add("Close helpers that closed apps left behind (programs you use are never touched).");
            if (Boost.BoostFlushDns) extras.Add("Flush the Windows DNS cache.");
            bool agreed = await AskConsent("Boost now?",
                "Ask Windows to release idle memory held by your running programs. Nothing is closed; a program may pause for a moment while it loads back what it needs."
                + (extras.Count == 0 ? "" : "\n\nAlso: " + string.Join(" ", extras))
                + "\n\nBoost removes no files: the gauge does that. Memory can fill up again as you work, and Boost makes no promise of a faster PC.", "Boost", "Not now");
            if (!agreed) return;
            boostCancellation?.Dispose();
            boostCancellation = new();
            var token = boostCancellation.Token;
            BoostSweep.Progress = double.NaN;
            BoostSweep.IsRunning = true;
            BoostButton.Content = "Freeing memory…"; SyncBoostChip();
            BoostSweep.FillOver(BoostStageMinimum == TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : BoostStageMinimum + TimeSpan.FromMilliseconds(400), 0.95);
            var clock = Stopwatch.StartNew();
            var memory = await Task.Run(() => memoryBooster.Release(token));
            bool standbyTrimmed = false, standbySkippedNoAdmin = false, dnsFlushed = false;
            int leftoversEnded = 0;
            if (Boost.BoostTrimStandby && !token.IsCancellationRequested)
            {
                if (MemoryInspector.IsAdministrator) standbyTrimmed = (await MemoryInspector.TrimStandbyCacheAsync(token)).Ok;
                else standbySkippedNoAdmin = true;
            }
            if (Boost.BoostEndLeftovers && !token.IsCancellationRequested)
            {
                leftoversEnded = await Task.Run(() =>
                {
                    int closed = 0;
                    foreach (var app in processManager.ListBackground().Where(a => a.Kind == ProcessKind.LeftBehind && !a.NeedsAdministrator))
                    {
                        if (token.IsCancellationRequested) break;
                        var outcome = processManager.End(app, token);
                        if (outcome.Closed + outcome.Ended > 0) closed++;
                    }
                    return closed;
                }, token);
            }
            if (Boost.BoostFlushDns && !token.IsCancellationRequested) dnsFlushed = (await NetworkTools.FlushDnsAsync(token)).Ok;
            await Pace(clock);
            double drain = BoostStageMinimum == TimeSpan.Zero ? 0 : 900;
            double total = lastSample.MemoryTotal > 0 ? lastSample.MemoryTotal : new ResourceMonitor().Sample().MemoryTotal;
            double beforePercent = total <= 0 ? 0 : 100.0 * memory.UsedBefore / total, afterPercent = total <= 0 ? 0 : 100.0 * memory.UsedAfter / total;
            var memoryText = new NumberTween { ValueChanged = value => MemoryText.Text = $"{value:0}%" };
            ShowMeter(MemoryFill, MemoryText, afterPercent, $"{afterPercent:0}%", ResourceSnapshot.MemoryAmber, ResourceSnapshot.MemoryRed, (int)drain);
            await memoryText.RunAsync(beforePercent, afterPercent, (int)drain);
            MemoryText.Text = $"{afterPercent:0}%";

            // Done: the bar arrives at full, then a short, soft glow on the button and a one-line result.
            await BoostSweep.CompleteAsync();
            BoostSweep.IsRunning = false;
            BoostButton.Content = "Done"; SyncBoostChip();
            if (BoostDoneHold > TimeSpan.Zero) PulseBoostButton();
            string memoryPart = memory.ProgramsTrimmed == 0 ? "no memory released" : $"{Sizes.Format(memory.Released)} memory freed";
            var summaryParts = new List<string> { memoryPart };
            var detailExtras = new List<string>();
            if (standbyTrimmed) { summaryParts.Add("standby trimmed"); detailExtras.Add("standby cache purged"); }
            else if (standbySkippedNoAdmin) detailExtras.Add("standby trim skipped (needs administrator mode)");
            if (leftoversEnded > 0) { string l = $"{leftoversEnded} helper{(leftoversEnded == 1 ? "" : "s")} closed"; summaryParts.Add(l); detailExtras.Add(l); }
            if (dnsFlushed) { summaryParts.Add("DNS flushed"); detailExtras.Add("DNS cache flushed"); }
            string extraSentence = detailExtras.Count == 0 ? "" : " Also: " + string.Join("; ", detailExtras) + ".";
            string detail = $"Boosted at {DateTime.Now:t}: {memoryPart} from {memory.ProgramsTrimmed:N0} programs.{extraSentence} Windows may refill memory as programs run. Hush itself uses {Sizes.Format(lastSample.HushWorkingSet)}.";
            ShowInfoNote("Boosted · " + string.Join(" · ", summaryParts), detail);
            WriteBoostLog(memory, standbyTrimmed, leftoversEnded, dnsFlushed);
            UpdateBoostSummary();
            if (BoostDoneHold > TimeSpan.Zero) await Task.Delay(BoostDoneHold);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowInfoNote("Boost couldn't finish", "Boost couldn't finish. Nothing else was changed.");
            UpdateBoostSummary();
        }
        finally
        {
            BoostSweep.IsRunning = false;
            boosting = false;
            BoostButton.IsEnabled = true;
            BoostButton.Content = "Boost"; SyncBoostChip();
        }
    }

    // The Temporary files meter (Phase 4D): files are the gauge's job, so the meter starts a scan there (or opens Clean when results are on screen).
    private void TempMeter_Click(object sender, RoutedEventArgs e) => JunkTile_Click(sender, e);

    private async Task Pace(Stopwatch clock)
    {
        var remaining = BoostStageMinimum - clock.Elapsed;
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
    }

    // A soft rise and fall of the button's glow (its own glow, not a new color or a size change).
    private void PulseBoostButton()
    {
        double rest = Motion.GetGlow(BoostButton);
        var pulse = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(rest, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(Math.Max(0.34, rest * 4), KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(420)), new SineEase { EasingMode = EasingMode.EaseOut }));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(rest, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1200)), new SineEase { EasingMode = EasingMode.EaseInOut }));
        BoostButton.BeginAnimation(Motion.GlowProperty, pulse);
    }

    private void WriteBoostLog(MemoryBoostResult memory, bool standbyTrimmed, int leftoversEnded, bool dnsFlushed)
    {
        string file = Path.Combine(CleanupEngine.DataDirectory, "Logs", "boost.jsonl");
        CrashLog.AppendBounded(file, JsonSerializer.Serialize(new
        {
            utc = DateTime.UtcNow, memoryReleasedBytes = memory.Released, programsTrimmed = memory.ProgramsTrimmed,
            standbyTrimmed, leftoversEnded, dnsFlushed
        }) + Environment.NewLine);
    }

    // ----- Browser data (Settings) -----
    // History and cookies are never in a normal scan. They are picked here (cookies with a warning), scanned on demand and confirmed as usual.
    private async void BrowserChoice_Click(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, BrowserCookiesBox) && BrowserCookiesBox.IsChecked == true)
        {
            bool agreed = await AskConsent("Include cookies and site data?",
                "Removing cookies signs you out of websites and clears the small settings those sites saved, in Chromium browsers and Firefox.\n\n"
                + "Your saved passwords, bookmarks and open tabs are not touched. You will still see exactly what was found, and confirm again, before anything is removed.",
                "Include", "Not now");
            if (!agreed) BrowserCookiesBox.IsChecked = false;
        }
        UpdateBrowserState();
    }

    private void UpdateBrowserState()
    {
        bool history = BrowserHistoryBox.IsChecked == true, cookies = BrowserCookiesBox.IsChecked == true;
        BrowserCleanButton.IsEnabled = history || cookies;
        BrowserSummary.Text = "Kept out of scans · " + (history && cookies ? "history and cookies selected" : history ? "history selected" : cookies ? "cookies selected" : "nothing selected");
        BrowserStatus.Text = history || cookies ? "Close your browsers first. Hush shows what it found before removing anything." : "";
    }

    private async void BrowserClean_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var chosen = new HashSet<string>();
        if (BrowserHistoryBox.IsChecked == true) chosen.Add("BrowserHistory");
        if (BrowserCookiesBox.IsChecked == true) chosen.Add("BrowserCookies");
        if (chosen.Count == 0) return;
        browserDataPending = true;
        ShowReviewPage(false);
        await StartScan(new ScanOptions(target => chosen.Contains(target.Category ?? ""), ReportIntervalMs: LowResourceMode.ReportIntervalMs, Background: LowResourceMode.IsActive));
    }

    // After the on-demand scan: select what the person asked for and show the normal confirmation (with the Advanced consent box for cookies).
    private void OfferBrowserDataConfirmation()
    {
        if (!browserDataPending) return;
        browserDataPending = false;
        if (CurrentScanState != ScanState.Completed) return;
        if (items.Count == 0)
        {
            StatusTitle.Text = scanSkippedLocations ? "Nothing found. Close your browsers and try again." : "No browser data found.";
            return;
        }
        foreach (var category in Categories) if (category.HasFiles) category.Selected = true;
        ShowConfirmation();
    }
}
