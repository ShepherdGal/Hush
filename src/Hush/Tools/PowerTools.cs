using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace Hush;

// Performance > CPU & Power (Phase C + Hush Ultimate Performance Plan):
// Reads Windows power plans via powercfg /list, switches plans with Undo support,
// creates & activates the tuned "Hush Ultimate Performance Plan", and audits active wake timers.

internal sealed record PowerPlanInfo(string Guid, string Name, bool IsActive);

internal sealed record WakeTimerInfo(string Owner, string Type, string ExpiresAt, string Reason);

// WakeNote: set when the wake timers could not be read (needs administrator mode, or an answer Hush cannot read); the list is then not "nothing".
internal sealed record PowerSnapshot(IReadOnlyList<PowerPlanInfo> Plans, IReadOnlyList<WakeTimerInfo> WakeTimers, string? WakeNote = null);

internal sealed record PowerActionResult(bool Ok, string Message, string? ActiveGuid = null);

internal interface IPowerToolsSystem
{
    Task<PowerSnapshot> ReadAsync(CancellationToken token);
    Task<PowerActionResult> SetActivePlanAsync(string guid, CancellationToken token);
    Task<PowerActionResult> CreateAndActivateHushUltimatePlanAsync(CancellationToken token);
}

internal sealed partial class RealPowerToolsSystem : IPowerToolsSystem
{
    internal const string HushUltimatePlanName = "Hush Ultimate Performance Plan";
    private const string UltimateTemplateGuid = "e9a42b02-d5df-448d-aa00-03f14749eb61";
    private const string HighPerfFallbackGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";

    [GeneratedRegex(@"([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\s+\((.+)\)(\s*\*)?\s*$", RegexOptions.Compiled)]
    private static partial Regex PlanRegex();

    [GeneratedRegex(@"([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})", RegexOptions.Compiled)]
    private static partial Regex GuidRegex();

    public async Task<PowerSnapshot> ReadAsync(CancellationToken token)
    {
        string listOut = await RunPowerCfgAsync("/list", token);
        if (!WindowsSystemTools.IsElevated())
            return new PowerSnapshot(ParsePlans(listOut), [], "Administrator mode is needed to see what can wake this PC.");
        string wakeOut = await RunPowerCfgAsync("/waketimers", token);
        var timers = ParseWakeTimers(wakeOut);
        return new PowerSnapshot(ParsePlans(listOut), timers, timers.Count == 0 && !WakeAnswerIsEmpty(wakeOut) ? "Windows' answer about wake timers could not be read." : null);
    }

    public async Task<PowerActionResult> SetActivePlanAsync(string guid, CancellationToken token)
    {
        if (!Guid.TryParse(guid, out var parsed))
            return new PowerActionResult(false, "Invalid power plan identifier.");
        string output = await RunPowerCfgAsync($"/setactive {parsed:D}", token);
        var verify = ParsePlans(await RunPowerCfgAsync("/list", token));
        bool active = verify.Any(p => p.IsActive && p.Guid.Equals(parsed.ToString("D"), StringComparison.OrdinalIgnoreCase));
        return active
            ? new PowerActionResult(true, "Power plan switched.", parsed.ToString("D"))
            : new PowerActionResult(false, output.Length > 0 ? output : "Could not switch the power plan.");
    }

    public async Task<PowerActionResult> CreateAndActivateHushUltimatePlanAsync(CancellationToken token)
    {
        var existing = ParsePlans(await RunPowerCfgAsync("/list", token))
            .FirstOrDefault(p => p.Name.Equals(HushUltimatePlanName, StringComparison.OrdinalIgnoreCase));

        string? targetGuid = existing?.Guid;
        if (targetGuid == null)
        {
            string dupOut = await RunPowerCfgAsync($"/duplicatescheme {UltimateTemplateGuid}", token);
            targetGuid = ParseDuplicatedGuid(dupOut);
            if (targetGuid == null)
            {
                dupOut = await RunPowerCfgAsync($"/duplicatescheme {HighPerfFallbackGuid}", token);
                targetGuid = ParseDuplicatedGuid(dupOut);
            }
            if (targetGuid == null)
                return new PowerActionResult(false, "Could not create the Hush Ultimate Performance Plan from Windows' power templates.");

            await RunPowerCfgAsync(
                $"/changename {targetGuid} \"{HushUltimatePlanName}\" \"Created by Hush: keeps the processor at full clock, never parks cores and keeps USB, PCIe and disks awake. Uses more power and makes more heat.\"",
                token);
        }

        // Apply true Ultimate Performance AC settings cleanly (ignore unsupported subgroups on specific hardware)
        string[] settings =
        [
            $"/setacvalueindex {targetGuid} SUB_PROCESSOR PROCTHROTTLEMIN 100",
            $"/setacvalueindex {targetGuid} SUB_PROCESSOR PROCTHROTTLEMAX 100",
            $"/setacvalueindex {targetGuid} SUB_PROCESSOR CPMINCORES 100",
            $"/setacvalueindex {targetGuid} SUB_PROCESSOR PERFBOOSTMODE 2",
            $"/setacvalueindex {targetGuid} SUB_DISK DISKIDLE 0",
            $"/setacvalueindex {targetGuid} 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226 0",
            $"/setacvalueindex {targetGuid} SUB_PCIEXPRESS ASPM 0",
        ];
        foreach (string args in settings)
        {
            if (token.IsCancellationRequested) break;
            await RunPowerCfgAsync(args, token);
        }

        var activated = await SetActivePlanAsync(targetGuid, token);
        return activated.Ok
            ? new PowerActionResult(true, $"{HushUltimatePlanName} is now active.", targetGuid)
            : activated;
    }

