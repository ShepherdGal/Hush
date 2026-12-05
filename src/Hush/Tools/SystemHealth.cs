using System.Diagnostics;
using System.IO;
using System.Text;

namespace Hush;

// Repair > System health: guided 2-step Windows system file & component store check/repair.
// Step 1 is read-only (DISM /CheckHealth + SFC /verifyonly). Step 2 (DISM /RestoreHealth + SFC /scannow) is opt-in and requires admin.
// This is a repair tool, never a cleanup: DISM is only ever started with /CheckHealth or /RestoreHealth (SilentToolChecks enforces it).
// Both tools need administrator mode. DISM is asked for English answers (/English) so they can be read on every Windows language;
// SFC has no such switch and writes UTF-16 when its output is redirected, so its bytes are decoded first and an answer that still
// cannot be read is reported as "could not be read", never as healthy.

internal sealed record HealthCheckResult(bool Healthy, bool Repairable, bool RebootRecommended, string Summary, string Detail);

internal sealed record HealthRepairResult(bool Ok, bool RebootRecommended, string Summary, string Detail);

internal interface ISystemHealthSystem
{
    bool IsAdministrator { get; }
    Task<HealthCheckResult> CheckAsync(IProgress<string>? progress, CancellationToken token);
    Task<HealthRepairResult> RepairAsync(IProgress<string>? progress, CancellationToken token);
}

internal sealed class RealSystemHealthSystem : ISystemHealthSystem
{
    public bool IsAdministrator => WindowsSystemTools.IsElevated();

    public async Task<HealthCheckResult> CheckAsync(IProgress<string>? progress, CancellationToken token)
    {
        if (!IsAdministrator)
            return new(false, false, false, "Needs administrator mode", "Windows only lets administrators check its system files. Nothing was checked.");

        progress?.Report("Checking Windows component store (read-only)…");
        var dism = await RunToolAsync("dism.exe", "/Online /English /Cleanup-Image /CheckHealth", token);
        if (token.IsCancellationRequested)
            return new(false, false, false, "Check canceled", "The system health check was stopped.");

        progress?.Report("Verifying Windows system files (read-only)…");
        var sfc = await RunToolAsync("sfc.exe", "/verifyonly", token);
        if (token.IsCancellationRequested)
            return new(false, false, false, "Check canceled", "The system health check was stopped.");

        return Interpret(dism.ExitCode, dism.Output, sfc.Output);
    }

    // What the two answers mean. "Healthy" only when both said so in words; anything unreadable says so.
    internal static HealthCheckResult Interpret(int dismExit, string dismOut, string sfcOut)
    {
        bool dismClean = dismExit == 0 && dismOut.Contains("No component store corruption detected", StringComparison.OrdinalIgnoreCase);
        bool dismRepairable = dismOut.Contains("repairable", StringComparison.OrdinalIgnoreCase) && !dismOut.Contains("not repairable", StringComparison.OrdinalIgnoreCase);
        bool dismBroken = dismOut.Contains("not repairable", StringComparison.OrdinalIgnoreCase);
        bool sfcClean = sfcOut.Contains("did not find any integrity violations", StringComparison.OrdinalIgnoreCase);
        bool sfcFound = sfcOut.Contains("found integrity violations", StringComparison.OrdinalIgnoreCase);

        if (dismClean && sfcClean)
            return new(true, false, false, "Healthy", "No component store corruption or system file integrity issues were found.");

        bool issues = dismRepairable || dismBroken || sfcFound;
        var detail = new StringBuilder();
        if (dismRepairable) detail.Append("Component store damage was found that Windows can repair. ");
        if (dismBroken) detail.Append("Component store damage was found that Windows reports as not repairable. ");
        if (sfcFound) detail.Append("Some Windows system files are damaged. ");
        if (!dismClean && !dismRepairable && !dismBroken) detail.Append("DISM's answer could not be read. ");
        if (!sfcClean && !sfcFound) detail.Append("SFC's answer could not be read (it may only answer in your Windows language). ");
        return new(false, dismRepairable || sfcFound, false, issues ? "Issues found" : "Could not read the result", detail.ToString().Trim());
    }

    public async Task<HealthRepairResult> RepairAsync(IProgress<string>? progress, CancellationToken token)
    {
        progress?.Report("Restoring Windows component store (DISM)…");
        var dism = await RunToolAsync("dism.exe", "/Online /English /Cleanup-Image /RestoreHealth", token);
        if (token.IsCancellationRequested)
            return new(false, false, "Repair canceled", "The system repair was stopped.");

        progress?.Report("Repairing protected Windows system files (SFC)…");
        var sfc = await RunToolAsync("sfc.exe", "/scannow", token);
        if (token.IsCancellationRequested)
            return new(false, false, "Repair canceled", "The system repair was stopped.");

        bool ok = dism.ExitCode == 0 && sfc.ExitCode == 0;
        bool reboot = dism.Output.Contains("restart", StringComparison.OrdinalIgnoreCase)
            || sfc.Output.Contains("restart", StringComparison.OrdinalIgnoreCase)
            || sfc.Output.Contains("successfully repaired", StringComparison.OrdinalIgnoreCase);
        return ok
            ? new(true, reboot, "Repair finished", reboot ? "Windows repaired system files. Restart your PC to finish applying changes." : "Windows component store and system files were repaired.")
            : new(false, reboot, "Repair finished with issues", "Some items could not be repaired automatically. Restart your PC and run the check again.");
    }

    // SFC writes UTF-16 (every other byte zero for Latin text) when redirected; DISM writes the console code page. Decode by what the bytes are.
    internal static string Decode(byte[] bytes)
    {
        if (bytes.Length == 0) return "";
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        int zeros = 0, sample = Math.Min(bytes.Length, 4096);
        for (int i = 1; i < sample; i += 2) if (bytes[i] == 0) zeros++;
        if (zeros > sample / 4) return Encoding.Unicode.GetString(bytes);
        return Encoding.UTF8.GetString(bytes);
    }

    private static async Task<(int ExitCode, string Output)> RunToolAsync(string exe, string args, CancellationToken token)
    {
        try
        {
            // A repair can take long on a slow PC; the limit only stops a tool that hangs for good. Output is decoded per tool (UTF-16 or UTF-8).
            var result = await ToolRunner.RunAsync(new ToolStart { File = WindowsTool.In(exe), CommandLine = args, Limit = TimeSpan.FromHours(2), Decode = Decode }, token);
            if (result.End == ToolEnd.Canceled) return (-1, "");
            return (result.ExitCode, result.Output + "\n" + result.Error);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (-1, ex.Message);
        }
    }
}
