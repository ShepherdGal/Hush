using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Hush;

// Repair > System health & Network (Phase B, Pro only).
// System health: 2-step guided check (read-only DISM /CheckHealth + SFC /verifyonly) and opt-in repair.
// Network: safe repairs (Flush DNS, Reset network stack) + on-demand active TCP connections table (no polling).

public partial class MainWindow
{
    internal static Func<ISystemHealthSystem> SystemHealthFactory = () => new RealSystemHealthSystem();
    internal static Func<INetworkToolsSystem> NetworkToolsFactory = () => new RealNetworkToolsSystem();

    private ISystemHealthSystem? systemHealthSystem;
    private INetworkToolsSystem? networkToolsSystem;
    private ISystemHealthSystem SystemHealth => systemHealthSystem ??= SystemHealthFactory();
    private INetworkToolsSystem NetworkTools => networkToolsSystem ??= NetworkToolsFactory();

    private readonly List<RepairStep> healthSteps =
    [
        new("check", 1, "Check Windows files", "Read-only DISM component check and SFC file verification (changes nothing)"),
        new("repair", 2, "Repair system files", "Only offered if issues are found — restores damaged Windows files")
    ];
    private CancellationTokenSource? healthCancel;
    private bool healthBusy, healthRepairing;
    internal IReadOnlyList<RepairStep> HealthSteps => healthSteps;


    private void SystemHealth_Expanded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender)) return;
        SystemHealthStepsList.ItemsSource ??= healthSteps;
    }

    private async void SystemHealthCheck_Click(object sender, RoutedEventArgs e) => await RunSystemHealthCheckAsync();

    internal async Task RunSystemHealthCheckAsync()
    {
        if (healthBusy) return;
        healthBusy = true;
        healthCancel = new CancellationTokenSource();
        SetHealthButtons();

        var checkStep = healthSteps[0];
        var repairStep = healthSteps[1];
        checkStep.State = "working";
        checkStep.Line = "Checking Windows component store and system files…";
        repairStep.State = "pending";
        SystemHealthChip.Visibility = Visibility.Collapsed;
        SystemHealthRepairButton.Visibility = Visibility.Collapsed;
        SystemHealthStatus.Visibility = Visibility.Collapsed;

        var progress = new Progress<string>(msg => checkStep.Line = msg);
        try
        {
            var result = await SystemHealth.CheckAsync(progress, healthCancel.Token);
            checkStep.State = result.Healthy ? "done" : (healthCancel.IsCancellationRequested ? "failed" : "done");
            checkStep.Line = result.Detail;
            repairStep.State = result.Repairable ? "current" : "notneeded";
            SetHealthChip(result.Summary, result.Healthy ? BadgeTone.Good : BadgeTone.Check);
            SystemHealthRepairButton.Visibility = result.Repairable ? Visibility.Visible : Visibility.Collapsed;
            SystemHealthSummary.Text = result.Summary;
        }
        catch (OperationCanceledException)
        {
            checkStep.State = "failed";
            checkStep.Line = "Stopped before it finished. Nothing was changed.";
            SetHealthChip("Stopped", BadgeTone.Neutral);
        }
        finally
        {
            healthCancel?.Dispose();
            healthCancel = null;
            healthBusy = false;
            SetHealthButtons();
        }
    }

    private async void SystemHealthRepair_Click(object sender, RoutedEventArgs e)
    {
        if (healthBusy) return;
        if (!SystemHealth.IsAdministrator)
        {
            if (!await AskConsent("Restart as administrator?",
                "Repairing Windows system files needs administrator mode. Hush restarts with Windows' own permission prompt; open Repair → System health again after the restart.\n\nNothing has been changed.",
                "Restart as administrator", "Cancel")) return;
            if (await Task.Run(() => ElevatedLauncher(""))) { ExitForRestart(); return; }
            return;
        }

        if (!await AskConsent("Repair Windows system files?",
            "Windows will run DISM RestoreHealth and SFC /scannow to repair damaged system files. Your personal files and apps are not touched. This can take several minutes.",
            "Repair now", "Cancel")) return;

        // A repair must finish (Phase 4A): stopping the Windows repair tools halfway could leave system files half-repaired, so no Cancel is offered.
        healthBusy = true; healthRepairing = true;
        SetHealthButtons();
        SystemHealthMustFinish.Show("This repair must finish. Stopping it halfway could leave Windows' files half-repaired.");
        var repairStep = healthSteps[1];
        repairStep.State = "working";
        repairStep.Line = "Starting Windows system file repair…";

        var progress = new Progress<string>(msg => repairStep.Line = msg);
        using var change = TrackChange("a Windows system file repair");
        try
        {
            var result = await SystemHealth.RepairAsync(progress, CancellationToken.None);
            repairStep.State = result.Ok ? "done" : "failed";
            repairStep.Line = result.Detail;
            SetHealthChip(result.Summary, result.Ok ? BadgeTone.Good : BadgeTone.Check);
            SystemHealthStatus.Text = result.Detail;
            SystemHealthStatus.Visibility = Visibility.Visible;
            if (result.Ok) SystemHealthRepairButton.Visibility = Visibility.Collapsed;
            AppendToolLog("system-health.log", new { at = DateTimeOffset.Now, ok = result.Ok, reboot = result.RebootRecommended, summary = result.Summary });
        }
        finally
        {
            healthBusy = healthRepairing = false;
            SystemHealthMustFinish.Hide();
            SetHealthButtons();
        }
    }

    private void SystemHealthCancel_Click(object sender, RoutedEventArgs e) => healthCancel?.Cancel();

    private void SetHealthButtons()
    {
        SystemHealthCheckButton.IsEnabled = !healthBusy;
        SystemHealthRepairButton.IsEnabled = !healthBusy;
        SystemHealthCancelButton.Visibility = healthBusy && !healthRepairing ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetHealthChip(string text, BadgeTone tone)
    {
        SystemHealthChip.Text = text;
        SystemHealthChip.Tone = tone;
        SystemHealthChip.Visibility = Visibility.Visible;
    }
}
