using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AspireUI.Server.Models;

namespace AspireUI.Server.Services.ExternalApps;

/// <summary>
/// What the file is made of. <c>Deploy</c> as the caller sent it, with values and not references;
/// <c>Gateway</c> is the configuration of the gateway, <c>PrivateOrigins</c> are those of the token,
/// <c>AppId</c> is our id of the app, by which its containers and networks are found again. <c>User</c>, <c>Inner</c> and
/// <c>Outer</c> are its user and the addresses of its two networks from the records; without them nothing is written.
/// </summary>
public record ExternalComposeInput(string Image, ExternalDeploy Deploy, ExternalAppLimits Limits, int HostPort,
    string Gateway = ExternalAppCompose.ClosedGateway, string? Runtime = null, IReadOnlyList<string>? PrivateOrigins = null, string AppId = "",
    string User = "", string Inner = "", string Outer = "");

/// <summary>
/// The only compose file an external app can have. Nothing of it comes from a caller but values, and each of them
/// is written so that it can be nothing else.
/// </summary>
public static class ExternalAppCompose
{
    public const string GatewayImage = "haproxy:3.2.29-alpine@sha256:b0277d2d1dd31051fc74fe5f81b3ed1c9df10046b43a5ec3cf7eb3ce1e7a7d62";

    public const double LeastCpus = 0.01;   // docker refuses less
    public const int LeastMemoryMb = 6;     // docker refuses less

    /// <summary>
    /// Lets nothing in and nothing out. 503, as when the app does not answer: what waits for the app is not misled.
    /// maxconn, because without one HAProxy takes memory for as many connections as the host allows files; nbthread,
    /// because without one it starts a thread for each CPU, and it may have 64 processes only.
    /// </summary>
    public const string ClosedGateway = "global\n  maxconn 512\n  nbthread 1\ndefaults\n  mode http\n  timeout connect 5s\n  timeout client 30s\n"
        + "  timeout server 30s\nfrontend closed\n  bind :8080\n  http-request deny deny_status 503\n";

    public static bool IsVariable(string name) => Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z") && !IsOurs(name);
    private static bool IsOurs(string name) => name is "PORT" or "DATA_DIR";

    /// <summary>The name in an origin like <c>https://api.example.com</c>; null for anything else: another port, a path, an address.</summary>
    public static string? HostOf(string? origin) =>
        origin?.StartsWith("https://", StringComparison.Ordinal) == true && IsName(origin["https://".Length..]) ? origin["https://".Length..] : null;

    /// <summary>A DNS name of two parts or more in lower case. One part could be the name of a container.</summary>
    public static bool IsName(string name) =>
        name.Length <= 253 && Regex.IsMatch(name, @"\A(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z](?:[a-z0-9-]{0,61}[a-z0-9])?\z");

