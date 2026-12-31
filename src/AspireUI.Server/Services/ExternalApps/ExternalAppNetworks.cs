using System.Net;
using System.Net.Sockets;
using AspireUI.Server.Models;

namespace AspireUI.Server.Services.ExternalApps;

/// <summary>
/// The addresses of the networks AspireUI makes for external apps. Docker has some thirty networks to give away by itself, for
/// everybody on the host. Which slice of the range belongs to which network is in <see cref="ExternalAppStore"/>.
/// </summary>
public static class ExternalAppNetworks
{
    public const string Setting = "ASPIREUI_EXTERNAL_APPS_NETWORKS";
    public const string Misconfigured = Setting + " is not a range for the networks of external apps. It has to be like 10.200.0.0/16: "
        + "at least a /27, inside 10.0.0.0/8, 100.64.0.0/10, 172.16.0.0/12, 192.168.0.0/16 or 198.18.0.0/15.";
    public const string RefusedSetting = "ASPIREUI_EXTERNAL_APPS_REFUSED";
    public const string RefusedMisconfigured = RefusedSetting + " cannot be read. It has to be ranges like 203.0.112.0/22, separated by a semicolon.";
    public const string NoAddresses = "The Docker host has no free network addresses for this app. An administrator of AspireUI can give external apps another range.";

    /// <summary>
    /// Eight addresses for each network. The most any of them needs is five: its own, the broadcast address, that of the
    /// host, and two containers.
    /// </summary>
    public const int SlicePrefix = 29;
    public const int SliceSize = 1 << (32 - SlicePrefix);
    private const int SmallestRange = 27;   // two networks of an environment and one of a build

    /// <summary>For tests of network devices, so hardly anybody has it in use.</summary>
    public static readonly IPNetwork Default = IPNetwork.Parse("198.18.0.0/15");

    // All of them are refused as a destination by the gateways and by the proxy of a build: no declared host may lead to another app.
    private static readonly IPNetwork[] Allowed =
        [.. new[] { "10.0.0.0/8", "100.64.0.0/10", "172.16.0.0/12", "192.168.0.0/16", "198.18.0.0/15" }.Select(r => IPNetwork.Parse(r))];

    /// <summary>The range of the setting, or the default without one. Null when it is none.</summary>
    public static IPNetwork? Range(string? setting) =>
        string.IsNullOrWhiteSpace(setting) ? Default : Read(setting.Trim()) is { PrefixLength: <= SmallestRange } range && IsAllowed(range) ? range : null;

    /// <summary>Whether a text is what the store gives to a network, and can be written into a file as it is.</summary>
    public static bool IsSlice(string text) => Read(text) is { PrefixLength: SlicePrefix } slice && slice.ToString() == text && IsAllowed(slice);

    private static bool IsAllowed(IPNetwork range) => Allowed.Any(a => a.PrefixLength <= range.PrefixLength && a.Contains(range.BaseAddress));

    // An address inside a network is no network: whoever wrote it may have meant another one.
    private static IPNetwork? Read(string text) =>
        text.Split('/') is [var address, _] && IPAddress.TryParse(address, out var written) && IPNetwork.TryParse(text, out var range) && range.BaseAddress.Equals(written)
        && (written.AddressFamily == AddressFamily.InterNetworkV6 || range.ToString() == text) ? range : null;

    public static bool Overlap(IPNetwork a, IPNetwork b) => a.Contains(b.BaseAddress) || b.Contains(a.BaseAddress);

    /// <summary>Whether Docker refused a network for its addresses, or Compose for one that is still there with other ones.</summary>
    public static bool IsRefusal(string log) =>
        log.Contains("overlap", StringComparison.OrdinalIgnoreCase) || log.Contains("needs to be recreated", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Makes an isolated network with addresses from the records. Null when there are none left; otherwise what docker said.
    /// </summary>
    public static DeployResult? Create(ExternalAppStore store, string holder, string name, string network, string label, Func<string[], DeployResult> run)
    {
        var others = new List<IPNetwork>();
        for (var tries = 1; ; tries++)
        {
            if (store.Subnets(holder, [name], others, out _) is not [var subnet]) return null;
            var made = run(["network", "create", "--internal", "--ipv6=false", "--opt", ExternalAppProbe.IsolatedNetwork, "--subnet", subnet, "--label", label, network]);
            if (made.Ok || !IsRefusal(made.Log)) return made;
            if (tries == 4) return null;
            others = [.. InUse(run), .. others, IPNetwork.Parse(subnet)];
            store.FreeSubnets(holder, name);
        }
    }

    /// <summary>The ranges Docker has given away already. Those it does not tell are found one refusal later.</summary>
    public static List<IPNetwork> InUse(Func<string[], DeployResult> run)
    {
        static string[] Words(DeployResult said) => said.Log.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var all = run(["network", "ls", "--quiet"]);
        if (!all.Ok || Words(all) is not { Length: > 0 } ids) return [];
        // Also when one of them is gone by now: what docker says of the others counts.
        var said = run(["network", "inspect", "--format", "{{range .IPAM.Config}}{{.Subnet}} {{end}}", .. ids]);
        return [.. Words(said).Select(w => IPNetwork.TryParse(w, out var range) ? range : (IPNetwork?)null).OfType<IPNetwork>()];
    }

    /// <summary>
    /// More ranges no declared host and no build may lead to, separated by ";" or ",". Null when one of them is none, or may take in
    /// the IPv4 addresses in IPv6 form, which begin with 80 bits of zero: see <see cref="ExternalAppGateway.RefusedRanges"/>.
    /// </summary>
    public static IReadOnlyList<string>? Refused(string? setting)
    {
        var ranges = (setting ?? "").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Read).ToList();
        return ranges.All(r => r is { PrefixLength: > 0 } range
                // Not with Contains: that of .NET 10 says yes for 2001:db8::/48.
                && (range.BaseAddress.AddressFamily == AddressFamily.InterNetwork || range.BaseAddress.GetAddressBytes().Take(10).Any(b => b != 0)))
            ? [.. ranges.Select(r => r!.Value.ToString())] : null;
    }
}
