using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using AspireUI.Server.Models;

namespace AspireUI.Server.Services.ExternalApps;

/// <summary><c>Reason</c> is for the caller too. <c>Detail</c> is what docker said, which may name hosts and addresses: for this server's log only.</summary>
public record ExternalProbeResult(bool Ok, string? Reason, string? Detail = null);

/// <summary>
/// Whether a Docker host can hold external apps in their sandbox. It is tried and not read off a version:
/// an engine that does not know an option of a network ignores it, and the app would run with a way to
/// the host. Whatever cannot be shown to work is a no.
/// </summary>
public class ExternalAppProbe(Func<DeployTarget, int, string[], DeployResult> docker, string namePrefix = ExternalAppProbe.NamePrefix)
{
    public const string NamePrefix = "aspireui-probe-";

    /// <summary>On everything the probe creates, so that a sweep finds what a killed server left behind.</summary>
    public const string Label = "aspireui.external.probe=1";

    private static readonly Version OldestCompose = new(2, 23, 1);   // the first with inline configs
    private const string IsolatedNetwork = "com.docker.network.bridge.gateway_mode_ipv4=isolated";
    private const string Alias = "app.probe.example";

    private readonly ConcurrentDictionary<(string Id, string? Changed), Lazy<ExternalProbeResult>> _results = new();

    public ExternalAppProbe(TargetService targets, string namePrefix = NamePrefix)
        : this((target, timeoutMs, argv) => targets.Runner(target).RunArgv(timeoutMs, argv), namePrefix) { }

    /// <summary>Asked once per target and start, however many ask at the same time; again with <paramref name="refresh"/>.</summary>
    public ExternalProbeResult Check(DeployTarget target, bool refresh = false)
    {
        var key = (target.Id, target.UpdatedAt);
        if (refresh) _results.TryRemove(key, out _);
        return _results.GetOrAdd(key, _ => new(() =>
        {
            var result = Probe(target);
            if (!result.Ok) Console.Error.WriteLine($"external apps: target {target.Id}: {result.Reason} {result.Detail}");
            return result;
        })).Value;
    }

    private ExternalProbeResult Probe(DeployTarget target)
    {
        if (!TargetKind.IsCompose(target.Kind))
            return No("External apps need a Docker host, and the target of this token is none.",
                $"\"{target.Name}\" is of the kind {target.Kind}. Choose one of the kind local, SSH or Docker over TCP.");
        try { return Probe(argv => docker(target, 120_000, argv)); }
        catch (Exception e) { return No("The Docker host could not be checked.", Line(e.Message)); }
    }

    private ExternalProbeResult Probe(Func<string[], DeployResult> run)
    {
        var engine = run(["version", "--format", "{{.Server.Version}}"]);
        if (!engine.Ok) return No("Docker does not answer. Start Docker Engine on this host.", Line(engine.Log));

        var compose = run(["compose", "version", "--short"]);
        var found = Regex.Match(compose.Log, @"\d+\.\d+\.\d+").Value;
        if (!compose.Ok || !Version.TryParse(found, out var version))
            return No($"Docker Compose is missing. Install the compose plugin {OldestCompose} or newer.");
        if (version < OldestCompose)
            return No($"Docker Compose {found} is too old. Update the compose plugin to {OldestCompose} or newer.");
        if (!run(["buildx", "version"]).Ok)
            return No("Docker Buildx is missing. Install the buildx plugin.");

        var name = namePrefix + Guid.NewGuid().ToString("n")[..12];
        var runs = engine.Log.Trim();
        try { return Sandbox(run, name, Regex.IsMatch(runs, @"\A[0-9][0-9A-Za-z.+~-]{0,40}\z") ? runs : "an unknown version"); }
        finally
        {
            run(["rm", "--force", name + "-alone", name + "-target", name + "-app", name + "-other"]);
            var removed = run(["network", "rm", name]);
            if (!removed.Ok) Console.Error.WriteLine($"external apps: the network {name} of the probe is left behind: {Line(removed.Log)}");
        }
    }