    /// <summary>The whole file. Throws when something could not be written safely, whoever forgot to check it before.</summary>
    public static string Write(ExternalComposeInput input)
    {
        var (deploy, limits) = (input.Deploy, input.Limits);
        // Down and not to the nearest, and never to zero, which is "no limit" for docker.
        var cpus = Math.Floor(Math.Min(deploy.Cpus ?? limits.Cpus, limits.Cpus) * 1000) / 1000;
        var memory = Math.Min(deploy.MemoryMb ?? limits.MemoryMb, limits.MemoryMb);
        Require(ExternalAppNetworks.IsSlice(input.Inner) && ExternalAppNetworks.IsSlice(input.Outer) && input.Inner != input.Outer, "addresses of the networks");
        Require(Regex.IsMatch(input.User, @"\A([1-9][0-9]{5,8}):\1\z"), "user");   // never root or one of the image
        Require(cpus >= LeastCpus && memory >= LeastMemoryMb && limits.Pids > 0, "limits");
        Require(deploy.Port is > 0 and <= 65535 && input.HostPort is > 0 and <= 65535, "port");
        Require(deploy.Env.Keys.All(IsVariable), "names of the environment");
        var reach = ExternalAppGateway.Reach(deploy.Hosts, input.PrivateOrigins ?? []);
        Require(reach is not null, "hosts");
        var (names, origins) = reach!.Value;

        // To the app each name is the gateway. An origin with an address has none; the app reaches it as "gateway".
        var links = string.Join(", ", names.Concat(origins.Where(o => o.HostNameType == UriHostNameType.Dns).Select(o => o.Host)).Distinct().Select(h => Text("gateway:" + h)));
        // The names too: "null" and "true" are none to YAML when they stand there bare.
        var environment = string.Concat(deploy.Env.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"\n      {Text(e.Key)}: {Text(e.Value)}"));
        var runtime = input.Runtime is { } name ? $"\n    runtime: {Text(name)}" : "";
        // The volume with "nocopy": otherwise docker fills an empty one from the image at the first start, and gives
        // it the owner of the folder there, which is mostly root. The app could not write to it.
        // The image is only ever a local one: no registry is asked for it when it is missing.
        return $$"""
            services:
              app:
                image: {{Text(input.Image)}}
                pull_policy: never
                user: {{Text(input.User)}}
                read_only: true
                cap_drop: [ALL]
                security_opt: ["no-new-privileges:true"]
                cpus: {{cpus.ToString("0.###", CultureInfo.InvariantCulture)}}
                mem_limit: {{memory}}m
                memswap_limit: {{memory}}m
                pids_limit: {{limits.Pids}}
                tmpfs: ["/tmp:size=64m,mode=1777"]
                volumes: [{ type: volume, source: data, target: /data, volume: { nocopy: true } }]
                networks: [inner]
                links: [{{links}}]
                labels: { {{ExternalAppBuilder.Label}}: {{Text(input.AppId)}} }
                environment:
                  PORT: "{{deploy.Port}}"
                  DATA_DIR: "/data"
            """.ReplaceLineEndings("\n") + environment + runtime + "\n" + $$"""
                logging: { driver: json-file, options: { max-size: "5m", max-file: "2" } }
                restart: unless-stopped
              gateway:
                image: {{Text(GatewayImage)}}
                cap_drop: [ALL]
                security_opt: ["no-new-privileges:true"]
                cpus: 0.25
                mem_limit: 64m
                pids_limit: 64
                configs: [{ source: gateway, target: /usr/local/etc/haproxy/haproxy.cfg }]
                networks: [inner, outer]
                labels: { {{ExternalAppBuilder.Label}}: {{Text(input.AppId)}} }
                ports: ["{{input.HostPort}}:{{ExternalAppGateway.InboundPort(origins)}}"]
                logging: { driver: json-file, options: { max-size: "1m", max-file: "2" } }
                restart: unless-stopped
            networks:
              inner: { internal: true, enable_ipv6: false, driver_opts: { com.docker.network.bridge.gateway_mode_ipv4: isolated }, ipam: { config: [{ subnet: {{Text(input.Inner)}} }] }, labels: { {{ExternalAppBuilder.Label}}: {{Text(input.AppId)}} } }
              outer: { ipam: { config: [{ subnet: {{Text(input.Outer)}} }] }, labels: { {{ExternalAppBuilder.Label}}: {{Text(input.AppId)}} } }
            volumes: { data: {} }
            configs: { gateway: { content: {{Text(input.Gateway)}} } }

            """.ReplaceLineEndings("\n");
    }

    /// <summary>
    /// A double-quoted YAML text of printable ASCII only: everything that means something to YAML or could end the
    /// line is written as its number. A "$" is doubled, because compose replaces variables in every value.
    /// </summary>
    private static string Text(string value)
    {
        var text = new StringBuilder("\"");
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune.Value == '$') text.Append("$$");
            else if (rune.Value is >= ' ' and <= '~' and not ('"' or '\\')) text.Append((char)rune.Value);
            else text.Append("\\U").Append(rune.Value.ToString("X8", CultureInfo.InvariantCulture));
        }
        return text.Append('"').ToString();
    }

    private static void Require(bool ok, string what)
    {
        if (!ok) throw new ArgumentException($"The {what} cannot be written into a compose file.");
    }
}
