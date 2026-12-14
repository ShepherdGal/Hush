using System.IO;
using System.Net;
using System.Text.Json;

namespace Hush;

// Repair > Network, round 2 (owner's pick B, December 14, 2026): a picture of the path from this PC to a
// website (This PC, router, internet, website names) with the part that does not answer marked, and each part's fixes under it. The check only reads
// and sends a few small test packets; the fixes that change Windows (renew the address, switch DNS, forget a Wi-Fi network, reset) ask first, save what
// they change where Windows allows a way back, read the result back and say it exactly, and are logged.

internal enum PathState { Unknown, Good, Bad }

// One part of the path after a check: how it went and one short line ("3 ms away", "No answer").
internal sealed record PathPart(string Key, PathState State, string Detail, int? Milliseconds = null);

// The connection this PC uses now: the adapter with a default gateway that is up. Indexes are what netsh takes for "name=".
internal sealed record NetAdapter(string Id, string Name, bool Wireless, IPAddress? Gateway, int? V4Index, int? V6Index, bool Dhcp, string WifiName = "")
{
    internal string Kind => Wireless ? "Wi-Fi" : "Cable";
    internal string Shown => Wireless && WifiName.Length > 0 ? $"Wi-Fi · {WifiName}" : Kind;
}

// Which DNS servers an adapter uses: Automatic (whatever the router gives) or fixed addresses, for IPv4 and IPv6.
internal sealed record DnsSetting(bool Automatic, IReadOnlyList<string> V4, IReadOnlyList<string> V6)
{
    internal static readonly DnsSetting Auto = new(true, [], []);
    internal bool Same(DnsSetting other) => Automatic == other.Automatic
        && (Automatic || V4.SequenceEqual(other.V4, StringComparer.OrdinalIgnoreCase) && V6.SequenceEqual(other.V6, StringComparer.OrdinalIgnoreCase));
}

// The DNS choices offered (public resolvers named by their address only).
internal sealed record DnsChoice(string Key, string Title, DnsSetting Setting);

internal sealed record WifiNetwork(string Name, bool Connected, Guid Interface);

// Delay check: how long each part takes to answer (median of three tries; null = no answer).
internal sealed record NetworkDelays(int? Router, int? Internet, int? Names);

internal static class NetworkPath
{
    internal static readonly string[] Parts = ["pc", "router", "net", "names"];

    // Two public resolvers by address: the internet test pings one, then the other, then opens (and at once closes) a secure-web connection to the first.
    internal static readonly IPAddress[] InternetProbes = [IPAddress.Parse("1.1.1.1"), IPAddress.Parse("9.9.9.9")];

    // A name to look up: the host Hush already asks for updates (no new address is contacted for this).
    internal static string NameProbe => new Uri(UpdateService.ApiRoot).Host;

    internal static readonly DnsChoice[] DnsChoices =
    [
        new("auto", "Automatic (from your router)", DnsSetting.Auto),
        new("a", "Public DNS 1.1.1.1", new(false, ["1.1.1.1", "1.0.0.1"], ["2606:4700:4700::1111", "2606:4700:4700::1001"])),
        new("b", "Public DNS 9.9.9.9", new(false, ["9.9.9.9", "149.112.112.112"], ["2620:fe::fe", "2620:fe::9"])),
        new("c", "Public DNS 8.8.8.8", new(false, ["8.8.8.8", "8.8.4.4"], ["2001:4860:4860::8888", "2001:4860:4860::8844"])),
    ];

    internal static string Describe(DnsSetting setting) =>
        setting.Automatic ? DnsChoices[0].Title
        : DnsChoices.FirstOrDefault(choice => !choice.Setting.Automatic && choice.Setting.V4.SequenceEqual(setting.V4, StringComparer.OrdinalIgnoreCase))?.Title
          ?? (setting.V4.Count > 0 ? string.Join(" and ", setting.V4) : string.Join(" and ", setting.V6));

    // The check, part by part, in order; each part is reported as soon as it is known so the picture lights up as the answers come in.
    internal static async Task<IReadOnlyList<PathPart>> CheckAsync(INetworkToolsSystem system, Action<PathPart> report, CancellationToken token)
    {
        var parts = new List<PathPart>();
        void Say(PathPart part) { parts.Add(part); report(part); }
        var adapter = system.ActiveAdapter();
        if (adapter == null)
        {
            Say(new("pc", PathState.Bad, "Not connected"));
            foreach (string key in Parts.Skip(1)) Say(new(key, PathState.Unknown, "Not checked"));
            return parts;
        }
        Say(new("pc", PathState.Good, adapter.Shown));
        token.ThrowIfCancellationRequested();
        int? router = adapter.Gateway is { } gateway ? await system.PingAsync(gateway, token) : null;
        if (router is int r) Say(new("router", PathState.Good, $"{r} ms away", r));
        token.ThrowIfCancellationRequested();
        int? internet = await InternetAsync(system, token);
        // A router that does not answer a ping still works when the internet answers behind it.
        if (router == null) Say(internet != null ? new("router", PathState.Good, "Works (it does not answer pings)") : new("router", PathState.Bad, "No answer"));
        Say(internet is int i ? new("net", PathState.Good, $"{i} ms away", i) : new("net", PathState.Bad, "No answer"));
        token.ThrowIfCancellationRequested();
        int? names = await system.ResolveAsync(NameProbe, token);
        Say(names is int n ? new("names", PathState.Good, $"{n} ms", n) : new("names", PathState.Bad, "No answer"));
        return parts;
    }

