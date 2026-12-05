using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Hush;

// Storage > SSD TRIM (Phase B): reads fixed drives and their media type (NVMe SSD / SSD / HDD) on a worker thread,
// and runs TRIM (Optimize-Volume -ReTrim) for SSDs only (never defragments an SSD).

internal enum DriveMediaKind
{
    Unknown,
    Ssd,
    NvmeSsd,
    Hdd
}

internal sealed record DriveOptimizeInfo(string Root, string Letter, string Label, DriveMediaKind Media, long TotalBytes, long FreeBytes, string StatusNote);

internal sealed record DriveOptimizeResult(bool Ok, string Message);

internal interface IDriveOptimizeSystem
{
    bool IsAdministrator { get; }
    Task<IReadOnlyList<DriveOptimizeInfo>> ListDrivesAsync(CancellationToken token);
    Task<DriveOptimizeResult> TrimDriveAsync(string letter, CancellationToken token);
}

internal sealed class RealDriveOptimizeSystem : IDriveOptimizeSystem
{
    private const string PowerShellCommand =
        "Get-Partition | Where-Object { $_.DriveLetter } | ForEach-Object { " +
        "$d = Get-Disk -Number $_.DiskNumber -ErrorAction SilentlyContinue; " +
        "$p = if ($d) { Get-PhysicalDisk -ErrorAction SilentlyContinue | Where-Object { $_.DeviceId -eq $d.Number } | Select-Object -First 1 } else { $null }; " +
        "[PSCustomObject]@{ Letter = [string]$_.DriveLetter; Media = if ($p) { [string]$p.MediaType } else { '' }; Bus = if ($p) { [string]$p.BusType } else { '' } } " +
        "} | ConvertTo-Json -Compress";

    public bool IsAdministrator => WindowsSystemTools.IsElevated();

    public async Task<IReadOnlyList<DriveOptimizeInfo>> ListDrivesAsync(CancellationToken token)
    {
        var drives = await Task.Run(MainWindow.DiskDrivesFactory, token);
        var mediaByLetter = await QueryMediaTypesAsync(token);
        var result = new List<DriveOptimizeInfo>(drives.Count);
        foreach (var drive in drives)
        {
            string letter = drive.Root.TrimEnd('\\', ':');
            var media = mediaByLetter.TryGetValue(letter, out var kind) ? kind : DriveMediaKind.Unknown;
            string note = media switch
            {
                DriveMediaKind.NvmeSsd or DriveMediaKind.Ssd => "SSDs use TRIM to keep write speed steady — defragmentation is never run.",
                DriveMediaKind.Hdd => "Hard disk drive — TRIM applies to SSDs only.",
                _ => "Media type could not be confirmed; TRIM is safe to run on SSDs."
            };
            result.Add(new(drive.Root, letter, drive.Label, media, drive.TotalBytes, drive.FreeBytes, note));
        }
        return result;
    }

    public async Task<DriveOptimizeResult> TrimDriveAsync(string letter, CancellationToken token)
    {
        string cleanLetter = letter.Trim().TrimEnd(':', '\\');
        if (cleanLetter.Length != 1 || !char.IsAsciiLetter(cleanLetter[0]))
            return new(false, "Invalid drive letter.");

        try
        {
            var result = await ToolRunner.RunAsync(new ToolStart
            {
                File = WindowsTool.PowerShell,
                Arguments = ["-NoProfile", "-NonInteractive", "-Command", $"Optimize-Volume -DriveLetter {cleanLetter} -ReTrim -Verbose"],
                Limit = TimeSpan.FromHours(1),
            }, token);
            if (result.End == ToolEnd.Canceled) return new(false, "TRIM was canceled.");
            if (result.End == ToolEnd.TimedOut) return new(false, "TRIM took too long and was stopped.");
            if (result.ExitCode == 0)
                return new(true, $"TRIM completed on drive {cleanLetter}:.");
            string err = result.Error.Trim();
            if (err.Length == 0) err = result.Output.Trim();
            return new(false, err.Length > 0 ? err : $"Windows returned exit code {result.ExitCode}.");
        }
        catch (OperationCanceledException)
        {
            return new(false, "TRIM was canceled.");
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new(false, ex.Message);
        }
    }

    private static async Task<Dictionary<string, DriveMediaKind>> QueryMediaTypesAsync(CancellationToken token)
    {
        var map = new Dictionary<string, DriveMediaKind>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var result = await ToolRunner.RunAsync(new ToolStart
            {
                File = WindowsTool.PowerShell,
                CommandLine = $"-NoProfile -NonInteractive -Command \"{PowerShellCommand}\"",
                Limit = TimeSpan.FromMinutes(1),
            }, token);
            if (!result.Exited || result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output)) return map;
            return ParseMediaJson(result.Output);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            return map;
        }
    }

    internal static Dictionary<string, DriveMediaKind> ParseMediaJson(string json)
    {
        var map = new Dictionary<string, DriveMediaKind>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return map;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray()) AddEntry(item, map);
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                AddEntry(doc.RootElement, map);
            }
        }
        catch (JsonException) { }
        return map;
    }

    private static void AddEntry(JsonElement item, Dictionary<string, DriveMediaKind> map)
    {
        string letter = item.TryGetProperty("Letter", out var l) ? (l.GetString() ?? "").Trim() : "";
        if (letter.Length == 0) return;
        string media = item.TryGetProperty("Media", out var m) ? (m.GetString() ?? "") : "";
        string bus = item.TryGetProperty("Bus", out var b) ? (b.GetString() ?? "") : "";
        var kind = DriveMediaKind.Unknown;
        if (bus.Contains("NVMe", StringComparison.OrdinalIgnoreCase)) kind = DriveMediaKind.NvmeSsd;
        else if (media.Contains("SSD", StringComparison.OrdinalIgnoreCase)) kind = DriveMediaKind.Ssd;
        else if (media.Contains("HDD", StringComparison.OrdinalIgnoreCase)) kind = DriveMediaKind.Hdd;
        map[letter] = kind;
    }
}
