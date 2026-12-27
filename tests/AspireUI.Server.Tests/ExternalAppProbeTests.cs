using AspireUI.Server.Models;
using AspireUI.Server.Services;
using AspireUI.Server.Services.ExternalApps;

// The probe decides whether anything of somebody else runs on a host, so every way to get it wrong has
// to end in a no with a reason.
public class ExternalAppProbeTests
{
    private static readonly DeployTarget Local = new("local", "This machine", TargetKind.Local);

    /// <summary>A host that passes; a test changes the one answer it is about.</summary>
    internal sealed class FakeHost
    {
        public string Prefix { get; init; } = "axtest-probe-";
        public List<string> Runs { get; } = [];
        public Dictionary<string, DeployResult> Answers { get; } = new()
        {
            ["version"] = new(true, "28.5.1"),
            ["compose"] = new(true, "2.40.3-desktop.1"),
            ["buildx"] = new(true, "github.com/docker/buildx v0.29.1"),
            ["network create"] = new(true, "id"),
            ["network inspect"] = new(true, "172.30.0.0/16"),
            ["alone"] = new(true, "asked-host\nasked-route\ndone"),
            ["target"] = new(true, "id"),
            ["app"] = new(true, "alias\ngetent\narping\ntcp\ndone"),
            ["other"] = new(true, "asked-name\ndone"),
        };

        public ExternalAppProbe Probe => new((_, _, argv) =>
        {
            Runs.Add(string.Join(' ', argv));
            var key = argv[0] switch
            {
                "run" => argv[Array.IndexOf(argv, "--name") + 1].Split('-')[^1],
                "network" => $"network {argv[1]}",
                _ => argv[0],
            };
            return Answers.GetValueOrDefault(key) ?? new(true, "");
        }, Prefix);
    }

    private static ExternalProbeResult With(string question, bool ok, string log, out FakeHost host)
    {
        host = new FakeHost();
        host.Answers[question] = new(ok, log);
        return host.Probe.Check(Local);
    }

    [Fact]
    public void A_host_that_answers_everything_passes_and_is_left_clean()
    {
        var host = new FakeHost();

        Assert.Equal(new ExternalProbeResult(true, null), host.Probe.Check(Local));

        Assert.Contains(host.Runs, r => r.Contains("arping") && r.Contains("172.30.0.1 "));
        Assert.StartsWith("rm --force axtest-probe-", host.Runs[^2]);
        Assert.StartsWith("network rm axtest-probe-", host.Runs[^1]);
    }

    [Fact]
    public void A_host_without_isolated_networks_runs_nothing()
    {
        var result = With("network create", false, "Error response from daemon: invalid gateway mode", out var host);

        Assert.False(result.Ok);
        Assert.Contains("need Docker Engine 28 or newer; this host runs 28.5.1", result.Reason);
        Assert.Contains("invalid gateway mode", result.Detail);
        Assert.DoesNotContain(host.Runs, r => r.StartsWith("run "));
    }

    // Docker says first that it pulls the image, and the error comes later.
    [Theory]
    [InlineData("Unable to find image 'alpine:3.20' locally\ndocker: Error response from daemon: no route to registry", "no route to registry")]
    [InlineData("Unable to find image 'alpine:3.20' locally\ndocker: Error response from daemon: denied\n\nRun 'docker run --help' for more information", "denied")]
    [InlineData("Unable to find image 'alpine:3.20' locally\nsomething else broke\n", "something else broke")]
    public void The_reason_names_the_cause_and_not_the_first_line(string log, string cause)
    {
        var result = With("alone", false, log, out _);

        Assert.EndsWith(cause, result.Detail);
        Assert.DoesNotContain("Unable to find image", result.Detail);
    }

    // The reason goes to the caller; what docker says may name addresses and stays here.
    [Fact]
    public void The_reason_never_repeats_what_docker_said()
    {
        const string raw = "Error response from daemon: dial tcp://10.1.2.3:2376";
        foreach (var question in new FakeHost().Answers.Keys)
        {
            var result = With(question, false, raw, out _);
            Assert.False(result.Ok);
            Assert.DoesNotContain("10.1.2.3", result.Reason);
        }
        var odd = new FakeHost();
        odd.Answers["version"] = new(true, "28 at tcp://10.1.2.3:2376");
        odd.Answers["network create"] = new(false, raw);
        Assert.Contains("runs an unknown version", odd.Probe.Check(Local).Reason);
    }

    [Fact]
    public void What_the_probe_creates_has_a_neutral_name_and_a_label()
    {
        var host = new FakeHost { Prefix = ExternalAppProbe.NamePrefix };
        host.Probe.Check(Local);

        var created = host.Runs.Where(r => r.StartsWith("network create") || r.StartsWith("run ")).ToList();
        Assert.Equal(5, created.Count);
        Assert.All(created, r => Assert.Contains("--label aspireui.external.probe=1", r));
        Assert.All(created, r => Assert.Contains("aspireui-probe-", r));
        Assert.DoesNotContain(host.Runs, r => r.Contains("axtest"));
    }