    private static async Task<int?> InternetAsync(INetworkToolsSystem system, CancellationToken token)
    {
        foreach (var address in InternetProbes)
            if (await system.PingAsync(address, token) is int ms) return ms;
        return await system.ConnectAsync(InternetProbes[0], 443, token);
    }

    // The one line over the picture.
    internal static string Verdict(IReadOnlyList<PathPart> parts)
    {
        var bad = parts.FirstOrDefault(part => part.State == PathState.Bad);
        return bad?.Key switch
        {
            null => "Every part answers. Your connection works.",
            "pc" => "This PC is not connected to a network. Check the cable or join a Wi-Fi network.",
            "router" => "Your router does not answer. Restart the router, or renew the address.",
            "net" => "Your router answers, but the internet does not. Restart the router, or ask your provider.",
            _ => "Website names do not answer. The rest of the path works. Switch DNS usually fixes this.",
        };
    }

    internal static async Task<NetworkDelays> MeasureAsync(INetworkToolsSystem system, CancellationToken token)
    {
        var adapter = system.ActiveAdapter();
        async Task<int?> Median(Func<Task<int?>> probe)
        {
            var answers = new List<int>();
            for (int i = 0; i < 3; i++) { token.ThrowIfCancellationRequested(); if (await probe() is int ms) answers.Add(ms); }
            return answers.Count == 0 ? null : answers.Order().ElementAt(answers.Count / 2);
        }
        int? router = adapter?.Gateway is { } gateway ? await Median(() => system.PingAsync(gateway, token)) : null;
        int? internet = adapter == null ? null : await Median(() => InternetAsync(system, token));
        int? names = adapter == null ? null : await system.ResolveAsync(NameProbe, token);
        return new(router, internet, names);
    }

    internal static string DelayNote(NetworkDelays delays) =>
        delays.Router == null && delays.Internet == null && delays.Names == null ? "Nothing answered. Check that this PC is connected."
        : delays.Names == null ? "Website names did not answer. Try Switch DNS."
        : delays.Internet == null ? "The internet did not answer."
        : "Lower is better. Under 50 ms is hard to notice.";
}

// The saved original DNS setting of an adapter, kept BEFORE the first switch (Windows settings\network-dns-changed.json), so Undo can put it back.
// Read with an allow-list: an adapter id that is a GUID and addresses that parse as IP addresses; anything else is ignored.
internal sealed class NetworkDnsHistory(string folder)
{
    internal sealed record Saved(string AdapterId, string AdapterName, bool Automatic, string[] V4, string[] V6, DateTime When);

    private string FilePath => Path.Combine(folder, "network-dns-changed.json");

    // Every adapter whose DNS Hush switched and has not put back (one entry per adapter).
    internal IReadOnlyList<Saved> LoadAll()
    {
        try
        {
            if (!File.Exists(FilePath)) return [];
            var all = JsonSerializer.Deserialize<List<Saved>>(File.ReadAllText(FilePath)) ?? [];
            return all.Where(Valid).Select(saved => saved with { AdapterName = saved.AdapterName.Length > 80 ? saved.AdapterName[..80] : saved.AdapterName })
                .GroupBy(saved => saved.AdapterId, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return []; }
    }

    private static bool Valid(Saved? saved) => saved is { AdapterId: not null, AdapterName: not null, V4: not null, V6: not null }
        && Guid.TryParse(saved.AdapterId.Trim('{', '}'), out _)
        && saved.V4.Concat(saved.V6).All(address => IPAddress.TryParse(address, out _))
        && (saved.Automatic || saved.V4.Length + saved.V6.Length > 0);

    internal Saved? Load(string adapterId) => LoadAll().FirstOrDefault(saved => saved.AdapterId.Equals(adapterId, StringComparison.OrdinalIgnoreCase));

    // Keeps the first original: a second switch never overwrites the way back.
    internal void SaveFirst(NetAdapter adapter, DnsSetting original)
    {
        var all = LoadAll().ToList();
        if (all.Any(saved => saved.AdapterId.Equals(adapter.Id, StringComparison.OrdinalIgnoreCase))) return;
        all.Add(new(adapter.Id, adapter.Name, original.Automatic, [.. original.V4], [.. original.V6], DateTime.Now));
        Write(all);
    }

    internal void Clear(string adapterId) => Write(LoadAll().Where(saved => !saved.AdapterId.Equals(adapterId, StringComparison.OrdinalIgnoreCase)).ToList());

    private void Write(List<Saved> all)
    {
        Directory.CreateDirectory(folder);
        if (all.Count == 0) { try { File.Delete(FilePath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } return; }
        File.WriteAllText(FilePath, JsonSerializer.Serialize(all));
    }
}
