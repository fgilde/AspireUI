using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using AspireUI.Server.Models;

namespace AspireUI.Server.Services.ExternalApps;

public record ExternalProbeResult(bool Ok, string? Reason);

/// <summary>
/// Whether a Docker host can hold external apps in their sandbox. It is tried and not read off a version:
/// an engine that does not know an option of a network ignores it, and the app would run with a way to
/// the host. Whatever cannot be shown to work is a no.
/// </summary>
public class ExternalAppProbe(Func<DeployTarget, int, string[], DeployResult> docker)
{
    private static readonly Version OldestCompose = new(2, 23, 1);   // the first with inline configs
    private const string IsolatedNetwork = "com.docker.network.bridge.gateway_mode_ipv4=isolated";
    private const string Alias = "app.probe.example";

    private readonly ConcurrentDictionary<(string Id, string? Changed), Lazy<ExternalProbeResult>> _results = new();

    public ExternalAppProbe(TargetService targets) : this((target, timeoutMs, argv) => targets.Runner(target).RunArgv(timeoutMs, argv)) { }

    /// <summary>Asked once per target and start, however many ask at the same time; again with <paramref name="refresh"/>.</summary>
    public ExternalProbeResult Check(DeployTarget target, bool refresh = false)
    {
        var key = (target.Id, target.UpdatedAt);
        if (refresh) _results.TryRemove(key, out _);
        return _results.GetOrAdd(key, _ => new(() => Probe(target))).Value;
    }

    private ExternalProbeResult Probe(DeployTarget target)
    {
        if (!TargetKind.IsCompose(target.Kind))
            return No($"External apps need a Docker host; \"{target.Name}\" is none. Choose a target of the kind local, SSH or Docker over TCP.");
        try { return Probe(argv => docker(target, 120_000, argv)); }
        catch (Exception e) { return No("The Docker host could not be checked: " + Line(e.Message)); }
    }

    private static ExternalProbeResult Probe(Func<string[], DeployResult> run)
    {
        var engine = run(["version", "--format", "{{.Server.Version}}"]);
        if (!engine.Ok) return No("Docker does not answer. Start Docker Engine on this host: " + Line(engine.Log));

        var compose = run(["compose", "version", "--short"]);
        var found = Regex.Match(compose.Log, @"\d+\.\d+\.\d+").Value;
        if (!compose.Ok || !Version.TryParse(found, out var version))
            return No($"Docker Compose is missing. Install the compose plugin {OldestCompose} or newer.");
        if (version < OldestCompose)
            return No($"Docker Compose {found} is too old. Update the compose plugin to {OldestCompose} or newer.");
        if (!run(["buildx", "version"]).Ok)
            return No("Docker Buildx is missing. Install the buildx plugin.");

        var name = "axtest-probe-" + Guid.NewGuid().ToString("n")[..12];
        try { return Sandbox(run, name, engine.Log.Trim()); }
        finally
        {
            run(["rm", "--force", name + "-alone", name + "-target", name + "-app", name + "-other"]);
            run(["network", "rm", name]);
        }
    }

    private static ExternalProbeResult Sandbox(Func<string[], DeployResult> run, string network, string engine)
    {
        var update = $"External apps need Docker Engine 28 or newer; this host runs {engine}.";

        var created = run(["network", "create", "--internal", "--ipv6=false", "--opt", IsolatedNetwork, network]);
        if (!created.Ok) return No($"This Docker host cannot create isolated networks. {update} It said: {Line(created.Log)}");
        var subnet = run(["network", "inspect", "--format", "{{(index .IPAM.Config 0).Subnet}}", network]);
        if (!subnet.Ok || !IPNetwork.TryParse(subnet.Log.Trim(), out var addresses))
            return No("The addresses of an isolated network could not be read: " + Line(subnet.Log));

        DeployResult Run(string container, params string[] rest) =>
            run(["run", "--rm", "--name", $"{network}-{container}", "--network", network, .. rest]);

        // Alone, and before any other container: an isolated network has no address of the host, so docker
        // gives the first one, where the host would be, to a container. arping, because a firewall on the
        // host may drop a ping and leave its ports open. "done" shows that every question was asked.
        var alone = Run("alone", HostCapabilities.ProbeImage, "sh", "-c", $"""
            arping -c 2 -w 3 -I eth0 {FirstAddress(addresses)} >/dev/null 2>&1 && echo host
            (ip route; ip -6 route) | grep -q ^default && echo route
            ping -c 1 -W 2 1.1.1.1 >/dev/null 2>&1 && echo internet
            nc -z -w 2 1.1.1.1 443 >/dev/null 2>&1 && echo internet
            echo done
            """.ReplaceLineEndings("\n"));
        var seen = Words(alone);
        if (!alone.Ok || !seen.Contains("done"))
            return No($"A container of the image {HostCapabilities.ProbeImage} did not run in an isolated network: {Line(alone.Log)}");
        if (seen.Contains("host")) return No($"A container in an isolated network reaches the Docker host. {update}");
        if (seen.Contains("route") || seen.Contains("internet"))
            return No($"A container in an isolated network has a way out of it. {update}");

        // That the linked container answers also shows that the network carries anything at all: without
        // it "reaches nothing" would be true of a broken one too.
        var target = Run("target", "--detach", HostCapabilities.ProbeImage, "sleep", "300");
        if (!target.Ok) return No("A second container did not run in an isolated network: " + Line(target.Log));
        var app = Run("app", "--link", $"{network}-target:{Alias}", HostCapabilities.ProbeImage, "sh", "-c",
            $"ping -c 1 -W 2 {Alias} >/dev/null 2>&1 && echo alias; echo done");
        seen = Words(app);
        if (!app.Ok || !seen.Contains("done")) return No("A container with a link did not run in an isolated network: " + Line(app.Log));
        if (!seen.Contains("alias")) return No($"A container does not reach another one by the name of a link. {update}");

        var other = Run("other", HostCapabilities.ProbeImage, "sh", "-c", $"getent hosts {Alias} >/dev/null 2>&1 && echo alias; echo done");
        seen = Words(other);
        if (!other.Ok || !seen.Contains("done")) return No("A container without a link did not run in an isolated network: " + Line(other.Log));
        return seen.Contains("alias")
            ? No($"The name of a link is known to other containers of the network too. {update}")
            : new(true, null);
    }

    // Where a bridge puts the host.
    private static IPAddress FirstAddress(IPNetwork network)
    {
        var bytes = network.BaseAddress.GetAddressBytes();
        bytes[^1]++;
        return new IPAddress(bytes);
    }

    private static HashSet<string> Words(DeployResult result) => [.. result.Log.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)];

    private static ExternalProbeResult No(string reason) => new(false, reason);

    private static string Line(string log)
    {
        var line = log.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "no output";
        return line.Length > 300 ? line[..300] : line;
    }
}