    [Theory]
    [InlineData("compose", true, "2.23.0", "Compose 2.23.0 is too old")]
    [InlineData("compose", true, "v2.9.0", "Compose 2.9.0 is too old")]
    [InlineData("compose", false, "docker: 'compose' is not a docker command.", "Compose is missing")]
    [InlineData("buildx", false, "docker: 'buildx' is not a docker command.", "Buildx is missing")]
    [InlineData("version", false, "Cannot connect to the Docker daemon", "Docker does not answer")]
    public void An_old_compose_or_a_missing_buildx_is_named(string question, bool ok, string log, string reason)
    {
        var result = With(question, ok, log, out var host);

        Assert.False(result.Ok);
        Assert.Contains(reason, result.Reason);
        Assert.DoesNotContain(host.Runs, r => r.StartsWith("network") || r.StartsWith("run"));
    }

    [Theory]
    [InlineData("2.23.1")]
    [InlineData("v2.24.0")]
    [InlineData("5.0.0")]
    public void A_compose_that_is_new_enough_passes(string version) => Assert.True(With("compose", true, version, out _).Ok);

    // An older engine ignores an option it does not know: the network is there and is not isolated.
    [Theory]
    // A question that could not be asked is no answer: the tool is missing or may not run.
    [InlineData("alone", true, "asked-route\ndone", "Whether a container reaches the Docker host could not be asked")]
    [InlineData("alone", true, "asked-host\ndone", "Whether a container has a way out could not be asked")]
    [InlineData("app", true, "alias\ngetent\ntcp\ndone", "Whether a container reaches the Docker host could not be asked")]
    [InlineData("app", true, "alias\ngetent\narping\ndone", "Whether a container has a way out could not be asked")]
    [InlineData("app", true, "getent\narping\ntcp\ndone", "Whether a container has a way out could not be asked: ping")]
    [InlineData("app", true, "alias\narping\ntcp\ndone", "Whether the name of a link is known to others could not be asked")]
    [InlineData("other", true, "done", "Whether the name of a link is known to others could not be asked")]
    [InlineData("alone", true, "host\ndone", "reaches the Docker host")]
    [InlineData("alone", true, "route\ndone", "a way out")]
    [InlineData("alone", true, "internet\ndone", "a way out")]
    [InlineData("alone", true, "", "did not run")]
    [InlineData("alone", false, "pull access denied", "did not run")]
    [InlineData("target", false, "OCI runtime error", "did not run")]
    [InlineData("app", true, "done", "name of a link")]
    [InlineData("app", true, "alias", "did not run")]
    [InlineData("app", false, "OCI runtime error", "did not run")]
    [InlineData("other", true, "alias\ndone", "known to other containers")]
    [InlineData("other", true, "", "did not run")]
    [InlineData("network inspect", true, "", "could not be read")]
    public void A_sandbox_that_does_not_hold_is_a_no_and_is_cleaned_up(string question, bool ok, string log, string reason)
    {
        var result = With(question, ok, log, out var host);

        Assert.False(result.Ok);
        Assert.Contains(reason, result.Reason);
        Assert.StartsWith("network rm axtest-probe-", host.Runs[^1]);
    }

    [Theory]
    [InlineData(TargetKind.K8s)]
    [InlineData(TargetKind.Aca)]
    public void A_target_that_is_no_docker_host_is_not_asked(string kind)
    {
        var host = new FakeHost();
        var result = host.Probe.Check(Local with { Kind = kind, Name = "cluster" });

        Assert.False(result.Ok);
        Assert.Contains("need a Docker host", result.Reason);
        Assert.Contains("cluster", result.Detail);
        Assert.Empty(host.Runs);
    }

    [Fact]
    public void The_answer_is_kept_per_target_until_asked_again()
    {
        var host = new FakeHost();
        var probe = host.Probe;
        int Asked() => host.Runs.Count(r => r.StartsWith("version"));

        probe.Check(Local);
        probe.Check(Local);
        Assert.Equal(1, Asked());
        probe.Check(Local with { Id = "box" });
        Assert.Equal(2, Asked());
        probe.Check(Local, refresh: true);
        Assert.Equal(3, Asked());
        probe.Check(Local with { UpdatedAt = "changed" });
        Assert.Equal(4, Asked());
    }

    [Fact]
    public void A_runner_that_throws_is_a_no()
    {
        var result = new ExternalAppProbe((_, _, _) => throw new InvalidOperationException("no key")).Check(Local);

        Assert.False(result.Ok);
        Assert.Contains("could not be checked", result.Reason);
        Assert.Contains("no key", result.Detail);
    }

    [Fact, Trait("Category", "Docker")]
    public void This_host_passes_the_probe()
    {
        var root = Path.Combine(Path.GetTempPath(), "aspireui-ext-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var db = Path.Combine(root, "t.db");
        var targets = new TargetService(new TargetStore(db), new SecretStore(db), root);

        Assert.Equal(new ExternalProbeResult(true, null), new ExternalAppProbe(targets, "axtest-probe-").Check(targets.Resolve(null)));
    }
}
