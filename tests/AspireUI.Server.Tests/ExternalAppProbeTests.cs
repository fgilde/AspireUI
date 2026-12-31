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
        public string? Runtime { get; init; }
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
            ["builder"] = new(true, "done"),
            ["bridge"] = new(true, "bridge"),
            ["info"] = new(true, """["name=seccomp,profile=unconfined","name=cgroupns"]"""),
        };

        public ExternalAppStore Store { get; } = NewStore();

        public List<string> Log { get; } = [];
        public Clock Clock { get; } = new();
        public Action<string> Before { get; set; } = _ => { };
        public int Asked => Runs.Count(r => r.StartsWith("version"));

        public ExternalAppProbe Probe => new((_, _, argv) =>
        {
            Before(argv[0]);
            Runs.Add(string.Join(' ', argv));
            var key = argv[0] switch
            {
                "run" => argv[Array.IndexOf(argv, "--name") + 1].Split('-')[^1],
                "network" when argv[^1] == "bridge" => "bridge",
                "network" => $"network {argv[1]}",
                _ => argv[0],
            };
            return Answers.GetValueOrDefault(key) ?? new(true, "");
        }, Store, Prefix, Clock, Log.Add, Runtime);
    }

    private static ExternalAppStore NewStore()
    {
        var db = Path.Combine(Directory.CreateTempSubdirectory("aspireui-ext-").FullName, "t.db");
        return new(db, new SecretStore(db));
    }

    internal sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static ExternalProbeResult With(string question, bool ok, string log, out FakeHost host)
    {
        host = new FakeHost();
        host.Answers[question] = new(ok, log);
        return host.Probe.Ask(Local);
    }

    [Fact]
    public void A_host_that_answers_everything_passes_and_is_left_clean()
    {
        var host = new FakeHost();

        Assert.Equal(new ExternalProbeResult(true, null), host.Probe.Ask(Local));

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

    [Theory]
    [InlineData(true, "tcp\ndone", true)]
    [InlineData(false, "docker: Error response from daemon: unknown or invalid runtime name: runsc", false)]
    [InlineData(true, "done", false)]
    public void A_runtime_that_is_set_has_to_work_on_the_host(bool ok, string log, bool passes)
    {
        var host = new FakeHost { Runtime = "runsc" };
        host.Answers["runtime"] = new(ok, log);

        var result = host.Probe.Ask(Local);

        Assert.Equal(passes, result.Ok);
        if (!passes) Assert.Contains("ASPIREUI_EXTERNAL_APPS_RUNTIME", result.Reason);
        Assert.Contains(host.Runs, r => r.Contains(" --runtime runsc "));
        // Without the setting nobody asks for one.
        var without = new FakeHost();
        without.Probe.Ask(Local);
        Assert.DoesNotContain(without.Runs, r => r.Contains("--runtime"));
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
        Assert.Contains("runs an unknown version", odd.Probe.Ask(Local).Reason);
    }

    [Fact]
    public void What_the_probe_creates_has_a_neutral_name_and_a_label()
    {
        var host = new FakeHost { Prefix = ExternalAppProbe.NamePrefix };
        host.Probe.Ask(Local);

        var created = host.Runs.Where(r => r.StartsWith("network create") || r.StartsWith("run ")).ToList();
        Assert.Equal(6, created.Count);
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
        Assert.DoesNotContain(host.Runs, r => r.StartsWith("network") || r.StartsWith("run "));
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
    [InlineData("builder", false, "unshare: Operation not permitted", "without root rights")]
    [InlineData("builder", true, "", "without root rights")]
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
        var result = host.Probe.Ask(Local with { Kind = kind, Name = "cluster" });

        Assert.False(result.Ok);
        Assert.Contains("need a Docker host", result.Reason);
        Assert.Contains("cluster", result.Detail);
        Assert.Empty(host.Runs);
    }

    [Fact]
    public async Task The_answer_is_kept_per_target_until_asked_again()
    {
        var host = new FakeHost();
        var probe = host.Probe;

        await probe.Check(Local);
        host.Clock.Now += TimeSpan.FromMinutes(59);
        await probe.Check(Local);
        Assert.Equal(1, host.Asked);
        await probe.Check(Local with { Id = "box" });
        Assert.Equal(2, host.Asked);
        await probe.Check(Local, refresh: true);
        Assert.Equal(3, host.Asked);
        await probe.Check(Local with { UpdatedAt = "changed" });
        Assert.Equal(4, host.Asked);
    }

    // Docker can be changed without anybody telling AspireUI.
    [Theory]
    [InlineData("compose", "2.40.3")]
    [InlineData("compose", "2.20.0")]
    public async Task An_answer_is_good_for_an_hour(string question, string log)
    {
        var host = new FakeHost();
        host.Answers[question] = new(true, log);
        var probe = host.Probe;
        await probe.Check(Local);
        host.Clock.Now += TimeSpan.FromMinutes(61);
        await probe.Check(Local);
        Assert.Equal(2, host.Asked);
    }

    // The proxy of a build has its way out through it.
    [Fact]
    public void A_host_without_dockers_default_network_is_a_no()
    {
        var result = With("bridge", false, "Error response from daemon: network bridge not found", out var host);

        Assert.False(result.Ok);
        Assert.Contains("default network \"bridge\"", result.Reason);
        Assert.DoesNotContain(host.Runs, r => r.StartsWith("run "));

        // Whoever does not answer has not said that it is gone.
        var outage = With("bridge", false, "Cannot connect to the Docker daemon at tcp://10.1.2.3:2376", out _);
        Assert.Equal((false, false, "Docker did not say whether its default network \"bridge\" is there."), (outage.Ok, outage.Verdict, outage.Reason));
    }

    // Such a host does not have the users the apps run as.
    [Theory]
    [InlineData("name=rootless")]
    [InlineData("name=userns")]
    public void A_docker_with_other_users_is_a_no_that_says_so(string option)
    {
        var result = With("info", true, $"""["name=seccomp,profile=builtin","{option}","name=cgroupns"]""", out var host);

        Assert.Equal((false, true), (result.Ok, result.Verdict));
        Assert.Contains("rootless", result.Reason);
        Assert.Contains("userns-remap", result.Reason);
        Assert.DoesNotContain("apparmor", result.Reason);
        Assert.DoesNotContain(host.Runs, r => r.StartsWith("network create"));
    }

    // Docker does not say it of itself, or the ids end below those of the apps: then the first container that runs as an app does shows it.
    [Theory]
    [InlineData("error during container init: unable to setup user: invalid argument", "userns-remap")]
    [InlineData("runc create failed: cannot set uid to unmapped user in user namespace", "userns-remap")]
    [InlineData("runc create failed: unable to start container process", "did not run")]
    public void A_host_without_the_users_of_the_apps_is_told_so(string log, string reason)
    {
        var result = With("other", false, "docker: Error response from daemon: OCI runtime create failed: " + log, out var host);
        Assert.False(result.Ok);
        Assert.Contains(reason, result.Reason);
        Assert.Contains(host.Runs, r => r.Contains("-other ") && r.Contains(" --user 2000000001:2000000001 "));
    }

    // Docker's own addresses may be used up by others, which says nothing about external apps.
    [Fact]
    public void Its_network_has_addresses_of_the_range_and_gives_them_back()
    {
        var host = new FakeHost();
        Assert.True(host.Probe.Ask(Local).Ok);
        Assert.Contains(host.Runs, r => r.StartsWith("network create") && r.Contains(" --subnet 198.18.0.0/29 "));
        Assert.Equal(["198.18.0.0/29"], host.Store.Subnets("app", ["live-inner"], [], out _)!);

        host.Answers["network create"] = new(false, "Error response from daemon: invalid pool request: Pool overlaps with other one on this address space");
        host.Runs.Clear();
        var result = host.Probe.Ask(Local);
        Assert.Equal((false, "No network addresses are free to check the Docker host with. An administrator of AspireUI can give external apps a larger range or another one."),
            (result.Ok, result.Reason));
        Assert.Equal(4, host.Runs.Where(r => r.StartsWith("network create")).Distinct().Count());
        Assert.Equal(["198.18.0.8/29"], host.Store.Subnets("app", ["live-outer"], [], out _)!);
    }

    [Fact]
    public void With_a_setting_that_cannot_be_read_no_host_qualifies()
    {
        var host = new FakeHost();
        var probe = new ExternalAppProbe((_, _, argv) => { host.Runs.Add(argv[0]); return new(true, ""); }, host.Store, misconfigured: "The setting is wrong.");

        Assert.Equal((false, "The setting is wrong."), probe.Ask(Local) is var no ? (no.Ok, no.Reason) : default);
        Assert.Empty(host.Runs);
    }

    // An outage is no verdict on the host, and a host that lets a container out does not mend by waiting.
    [Theory]
    [InlineData("version", false, "Cannot connect to the Docker daemon", true)]
    [InlineData("alone", false, "no route to registry", true)]
    [InlineData("alone", true, "asked-route\ndone", true)]
    [InlineData("network create", false, "Cannot connect to the Docker daemon", true)]
    [InlineData("alone", true, "host\ndone", false)]
    [InlineData("other", true, "alias\ndone", false)]
    [InlineData("compose", true, "2.20.0", false)]
    public async Task Only_an_outage_is_asked_again_and_once_a_minute(string question, bool ok, string log, bool again)
    {
        var host = new FakeHost();
        var probe = host.Probe;
        var good = host.Answers[question];
        host.Answers[question] = new(ok, log);
        Assert.False((await probe.Check(Local)).Ok);
        host.Answers[question] = good;

        host.Clock.Now += TimeSpan.FromSeconds(59);
        Assert.False((await probe.Check(Local)).Ok);
        Assert.Equal(1, host.Asked);

        host.Clock.Now += TimeSpan.FromSeconds(2);
        Assert.Equal(again, (await probe.Check(Local)).Ok);
        Assert.Equal(again ? 2 : 1, host.Asked);
    }

    [Fact]
    public async Task Many_who_ask_a_host_that_hangs_wait_for_one_answer_and_hold_no_thread()
    {
        var host = new FakeHost();
        using var hangs = new ManualResetEventSlim();
        host.Before = question => { if (question == "version") hangs.Wait(); };
        var probe = host.Probe;

        // On this one thread: a call that waited for the host would never come back.
        var asked = Enumerable.Range(0, 100).Select(_ => probe.Check(Local)).ToList();
        Assert.All(asked, a => Assert.False(a.IsCompleted));

        hangs.Set();
        Assert.All(await Task.WhenAll(asked), a => Assert.True(a.Ok));
        Assert.Equal(1, host.Asked);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public void A_network_is_left_behind_only_when_it_was_there(bool created, bool removed, bool said)
    {
        var host = new FakeHost();
        host.Answers["network create"] = new(created, "id");
        host.Answers["network rm"] = new(removed, "network has active endpoints");

        host.Probe.Ask(Local);

        Assert.Equal(said, host.Log.Any(l => l.Contains("left behind")));
    }

    [Fact]
    public void A_runner_that_throws_is_a_no()
    {
        var result = new ExternalAppProbe((_, _, _) => throw new InvalidOperationException("no key"), NewStore()).Ask(Local);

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

        Assert.Equal(new ExternalProbeResult(true, null), new ExternalAppProbe(targets, new(db, new SecretStore(db)), "axtest-probe-").Ask(targets.Resolve(null)));
    }
}
