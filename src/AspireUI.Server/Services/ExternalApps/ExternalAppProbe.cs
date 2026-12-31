using System.Net;
using System.Text.RegularExpressions;
using AspireUI.Server.Models;

namespace AspireUI.Server.Services.ExternalApps;

/// <summary>
/// <c>Reason</c> is for the caller too. <c>Detail</c> is what docker said, which may name hosts and addresses:
/// for this server's log only. <c>Verdict</c>: the host was asked and answered wrongly; any other no may be an outage.
/// </summary>
public record ExternalProbeResult(bool Ok, string? Reason, string? Detail = null, bool Verdict = false);

/// <summary>
/// Whether a Docker host can hold external apps in their sandbox. It is tried and not read off a version:
/// an engine that does not know an option of a network ignores it, and the app would run with a way to
/// the host. Whatever cannot be shown to work is a no.
/// </summary>
/// <param name="misconfigured">What is wrong with the settings of this server. Then no host can.</param>
public class ExternalAppProbe(Func<DeployTarget, int, string[], DeployResult> docker, ExternalAppStore store, string namePrefix = ExternalAppProbe.NamePrefix,
    TimeProvider? time = null, Action<string>? log = null, string? runtime = null, string? misconfigured = null)
{
    public const string NamePrefix = "aspireui-probe-";

    /// <summary>In the place of an app in the records of the networks.</summary>
    public const string Holder = "probe";

    /// <summary>On everything the probe creates, so that a sweep finds what a killed server left behind.</summary>
    public const string Label = "aspireui.external.probe=1";

    private static readonly Version OldestCompose = new(2, 23, 1);   // the first with inline configs
    internal const string IsolatedNetwork = "com.docker.network.bridge.gateway_mode_ipv4=isolated";
    private const string Alias = "app.probe.example";

    private static readonly TimeSpan AskAgain = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan GoodFor = TimeSpan.FromHours(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Action<string> _log = log ?? Console.Error.WriteLine;
    private readonly Dictionary<string, (string? Changed, DateTimeOffset Asked, Task<ExternalProbeResult> Result)> _results = new();

    public ExternalAppProbe(TargetService targets, ExternalAppStore store, string namePrefix = NamePrefix, string? runtime = null, string? misconfigured = null)
        : this((target, timeoutMs, argv) => targets.Runner(target).RunArgv(timeoutMs, argv), store, namePrefix, runtime: runtime, misconfigured: misconfigured) { }

    /// <summary>
    /// What a target answers. It is asked in the background, once however many wait for it, and the answer
    /// stays for an hour, or until the target changes. A no that may be an outage is asked again, at most once a minute.
    /// </summary>
    public Task<ExternalProbeResult> Check(DeployTarget target, bool refresh = false)
    {
        lock (_results)
        {
            if (!refresh && _results.TryGetValue(target.Id, out var known) && known.Changed == target.UpdatedAt
                && (!known.Result.IsCompleted
                    || _time.GetUtcNow() - known.Asked < (known.Result.Result is { Ok: true } or { Verdict: true } ? GoodFor : AskAgain)))
                return known.Result;
            var result = Task.Factory.StartNew(() => Ask(target), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _results[target.Id] = (target.UpdatedAt, _time.GetUtcNow(), result);
            return result;
        }
    }

    /// <summary>Asks now, on this thread, and keeps nothing.</summary>
    public ExternalProbeResult Ask(DeployTarget target)
    {
        var result = Probe(target);
        if (!result.Ok) _log($"external apps: target {target.Id}: {result.Reason} {result.Detail}");
        return result;
    }

    private ExternalProbeResult Probe(DeployTarget target)
    {
        if (misconfigured is not null) return Wrong(misconfigured);
        if (!TargetKind.IsCompose(target.Kind))
            return Wrong("External apps need a Docker host, and the target of this token is none.",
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
            return Wrong($"Docker Compose {found} is too old. Update the compose plugin to {OldestCompose} or newer.");
        if (!run(["buildx", "version"]).Ok)
            return No("Docker Buildx is missing. Install the buildx plugin.");
        // There the numbers the apps run as do not exist, and BuildKit cannot have users of its own.
        var security = run(["info", "--format", "{{json .SecurityOptions}}"]);
        if (!security.Ok) return No("Docker did not say how it is set up.", Line(security.Log));
        if (Regex.IsMatch(security.Log, @"name=(rootless|userns)\b"))
            return Wrong(NoUsers, Line(security.Log));
        // The way out of the proxy of a build.
        var bridge = run(["network", "inspect", "--format", "{{.Name}}", "bridge"]);
        if (!bridge.Ok)
            return !bridge.Log.Contains("not found", StringComparison.OrdinalIgnoreCase) ? No("Docker did not say whether its default network \"bridge\" is there.", Line(bridge.Log))
                : No("Docker's default network \"bridge\" is missing, and no build could fetch anything without it. Take \"bridge\": \"none\" out of the settings of the Docker daemon.", Line(bridge.Log));

        var name = namePrefix + Guid.NewGuid().ToString("n")[..12];
        var runs = Regex.IsMatch(engine.Log.Trim(), @"\A[0-9][0-9A-Za-z.+~-]{0,40}\z") ? engine.Log.Trim() : "an unknown version";
        var update = $"External apps need Docker Engine 28 or newer; this host runs {runs}.";
        var created = false;
        try
        {
            // With addresses of our range: those Docker gives away by itself may be used up, which says nothing about external apps.
            var network = ExternalAppNetworks.Create(store, Holder, name, name, Label, run);
            if (network is null) return No("No network addresses are free to check the Docker host with. An administrator of AspireUI can give external apps a larger range or another one.");
            created = network.Ok;
            return created ? Sandbox(run, name, update, runtime) : No($"This Docker host cannot create isolated networks. {update}", Line(network.Log));
        }
        finally
        {
            run(["rm", "--force", name + "-alone", name + "-target", name + "-app", name + "-other", name + "-runtime", name + "-builder"]);
            // Also after a create that failed: one that timed out may have made it.
            var removed = run(["network", "rm", name]);
            if (removed.Ok || !created) store.FreeSubnets(Holder, name);
            if (created && !removed.Ok) _log($"external apps: the network {name} of the probe is left behind: {Line(removed.Log)}");
        }
    }

    private const string NoUsers = "Docker runs rootless or with userns-remap on this host, and external apps need users Docker does not have then. Use a Docker Engine that runs as root without that setting.";

    private static ExternalProbeResult Sandbox(Func<string[], DeployResult> run, string network, string update, string? runtime)
    {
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
        if (seen.Contains("host")) return Wrong($"A container in an isolated network reaches the Docker host. {update}");
        if (seen.Contains("route") || seen.Contains("internet"))
            return Wrong($"A container in an isolated network has a way out of it. {update}");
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
        if (!seen.Contains("alias")) return Wrong($"A container does not reach another one by the name of a link. {update}");
        if (!seen.Contains("getent")) return NotAsked(NameIsKnown, "getent");
        if (!seen.Contains("arping")) return NotAsked(ReachesHost, "arping");
        if (!seen.Contains("tcp")) return NotAsked(HasWayOut, "nc");

        // As the first app would run, whatever Docker said about its users.
        var other = Run("other", "--user", $"{ExternalAppStore.FirstUid + 1}:{ExternalAppStore.FirstUid + 1}", HostCapabilities.ProbeImage, "sh", "-c", $"""
            getent hosts {Alias} >/dev/null 2>&1 && echo alias
            getent hosts {network}-target >/dev/null 2>&1 && echo asked-name
            echo done
            """.ReplaceLineEndings("\n"));
        if (!other.Ok && Regex.IsMatch(other.Log, @"OCI runtime.*(\buser\b|[ug]id\b)", RegexOptions.Singleline)) return Wrong(NoUsers, Line(other.Log));
        seen = Words(other);
        if (!other.Ok || !seen.Contains("done")) return No("A container without a link did not run in an isolated network.", Line(other.Log));
        if (seen.Contains("alias")) return Wrong($"The name of a link is known to other containers of the network too. {update}");
        if (!seen.Contains("asked-name")) return NotAsked(NameIsKnown, "getent");

        // The runtime the apps are to run with: docker has to know it, and the name of the gateway has to work in it.
        if (runtime is not null)
        {
            var with = Run("runtime", "--runtime", runtime, "--link", $"{network}-target:{Alias}", HostCapabilities.ProbeImage, "sh", "-c",
                $"nc -z -w 2 {Alias} 443 >/dev/null 2>&1 && echo tcp; echo done");
            seen = Words(with);
            if (!with.Ok || !seen.Contains("done"))
                return No("The container runtime set in ASPIREUI_EXTERNAL_APPS_RUNTIME does not run a container on this Docker host. Install it there or take the setting away.", Line(with.Log));
            if (!seen.Contains("tcp"))
                return No("With the container runtime set in ASPIREUI_EXTERNAL_APPS_RUNTIME a container does not reach another one by the name of a link.");
        }

        // What the builder does for each step of a Dockerfile: namespaces of its own and a /proc in them.
        var builder = Run("builder", [.. ExternalAppBuilder.Rootless, "--entrypoint", "rootlesskit", ExternalAppBuilder.BuilderImage,
            "unshare", "--mount", "--pid", "--fork", "--mount-proc", "echo", "done"]);
        return builder.Ok && Words(builder).Contains("done") ? new(true, null)
            : No("BuildKit does not run without root rights on this Docker host. It needs user namespaces for users without them: "
                + "on Ubuntu 24.04 or newer set kernel.apparmor_restrict_unprivileged_userns=0.", Line(builder.Log));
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
    private static ExternalProbeResult Wrong(string reason, string? detail = null) => new(false, reason, detail, Verdict: true);

    // The line that says what went wrong: docker first tells that it pulls an image, and may end with a hint.
    private static string Line(string log)
    {
        var lines = log.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var line = lines.FirstOrDefault(l => l.Contains("Error response") || l.StartsWith("docker:"))
            ?? lines.LastOrDefault() ?? "no output";
        return line.Length > 300 ? line[..300] : line;
    }
}
