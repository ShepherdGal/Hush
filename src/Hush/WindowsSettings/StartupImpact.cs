using System.Diagnostics.Eventing.Reader;
using System.IO;

namespace Hush;

// Tweaks > Startup: read-only reader for Windows' own measurement of the last boot
// (Event ID 100 in Microsoft-Windows-Diagnostics-Performance/Operational, field "BootTime" in milliseconds).
// Owner, November 28, 2026: no guessed per-app impact; only this real number is shown.

internal sealed record BootTimingSnapshot(bool Recorded, TimeSpan? TotalBoot, string Summary);

internal interface IStartupImpactSystem
{
    BootTimingSnapshot ReadLastBoot();
}

internal sealed class RealStartupImpactSystem : IStartupImpactSystem
{
    private const string NotRecorded = "Last boot time: not recorded by Windows";

    public BootTimingSnapshot ReadLastBoot()
    {
        try
        {
            var query = new EventLogQuery("Microsoft-Windows-Diagnostics-Performance/Operational", PathType.LogName, "*[System[(EventID=100)]]")
            {
                ReverseDirection = true
            };
            using var reader = new EventLogReader(query);
            using var record = reader.ReadEvent() as EventLogRecord;
            if (record == null) return new(false, null, NotRecorded);
            // The field is read by its name: its position differs between Windows versions (the first field is a format version, not the time).
            using var selector = new EventLogPropertySelector(["Event/EventData/Data[@Name='BootTime']"]);
            var values = record.GetPropertyValues(selector);
            return values.Count > 0 && long.TryParse(values[0]?.ToString(), out long ms) && ms > 0
                ? FromMilliseconds(ms)
                : new(false, null, NotRecorded);
        }
        catch (UnauthorizedAccessException)
        {
            return new(false, null, "Last boot time: needs administrator mode to read");
        }
        catch (Exception ex) when (ex is EventLogException or IOException)
        {
            return new(false, null, NotRecorded);
        }
    }

    internal static BootTimingSnapshot FromMilliseconds(long ms)
    {
        var span = TimeSpan.FromMilliseconds(ms);
        return new(true, span, $"Last Windows boot: {span.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture)} s");
    }
}