    internal static string? ParseDuplicatedGuid(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var m = GuidRegex().Match(output);
        return m.Success ? m.Groups[1].Value : null;
    }

    internal static IReadOnlyList<PowerPlanInfo> ParsePlans(string output)
    {
        var plans = new List<PowerPlanInfo>();
        if (string.IsNullOrWhiteSpace(output)) return plans;
        foreach (string line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var m = PlanRegex().Match(line);
            if (!m.Success) continue;
            plans.Add(new PowerPlanInfo(
                m.Groups[1].Value.Trim(),
                m.Groups[2].Value.Trim(),
                m.Groups[3].Success));
        }
        return plans;
    }

    // English Windows says "There are no active wake timers in the system."; an empty answer means the same.
    internal static bool WakeAnswerIsEmpty(string output) =>
        string.IsNullOrWhiteSpace(output) || output.Contains("no active wake timers", StringComparison.OrdinalIgnoreCase);

    // powercfg /waketimers (English): "Timer set by [SERVICE] \Device\...\svchost.exe (SystemEventsBroker) expires at 3:15:00 AM on 11/27/2026."
    // followed by an indented "Reason: ..." line. Older builds put "Timer expires at ..." on its own line; both are read.
    internal static IReadOnlyList<WakeTimerInfo> ParseWakeTimers(string output)
    {
        var timers = new List<WakeTimerInfo>();
        if (WakeAnswerIsEmpty(output)) return timers;

        string? owner = null, type = null, expires = null, reason = null;
        void Flush()
        {
            if (owner != null || expires != null)
                timers.Add(new WakeTimerInfo(owner ?? "Windows", type ?? "Timer", expires ?? "Scheduled", reason ?? ""));
            owner = type = expires = reason = null;
        }

        foreach (string raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.StartsWith("Timer set by", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                int bracket = line.IndexOf('[', StringComparison.Ordinal), endBracket = line.IndexOf(']', StringComparison.Ordinal);
                type = bracket >= 0 && endBracket > bracket ? line[(bracket + 1)..endBracket] : "Timer";
                string rest = (endBracket >= 0 ? line[(endBracket + 1)..] : line["Timer set by".Length..]).Trim();
                int at = rest.LastIndexOf(" expires at ", StringComparison.OrdinalIgnoreCase);
                if (at >= 0)
                {
                    expires = rest[(at + " expires at ".Length)..].Trim().TrimEnd('.').Replace(" on ", " ", StringComparison.OrdinalIgnoreCase);
                    rest = rest[..at].Trim();
                }
                owner = rest.TrimEnd('.');
                if (string.IsNullOrWhiteSpace(owner)) owner = "Windows";
            }
            else if (line.StartsWith("Timer expires at", StringComparison.OrdinalIgnoreCase))
            {
                expires = line["Timer expires at".Length..].Trim().TrimEnd('.');
            }
            else if (line.StartsWith("Reason:", StringComparison.OrdinalIgnoreCase))
            {
                reason = line["Reason:".Length..].Trim();
            }
        }
        Flush();
        return timers;
    }

    private static async Task<string> RunPowerCfgAsync(string args, CancellationToken token)
    {
        try
        {
            var result = await ToolRunner.RunAsync(new ToolStart { File = WindowsTool.In("powercfg.exe"), CommandLine = args, Limit = TimeSpan.FromMinutes(1) }, token);
            if (!result.Exited) return "";
            return (result.Output + "\n" + result.Error).Trim();
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return "";
        }
    }
}