    private static ExternalProbeResult Sandbox(Func<string[], DeployResult> run, string network, string engine)
    {
        var update = $"External apps need Docker Engine 28 or newer; this host runs {engine}.";

        var created = run(["network", "create", "--internal", "--ipv6=false", "--opt", IsolatedNetwork, "--label", Label, network]);
        if (!created.Ok) return No($"This Docker host cannot create isolated networks. {update}", Line(created.Log));
        var subnet = run(["network", "inspect", "--format", "{{(index .IPAM.Config 0).Subnet}}", network]);
        if (!subnet.Ok || !IPNetwork.TryParse(subnet.Log.Trim(), out var addresses))
            return No("The addresses of an isolated network could not be read.", Line(subnet.Log));

        DeployResult Run(string container, params string[] rest) =>
            run(["run", "--rm", "--name", $"{network}-{container}", "--label", Label, "--network", network, .. rest]);

        // Alone, and before any other container: an isolated network has no address of the host, so docker
        // gives the first one, where the host would be, to a container. arping, because a firewall on the
        // host may drop a ping and leave its ports open.
        // Silence is only an answer when the question went out: arping has to say that it sent something,
        // and the routes have to list the network itself. That ping, nc, arping and getent work at all in
        // such a container is shown below, against a neighbour that answers.
        var alone = Run("alone", HostCapabilities.ProbeImage, "sh", "-c", $"""
            sent=$(arping -c 2 -w 3 -I eth0 {FirstAddress(addresses)} 2>/dev/null) && echo host
            echo "$sent" | grep -q "^Sent [1-9]" && echo asked-host
            routes=$(ip route && ([ ! -e /proc/net/if_inet6 ] || ip -6 route)) \
                && echo "$routes" | grep -q "dev eth0" && echo asked-route
            echo "$routes" | grep -q ^default && echo route
            ping -c 1 -W 2 1.1.1.1 >/dev/null 2>&1 && echo internet
            nc -z -w 2 1.1.1.1 443 >/dev/null 2>&1 && echo internet
            echo done
            """.ReplaceLineEndings("\n"));
        var seen = Words(alone);
        if (!alone.Ok || !seen.Contains("done"))
            return No($"A container of the image {HostCapabilities.ProbeImage} did not run in an isolated network.", Line(alone.Log));
        if (seen.Contains("host")) return No($"A container in an isolated network reaches the Docker host. {update}");
        if (seen.Contains("route") || seen.Contains("internet"))
            return No($"A container in an isolated network has a way out of it. {update}");
        if (!seen.Contains("asked-host")) return NotAsked(ReachesHost, "arping");
        if (!seen.Contains("asked-route")) return NotAsked(HasWayOut, "ip route");

        // The neighbour that answers: it is found by the name of the link and listens on a port.
        var target = Run("target", "--detach", HostCapabilities.ProbeImage, "timeout", "300", "nc", "-lk", "-p", "443", "-e", "true");
        if (!target.Ok) return No("A second container did not run in an isolated network.", Line(target.Log));
        var app = Run("app", "--link", $"{network}-target:{Alias}", HostCapabilities.ProbeImage, "sh", "-c", $"""
            ping -c 1 -W 2 {Alias} >/dev/null 2>&1 && echo alias
            set -- $(getent hosts {Alias}) && [ -n "$1" ] && echo getent
            arping -c 2 -w 3 -I eth0 "$1" >/dev/null 2>&1 && echo arping
            nc -z -w 2 {Alias} 443 >/dev/null 2>&1 && echo tcp
            echo done
            """.ReplaceLineEndings("\n"));
        seen = Words(app);
        if (!app.Ok || !seen.Contains("done")) return No("A container with a link did not run in an isolated network.", Line(app.Log));
        if (!seen.Contains("alias") && seen.Contains("arping")) return NotAsked(HasWayOut, "ping");
        if (!seen.Contains("alias")) return No($"A container does not reach another one by the name of a link. {update}");
        if (!seen.Contains("getent")) return NotAsked(NameIsKnown, "getent");
        if (!seen.Contains("arping")) return NotAsked(ReachesHost, "arping");
        if (!seen.Contains("tcp")) return NotAsked(HasWayOut, "nc");

        var other = Run("other", HostCapabilities.ProbeImage, "sh", "-c", $"""
            getent hosts {Alias} >/dev/null 2>&1 && echo alias
            getent hosts {network}-target >/dev/null 2>&1 && echo asked-name
            echo done
            """.ReplaceLineEndings("\n"));
        seen = Words(other);
        if (!other.Ok || !seen.Contains("done")) return No("A container without a link did not run in an isolated network.", Line(other.Log));
        if (seen.Contains("alias")) return No($"The name of a link is known to other containers of the network too. {update}");
        return seen.Contains("asked-name") ? new(true, null) : NotAsked(NameIsKnown, "getent");
    }

    private const string ReachesHost = "a container reaches the Docker host";
    private const string HasWayOut = "a container has a way out";
    private const string NameIsKnown = "the name of a link is known to others";

    private static ExternalProbeResult NotAsked(string question, string tool) =>
        No($"Whether {question} could not be asked: {tool} did not work in a container of an isolated network on this host.");

    // Where a bridge puts the host.
    private static IPAddress FirstAddress(IPNetwork network)
    {
        var bytes = network.BaseAddress.GetAddressBytes();
        bytes[^1]++;
        return new IPAddress(bytes);
    }

    private static HashSet<string> Words(DeployResult result) => [.. result.Log.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)];

    private static ExternalProbeResult No(string reason, string? detail = null) => new(false, reason, detail);

    // The line that says what went wrong: docker first tells that it pulls an image, and may end with a hint.
    private static string Line(string log)
    {
        var lines = log.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var line = lines.FirstOrDefault(l => l.Contains("Error response") || l.StartsWith("docker:"))
            ?? lines.LastOrDefault() ?? "no output";
        return line.Length > 300 ? line[..300] : line;
    }
}
