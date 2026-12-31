using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AspireUI.Server.Models;
using AspireUI.Server.Services;
using AspireUI.Server.Services.ExternalApps;
using Microsoft.Extensions.DependencyInjection;

// The fake host proves the order and the arguments, not that docker takes them.
public class ExternalAppServiceTests
{
    private static string Revision(char c) => new(c, 64);

    internal sealed class Bench : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("aspireui-ext-").FullName;
        public ConcurrentQueue<string[]> Runs { get; } = new();
        public ConcurrentQueue<string> Log { get; } = new();
        /// <summary>The start of a command and what the host says to it; anything else works.</summary>
        public ConcurrentDictionary<string, DeployResult> Answers { get; } = new() { ["run --rm --name axtest-space"] = new(true, ExternalAppBuildTests.FakeDocker.Disk(100_000)) };
        public List<string> AppLog { get; } = [];
        /// <summary>The compose files "up" was called with, as they were then.</summary>
        public ConcurrentQueue<string> Up { get; } = new();
        public List<int> UsedPorts { get; } = [];
        public Func<string, bool> Answering { get; set; } = _ => true;
        public Action<string[], CancellationToken> Before { get; set; } = (_, _) => { };
        public ExternalAppStore Store { get; }
        public ExternalToken Token { get; }
        public ExternalAppBuilder Builder { get; }
        public ExternalAppService Service { get; }

        public Bench(ExternalAppLimits? limits = null, ExternalDocker? docker = null)
        {
            var db = Path.Combine(Root, "t.db");
            Store = new ExternalAppStore(db, new SecretStore(db));
            Token = Store.CreateToken("orders", limits ?? new(), [], null).Token;
            Builder = new(Store, _ => Target, docker ?? Docker, Path.Combine(Root, "builds"), "axtest-", log: Log.Enqueue);
            Service = New(docker);
        }

        public static readonly DeployTarget Target = new("local", "This machine", TargetKind.Local);

        public ExternalAppService New(ExternalDocker? docker = null) => new(Store, Builder, _ => Target, docker ?? Docker, Path.Combine(Root, "run"), _ => UsedPorts,
            answers: docker is null ? (_, e, _) => Task.FromResult(Answering(e.Spec.Revision)) : (_, _, _) => Task.FromResult(true),
            namePrefix: "axtest-", patience: TimeSpan.FromMilliseconds(300), log: Log.Enqueue);

        public DeployResult Docker(DeployTarget target, IReadOnlyDictionary<string, string> env, Action<string>? line, CancellationToken stop, string[] argv)
        {
            Runs.Enqueue(argv);
            Before(argv, stop);
            if (stop.IsCancellationRequested) return new(false, "stopped");
            var said = string.Join(' ', argv[0] == "compose" ? ["compose", .. Command(argv)] : argv);
            // As compose does: a file it is given is read, whatever the command.
            if (argv is ["compose", _, _, "--file", var file, ..] && !Reads(file)) return new(false, "the file cannot be read");
            if (Answers.FirstOrDefault(a => said.StartsWith(a.Key)) is { Key: not null } answer) return answer.Value;
            if (said.StartsWith("compose up")) Up.Enqueue(File.ReadAllText(argv[4]));
            if (said.StartsWith("compose logs")) foreach (var l in AppLog) line!(l);
            return new(true, "");
        }

        // "up" is given the file, everything else the name of the project only.
        private static string[] Command(string[] argv) => argv[3] == "--file" ? argv[5..] : argv[3..];

        private static bool Reads(string file)
        {
            try { return new YamlDotNet.Serialization.DeserializerBuilder().Build().Deserialize<object>(File.ReadAllText(file)) is Dictionary<object, object>; }
            catch (YamlDotNet.Core.YamlException) { return false; }
        }

        public IEnumerable<string> Lines => Runs.Select(r => string.Join(' ', r[0] == "compose" ? ["compose", r[2], .. Command(r)] : r));

        /// <summary>
        /// The next "chown" of the project hangs until its deploy is ended and leaves its container behind, which
        /// keeps the name and the volume until somebody removes it.
        /// </summary>
        public ManualResetEventSlim CutOffAtTheOwner(string project)
        {
            var (reached, first) = (new ManualResetEventSlim(), true);
            var (run, volume) = ($"run --rm --name {project}-owner", $"volume rm --force {project}_data");
            Before = (argv, stop) =>
            {
                var said = string.Join(' ', argv);
                if (said.StartsWith($"rm --force {project}-owner")) { Answers.TryRemove(run, out _); Answers.TryRemove(volume, out _); }
                if (!first || !said.StartsWith(run)) return;
                first = false;
                Answers[run] = new(false, "the container name is already in use");
                Answers[volume] = new(false, "volume is in use");
                reached.Set();
                stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(20));
            };
            return reached;
        }

        public ExternalApp App(string externalId = "app-1", string revisions = "ab")
        {
            var app = new ExternalApp(ExternalAppStore.NewAppId(), Token.Id, externalId, "Orders", "kim", new Dictionary<string, string>(), []);
            Store.SaveApp(app);
            foreach (var c in revisions) Store.SaveBuild(new(app.Id, Revision(c), "succeeded", "", $"axtest-{app.Id[..12]}:{Revision(c)}", null, "now", "now"));
            return app;
        }

        /// <summary>Deploys, starts or whatever else, once the last thing has ended.</summary>
        public static async Task<T> Once<T>(Func<Task<T>> what)
        {
            for (var i = 0; ; i++, await Task.Delay(20))
                try { return await what(); }
                catch (ExternalAppRefused e) when (e.Status == 409 && i < 500) { }
        }

        public async Task<ExternalEnvironment> Deployed(ExternalApp app, char revision, string environment = "live", Dictionary<string, string>? env = null)
        {
            await Once(() => Service.DeployAsync(Token, app, environment, ExternalAppComposeTests.Deploy(env) with { Revision = Revision(revision) }, default));
            return await Settled(app, environment);
        }

        public async Task<ExternalEnvironment> Settled(ExternalApp app, string environment = "live")
        {
            for (var i = 0; i < 1000; i++, await Task.Delay(20))
                if (Store.GetEnvironment(app.Id, environment) is { State: not "deploying" } row) return row;
            throw new TimeoutException(string.Join('\n', Log));
        }

        public void Dispose()
        {
            // Its own pool only: the others belong to tests that run at the same time.
            using (var own = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(Root, "t.db")}")) Microsoft.Data.Sqlite.SqliteConnection.ClearPool(own);
            try { Directory.Delete(Root, true); } catch (IOException) { }
        }
    }

    // ---- deploy

    [Fact]
    public async Task An_app_is_brought_up_in_this_order_and_no_secret_leaves_the_file()
    {
        using var bench = new Bench();
        var app = bench.App();
        var row = await bench.Deployed(app, 'a', env: new() { ["API_KEY"] = "env-secret" });

        Assert.Equal(("running", Revision('a'), true, null), (row.State, row.Revision, row.Wanted, row.Reason));
        Assert.NotNull(row.CheckedAt);
        var p = $"axtest-{app.Id[..12]}-live";
        Assert.Equal(
        [
            $"volume create --label aspireui.external={app.Id} --label com.docker.compose.project={p} --label com.docker.compose.volume=data {p}_data",
            $"rm --force {p}-owner",
            $"run --rm --name {p}-owner --label aspireui.external={app.Id} --network none --read-only --cap-drop ALL --cap-add CHOWN --security-opt no-new-privileges "
                + $"--volume {p}_data:/data {HostCapabilities.ProbeImage} chown 2000000001:2000000001 /data",
            // Networks of before could have other addresses.
            $"compose {p} down --timeout 5 --remove-orphans", $"network rm --force {p}_inner {p}_outer",
            $"compose {p} up --detach --force-recreate --no-build --quiet-pull",
        ], bench.Lines.Skip(2));
        Assert.Contains("df -Pk", bench.Lines.ElementAt(1));

        Assert.Contains("env-secret", Assert.Single(bench.Up));
        Assert.Contains($"image: \"axtest-{app.Id[..12]}:{Revision('a')}\"", bench.Up.Single());
        Assert.DoesNotContain(bench.Lines, l => l.Contains("env-secret"));
        Assert.DoesNotContain("env-secret", JsonSerializer.Serialize(row));
        var file = Assert.Single(Directory.GetFiles(Path.Combine(bench.Root, "run"), "*", SearchOption.AllDirectories));
        Assert.Equal(bench.Runs.Last()[4], file);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
    }

    private static List<string> Subnets(string file) => [.. Regex.Matches(file, "subnet: \"([^\"]+)\"").Select(m => m.Groups[1].Value)];

    // Docker counts some things of the kernel per user and has few networks to give away: both are shared by all tenants.
    [Fact]
    public async Task Each_app_has_a_user_and_each_environment_networks_of_its_own()
    {
        using var bench = new Bench();
        var (one, two) = (bench.App("one"), bench.App("two"));
        string User() => Regex.Match(bench.Up.Last(), "user: \"([^\"]+)\"").Groups[1].Value;
        async Task<(string User, List<string> Subnets)> Deployed(ExternalApp app, char revision, string environment)
        {
            Assert.Equal("running", (await bench.Deployed(app, revision, environment)).State);
            Assert.EndsWith($" chown {User()} /data", bench.Lines.Last(l => l.Contains("-owner --label")));
            return (User(), Subnets(bench.Up.Last()));
        }
        var (live, preview, other) = (await Deployed(one, 'a', "live"), await Deployed(one, 'a', "preview"), await Deployed(two, 'a', "live"));

        Assert.Equal((live.User, true), (preview.User, live.User != other.User));
        Assert.All(new[] { live.User, other.User }, u => Assert.Matches(@"\A20000000\d\d:20000000\d\d\z", u));
        List<string> all = [.. live.Subnets, .. preview.Subnets, .. other.Subnets];
        Assert.Equal(6, all.Distinct().Count());
        Assert.All(all, s => Assert.Matches(@"\A198\.18\.0\.\d+/29\z", s));

        // They stay with the environment, and are free again when it is gone.
        var downs = bench.Lines.Count(l => l.Contains(" down "));
        Assert.Equal(live.Subnets, (await Deployed(one, 'b', "live")).Subnets);
        Assert.Equal(downs, bench.Lines.Count(l => l.Contains(" down ")));
        bench.Service.Remove(one, "live", data: false);
        Assert.Equal(live.Subnets, (await Deployed(two, 'a', "preview")).Subnets);
        var (user, subnets) = await Deployed(one, 'a', "live");
        Assert.Equal(live.User, user);   // its /data belongs to that number
        Assert.Empty(subnets.Intersect(all));
    }

    [Theory]
    [InlineData("failed to create network ax_inner: Error response from daemon: invalid pool request: Pool overlaps with other one on this address space")]
    [InlineData("Error response from daemon: cannot create network 1 (br-1): conflicts with network 2 (br-2): networks have overlapping IPv4")]
    public async Task Addresses_another_network_has_are_left_out(string said)
    {
        using var bench = new Bench();
        var app = bench.App();
        bench.Answers["network ls"] = new(true, "n1\nn2\nn3");
        bench.Answers["network inspect"] = new(true, "172.17.0.0/16 \n\n198.18.0.0/24 fd00::/64 \n");
        var ups = 0;
        bench.Before = (argv, _) =>
        {
            if (!argv.Contains("up")) return;
            if (++ups == 1) bench.Answers["compose up"] = new(false, said); else bench.Answers.TryRemove("compose up", out DeployResult? _);
        };

        Assert.Equal("running", (await bench.Deployed(app, 'a')).State);

        Assert.Equal(["198.18.1.0/29", "198.18.1.8/29"], Subnets(bench.Up.Last()));
        // What the first try has made goes before the second: it has the old addresses.
        var lines = bench.Lines.ToList();
        Assert.InRange(lines.FindLastIndex(l => l.StartsWith("network rm --force")), lines.FindIndex(l => l.Contains(" up ")), lines.FindLastIndex(l => l.Contains(" up ")));
    }

    [Fact]
    public async Task Without_addresses_an_app_says_so_and_does_not_run()
    {
        using var bench = new Bench();
        var app = bench.App();
        bench.Answers["compose up"] = new(false, "could not find an available, non-overlapping IPv4 address pool among the defaults to assign to the network");

        var row = await bench.Deployed(app, 'a');

        Assert.Equal(("failed", "The Docker host has no free network addresses for this app. An administrator of AspireUI can give external apps another range."), (row.State, row.Reason));
        Assert.InRange(bench.Lines.Count(l => l.Contains(" up ")), 2, 10);
    }

    // The token is read before the probe and the question for space, which take their time.
    [Fact]
    public async Task A_token_revoked_while_its_deploy_waits_deploys_nothing()
    {
        using var bench = new Bench();
        var app = bench.App();
        bench.Before = (argv, _) => { if (argv.Contains("df")) bench.Store.DeleteToken(bench.Token.Id); };

        var refused = await Assert.ThrowsAsync<ExternalAppRefused>(() => bench.Service.DeployAsync(bench.Token, app, "live", ExternalAppComposeTests.Deploy(), default));

        Assert.Equal((401, "external.unauthorized"), (refused.Status, refused.Code));
        Assert.Null(bench.Store.GetEnvironment(app.Id, "live"));
        await Task.Delay(100);
        Assert.Empty(bench.Up);
    }

    // What listens at localhost inside a container is not docker, and it would get the key and the request.
    [Fact]
    public void In_a_container_the_gateway_of_its_network_is_asked_and_not_localhost()
    {
        Assert.Equal(["localhost"], ExternalAppService.OwnAddresses(false, ["eth0"], ["172.17.0.1"]));
        Assert.Equal(["172.17.0.1"], ExternalAppService.OwnAddresses(true, ["lo", "eth0"], ["172.17.0.1"]));
        Assert.Equal(["localhost"], ExternalAppService.OwnAddresses(true, ["lo", "eth0"], []));
        Assert.Equal(["localhost"], ExternalAppService.OwnAddresses(true, ["eth0", "docker0"], ["192.168.1.1"]));   // the network of the host
    }

    [Fact]
    public async Task What_docker_says_about_a_failed_start_shows_no_value()
    {
        using var bench = new Bench();
        var app = bench.App();
        bench.Answers["compose up"] = new(false, "invalid: env-secret at tcp://10.1.2.3:2376");

        var row = await bench.Deployed(app, 'a', env: new() { ["API_KEY"] = "env-secret" });

        Assert.Equal(("failed", "It could not be started on the Docker host."), (row.State, row.Reason));
        Assert.Contains(bench.Log, l => l.Contains("invalid: ***"));
        Assert.DoesNotContain(bench.Log, l => l.Contains("env-secret"));
    }

    [Fact]
    public async Task The_gateway_gets_a_key_of_its_own_that_stands_in_the_file_only()
    {
        using var bench = new Bench();
        var app = bench.App();
        var row = await bench.Deployed(app, 'a');
        var key = bench.Store.Reveal(row.GatewayKeyRef)!;
        Assert.Matches("\\A[0-9a-f]{64}\\z", key);
        Assert.Contains($"-m str {key} }}", bench.Up.Single());
        Assert.Contains("frontend inbound", bench.Up.Single());

        // Another one for the other environment, kept for the next deploy, and in no command and no log.
        Assert.NotEqual(key, bench.Store.Reveal((await bench.Deployed(app, 'a', "preview")).GatewayKeyRef));
        bench.Answers["compose up"] = new(false, $"haproxy.cfg: {key}");
        await bench.Deployed(app, 'b');
        Assert.Equal(key, bench.Store.Reveal(bench.Store.GetEnvironment(app.Id, "live")!.GatewayKeyRef));
        Assert.DoesNotContain(bench.Lines, l => l.Contains(key));
        Assert.Contains(bench.Log, l => l.Contains("haproxy.cfg: ***"));
        Assert.DoesNotContain(bench.Log, l => l.Contains(key));
    }

    [Fact]
    public async Task A_private_origin_that_was_taken_back_is_not_opened_again()
    {
        using var bench = new Bench();
        var app = bench.App();
        const string origin = "http://10.0.0.7:9000";
        ExternalDeploy deploy = ExternalAppComposeTests.Deploy(hosts: [origin]);
        Assert.Equal(422, (await Assert.ThrowsAsync<ExternalAppRefused>(() => bench.Service.DeployAsync(bench.Token, app, "live", deploy, default))).Status);
        bench.Store.SaveToken(bench.Token with { PrivateOrigins = [origin] });
        await bench.Service.DeployAsync(bench.Store.FindToken(bench.Token.Id)!, app, "live", deploy, default);
        Assert.Equal("running", (await bench.Settled(app)).State);
        Assert.Contains("server origin 10.0.0.7:9000", bench.Up.Single());

        bench.Store.SaveToken(bench.Token with { PrivateOrigins = [] });
        await Bench.Once(() => { bench.Service.Start(app, "live"); return Task.FromResult(0); });

        Assert.Equal(("failed", "One of its hosts is no private origin of the token any more. Deploy it again without it."),
            (await bench.Settled(app)) is var row ? (row.State, row.Reason) : default);
        Assert.Single(bench.Up);
    }

    [Fact]
    public async Task An_unbuilt_revision_is_not_deployed()
    {
        using var bench = new Bench();
        var app = bench.App(revisions: "");
        bench.Store.SaveBuild(new(app.Id, Revision('f'), "failed", "", null, "no", "now", "now"));
        bench.Store.SaveBuild(new(app.Id, Revision('d'), "running", "", null, null, "now", null));

        foreach (var c in "efd")
        {
            var refused = await Assert.ThrowsAsync<ExternalAppRefused>(() => bench.Deployed(app, c));
            Assert.Equal((422, "external.invalid"), (refused.Status, refused.Code));
        }
        Assert.Empty(bench.Runs);
        Assert.Empty(bench.Store.ListEnvironments(app.Id));
    }

    [Fact]
    public async Task On_a_full_docker_host_nothing_is_deployed()
    {
        using var bench = new Bench();
        var app = bench.App();
        bench.Answers["run --rm --name axtest-space"] = new(true, ExternalAppBuildTests.FakeDocker.Disk(4000));

        var refused = await Assert.ThrowsAsync<ExternalAppRefused>(() => bench.Deployed(app, 'a'));

        Assert.Equal((503, "external.not_ready"), (refused.Status, refused.Code));
        Assert.Contains("4000 MB", refused.Message);
        Assert.Contains("df -Pk", bench.Lines.Last());
        Assert.Empty(bench.Store.ListEnvironments(app.Id));
    }

    [Fact]
    public async Task A_version_that_does_not_come_up_gives_way_to_the_one_before()
    {
        using var bench = new Bench();
        var app = bench.App(revisions: "abc");
        var good = await bench.Deployed(app, 'a', env: new() { ["V"] = "of-a" });
        bench.Answering = revision => revision == Revision('a');
        bench.AppLog.AddRange(Enumerable.Range(1, 30).Select(i => $"line {i}"));

        var row = await bench.Deployed(app, 'b', env: new() { ["V"] = "of-b" });

        Assert.Equal(("failed", Revision('a'), Revision('a'), true, good.HostPort), (row.State, row.Revision, row.Spec.Revision, row.Wanted, row.HostPort));
        Assert.StartsWith("It did not answer within", row.Reason);
        Assert.EndsWith(string.Join('\n', Enumerable.Range(11, 20).Select(i => $"line {i}")), row.Reason);
        Assert.DoesNotContain("line 10\n", row.Reason);
        Assert.Equal("of-a", bench.Store.Reveal(row.Spec.Env["V"]));
        Assert.Equal(["of-a", "of-b", "of-a"], bench.Up.Select(f => Regex.Match(f, "\"V\": \"(.*)\"").Groups[1].Value));
        Assert.Contains(Revision('a'), bench.Up.Last());

        // Again, because the one it went back to is still a good one.
        Assert.Equal((Revision('a'), "failed"), (await bench.Deployed(app, 'c')) is var again ? (again.Revision, again.State) : default);
        Assert.Contains(Revision('a'), bench.Up.Last());

        // The host itself does not work any more: said, and nothing is made up.
        bench.Answers["compose up"] = new(false, "no");
        Assert.EndsWith("The version before could not be started again.", (await bench.Deployed(app, 'b')).Reason);
    }

    [Fact]
    public async Task A_first_version_that_does_not_come_up_is_stopped()
    {
        using var bench = new Bench { Answering = _ => false };
        var app = bench.App();

        Assert.Equal("failed", (await bench.Deployed(app, 'a')).State);
        Assert.EndsWith("-live stop", bench.Lines.Last());

        // It never answered, so the next one does not give way to it.
        Assert.Equal(("failed", Revision('b')), (await bench.Deployed(app, 'b')) is var row ? (row.State, row.Revision) : default);
        Assert.Equal(2, bench.Up.Count);
    }

    [Fact]
    public async Task A_stopped_app_stays_stopped_after_a_restart()
    {
        using var bench = new Bench();
        var app = bench.App();
        await bench.Deployed(app, 'a');
        await Bench.Once(() => { bench.Service.Stop(app, "live", "by hand"); return Task.FromResult(0); });
        Assert.EndsWith("-live stop --timeout 5", bench.Lines.Last());

        var restarted = bench.New();
        restarted.Recover();
        var row = await restarted.DeployAsync(bench.Token, app, "live", ExternalAppComposeTests.Deploy(new() { ["V"] = "new" }), default);
        Assert.Equal(("stopped", false), (row.State, row.Wanted));
        await Task.Delay(100);
        Assert.Equal(("stopped", false), (bench.Store.GetEnvironment(app.Id, "live") is var kept) ? (kept!.State, kept.Wanted) : default);
        Assert.Single(bench.Up);

        // Started, it has what was deployed in the meantime.
        restarted.Start(app, "live");
        Assert.Equal(("running", true), (await bench.Settled(app)) is var started ? (started.State, started.Wanted) : default);
        Assert.Contains("\"V\": \"new\"", bench.Up.Last());

        // Another revision starts a stopped one.
        await Bench.Once(() => { restarted.Stop(app, "live"); return Task.FromResult(0); });
        Assert.Equal(("running", true), (await bench.Deployed(app, 'b')) is var next ? (next.State, next.Wanted) : default);
    }

    [Fact]
    public async Task A_stopped_version_is_not_started_when_the_next_one_fails()
    {
        using var bench = new Bench();
        var app = bench.App();
        await bench.Deployed(app, 'a');
        await Bench.Once(() => { bench.Service.Stop(app, "live"); return Task.FromResult(0); });
        bench.Answering = _ => false;

        Assert.Equal(("failed", Revision('a'), false), (await bench.Deployed(app, 'b')) is var row ? (row.State, row.Revision, row.Wanted) : default);
        Assert.Equal(2, bench.Up.Count);
        Assert.EndsWith("-live stop", bench.Lines.Last());
    }

    [Fact]
    public void A_deploy_cut_off_by_a_restart_is_failed()
    {
        using var bench = new Bench();
        var app = bench.App();
        foreach (var (name, state) in new[] { ("live", "deploying"), ("preview", "running") })
            bench.Store.SaveEnvironment(new(app.Id, name, Revision('a'), state, null, 20001, bench.Store.Keep("k", "t"), ExternalAppComposeTests.Deploy(), true, "then"));

        bench.New().Recover();

        Assert.Equal(("failed", ExternalAppService.Restarted, "then"), bench.Store.GetEnvironment(app.Id, "live") is var row ? (row!.State, row.Reason, row.CheckedAt) : default);
        Assert.Equal("running", bench.Store.GetEnvironment(app.Id, "preview")!.State);
    }

    // Whatever cuts a deploy off, the version that answered last is still the one to go back to.
    [Theory]
    [InlineData("stop")]
    [InlineData("restart")]
    [InlineData("exception")]
    public async Task A_deploy_that_is_cut_off_does_not_forget_the_good_version(string end)
    {
        using var bench = new Bench();
        var app = bench.App(revisions: "abc");
        await bench.Deployed(app, 'a', env: new() { ["V"] = "of-a" });
        using var up = new ManualResetEventSlim();
        bench.Before = (argv, stop) =>
        {
            if (!argv.Contains("up")) return;
            up.Set();
            if (end == "exception") throw new InvalidOperationException("no");
            stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(20));
        };
        await Bench.Once(() => bench.Service.DeployAsync(bench.Token, app, "live",
            ExternalAppComposeTests.Deploy(new() { ["V"] = "of-b" }) with { Revision = Revision('b') }, default));
        Assert.True(up.Wait(TimeSpan.FromSeconds(20)));
        if (end == "restart") bench.New().Recover();   // as the next process finds it
        if (end != "exception") await Task.Run(() => bench.Service.Stop(app, "live"));
        var cut = await bench.Settled(app);
        Assert.Equal((Revision('a'), Revision('b'), null), (cut.Revision, cut.Spec.Revision, cut.CheckedAt));
        Assert.Equal("of-a", bench.Store.Reveal(cut.Good!.Spec.Env["V"]));
        bench.Before = (_, _) => { };
        bench.Answering = revision => revision == Revision('a');

        var row = await bench.Deployed(app, 'c');

        Assert.Equal(("failed", Revision('a'), Revision('a')), (row.State, row.Revision, row.Spec.Revision));
        Assert.Equal("of-a", bench.Store.Reveal(row.Spec.Env["V"]));
        Assert.NotNull(row.CheckedAt);
        Assert.Null(row.Good);
        if (end == "exception") Assert.Contains("\"V\": \"of-a\"", bench.Up.Last());   // the stopped ones were not wanted
    }

    [Theory]
    [InlineData(true, "It could not be started on this server.")]
    [InlineData(false, "It could not be started on this server. It could not be stopped either and may still run.")]
    public async Task An_unexpected_failure_leaves_no_container_running(bool stops, string reason)
    {
        using var bench = new Bench();
        var app = bench.App();
        var states = new ConcurrentQueue<string>();
        bench.Before = (argv, _) =>
        {
            if (argv.Contains("up")) throw new InvalidOperationException("unexpected");
            if (argv.Contains("stop")) states.Enqueue(bench.Store.GetEnvironment(app.Id, "live")!.State);
        };
        if (!stops) bench.Answers["compose stop"] = new(false, "no answer");

        var row = await bench.Deployed(app, 'a');

        Assert.Equal(("failed", reason), (row.State, row.Reason));
        Assert.EndsWith("-live stop --timeout 5", bench.Lines.Last());
        Assert.Equal(["deploying"], states);   // before the state is written
    }

    [Fact]
    public async Task A_log_that_cannot_be_read_does_not_put_the_apps_lines_into_the_servers()
    {
        using var bench = new Bench(docker: (_, _, line, _, argv) =>
        {
            if (argv.Contains("df")) return new(true, ExternalAppBuildTests.FakeDocker.Disk(100_000));
            if (!argv.Contains("logs")) return new(true, "");
            line!("password=app-secret");
            return new(false, "stopped");
        });
        var app = bench.App();
        await bench.Deployed(app, 'a');

        Assert.Equal(503, Assert.Throws<ExternalAppRefused>(() => bench.Service.Logs(app, "live", 10)).Status);

        Assert.Contains(bench.Log, l => l.Contains("no log of") && l.EndsWith(": stopped"));
        Assert.DoesNotContain(bench.Log, l => l.Contains("app-secret"));
    }

    [Fact]
    public async Task A_port_that_is_taken_on_the_host_is_not_given_away()
    {
        using var bench = new Bench();
        bench.UsedPorts.AddRange(Enumerable.Range(20000, 40));

        Assert.True((await bench.Deployed(bench.App(), 'a')).HostPort >= 20040);

        // What docker publishes, and what the stacks of this host had, also the stopped ones.
        Deployment Stack(string? target, params int[] ports) => new("d", "s", "n", "", "", "stopped", [], "", "", null,
            [.. ports.Select(p => new PortMapping(80, p, true))], TargetId: target);
        Assert.Equal([20001, 20002, 20003], ExternalAppService.UsedPorts(new("local", "l", TargetKind.Local), [20001],
            [Stack(null, 20002, 20003), Stack("box", 20004), Stack(null) with { Ports = null }]));
    }

    // A stopped app publishes nothing, and its port is still its own.
    [Fact]
    public async Task A_stack_does_not_get_the_port_of_an_app_that_is_stopped()
    {
        using var bench = new Bench();
        var app = bench.App();
        var port = (await bench.Deployed(app, 'a')).HostPort;
        await Bench.Once(() => { bench.Service.Stop(app, "live"); return Task.FromResult(0); });
        var stacks = new DeploymentStore(":memory:");
        var hosting = new HostingService(stacks, new PublishService(new CodeGenService()), new DeployService(), externalApps: bench.Store);

        Assert.Contains(port, hosting.PortsOfOthers("dep1", Bench.Target));

        // The port is taken on its own Docker host, also when its token is revoked, and on no other.
        bench.Store.DeleteToken(bench.Token.Id);
        Assert.Equal([port], bench.Store.HostPorts(id => id is null));
        Assert.Empty(bench.Store.HostPorts(id => id == "box"));
    }

    // A stack, or anything else on that host, may have taken it while the app was stopped.
    [Theory]
    [InlineData("Error response from daemon: driver failed programming external connectivity: Bind for 0.0.0.0:20000 failed: port is already allocated")]
    [InlineData("Error response from daemon: failed to bind host port for 0.0.0.0:20000: address already in use")]
    [InlineData("Error response from daemon: Ports are not available: exposing port TCP 0.0.0.0:20000: listen tcp 0.0.0.0:20000: bind")]
    public async Task A_port_that_was_taken_meanwhile_is_replaced(string said)
    {
        using var bench = new Bench();
        var app = bench.App();
        var before = (await bench.Deployed(app, 'a')).HostPort;
        await Bench.Once(() => { bench.Service.Stop(app, "live"); return Task.FromResult(0); });
        var ups = 0;
        bench.Before = (argv, _) =>
        {
            if (!argv.Contains("up")) return;
            if (++ups <= 2) bench.Answers["compose up"] = new(false, said); else bench.Answers.TryRemove("compose up", out DeployResult? _);
        };

        await Bench.Once(() => { bench.Service.Start(app, "live"); return Task.FromResult(0); });
        var row = await bench.Settled(app);

        Assert.Equal(("running", null, 3), (row.State, row.Reason, ups));
        Assert.NotEqual(before, row.HostPort);
        Assert.Contains($"ports: [\"{row.HostPort}:", bench.Up.Last());

        // The version it goes back to has the new one too.
        (ups, bench.Answering) = (1, revision => revision == Revision('a'));
        var back = await bench.Deployed(app, 'b');
        Assert.Equal(("failed", Revision('a')), (back.State, back.Revision));
        Assert.NotEqual(row.HostPort, back.HostPort);
        Assert.Contains($"ports: [\"{back.HostPort}:", bench.Up.Last());
        Assert.DoesNotContain("could not be started again", back.Reason);
    }

    [Fact]
    public async Task A_host_that_refuses_every_port_is_not_asked_for_ever()
    {
        using var bench = new Bench();
        var app = bench.App();
        bench.Answers["compose up"] = new(false, "port is already allocated");

        Assert.Equal(("failed", "It could not be started on the Docker host."), (await bench.Deployed(app, 'a')) is var row ? (row.State, row.Reason) : default);

        Assert.InRange(bench.Lines.Count(l => l.Contains(" up ")), 2, 10);
    }

    // "docker image prune -a" takes every image that no container uses.
    [Fact]
    public async Task An_image_that_is_gone_from_the_host_can_be_built_again()
    {
        const string gone = "The image is gone from the Docker host. Build it again.";
        using var bench = new Bench();
        var app = bench.App();
        await bench.Deployed(app, 'a');
        bench.Before = (argv, _) => { if (argv.Contains("up")) bench.Answers["compose up"] = new(false, "Error response from daemon: No such image"); };

        // Not because the start failed: docker has to say that it has no such image.
        foreach (var other in new DeployResult[] { new(true, "[]"), new(false, "Cannot connect to the Docker daemon") })
        {
            bench.Answers["image inspect"] = other;
            Assert.Equal("It could not be started on the Docker host.", (await bench.Deployed(app, 'b')).Reason!.Split('\n')[0]);
            Assert.Equal("succeeded", bench.Store.GetBuild(app.Id, Revision('b'))!.State);
        }

        bench.Answers["image inspect"] = new(false, $"Error response from daemon: No such image: axtest-{app.Id[..12]}:{Revision('b')}");
        Assert.StartsWith(gone, (await bench.Deployed(app, 'b')).Reason);
        Assert.Equal(("failed", gone), bench.Store.GetBuild(app.Id, Revision('b')) is { } build ? (build.State, build.Error) : default);
        var refused = await Assert.ThrowsAsync<ExternalAppRefused>(() => bench.Deployed(app, 'b'));
        Assert.Equal((422, gone), (refused.Status, refused.Message));

        // The same revision may be sent again.
        var folder = Directory.CreateDirectory(Path.Combine(bench.Root, "upload")).FullName;
        Assert.Equal("queued", bench.Builder.Enqueue(app, bench.Token, Revision('b'), folder)!.State);
    }

    [Fact]
    public void Each_bound_of_a_deploy_holds_at_the_number_itself()
    {
        static bool Ok(ExternalDeploy deploy) => ExternalAppService.Problem(deploy, [], 1024) is null;
        var plain = ExternalAppComposeTests.Deploy();
        ExternalDeploy Hosts(int n) => plain with { Hosts = [.. Enumerable.Range(1, n).Select(i => $"https://h{i}.example.com")] };
        ExternalDeploy Variables(int n) => plain with { Env = Enumerable.Range(1, n).ToDictionary(i => $"V{i}", _ => "v") };
        ExternalDeploy Value(int n) => plain with { Env = new Dictionary<string, string> { ["V"] = new('v', n) } };
        ExternalDeploy Health(int n) => plain with { HealthPath = "/" + new string('h', n - 1) };

        foreach (var (at, over) in new[] { (Hosts(50), Hosts(51)), (Variables(100), Variables(101)), (Value(16_384), Value(16_385)), (Health(200), Health(201)) })
            Assert.Equal((true, false), (Ok(at), Ok(over)));
    }

    [Fact]
    public async Task One_thing_at_a_time_and_a_stop_ends_a_deploy()
    {
        using var bench = new Bench();
        var app = bench.App();
        using var up = new ManualResetEventSlim();
        bench.Before = (argv, stop) => { if (argv.Contains("up")) { up.Set(); stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(20)); } };
        await bench.Service.DeployAsync(bench.Token, app, "live", ExternalAppComposeTests.Deploy(), default);
        Assert.True(up.Wait(TimeSpan.FromSeconds(20)));

        Assert.Equal(409, (await Assert.ThrowsAsync<ExternalAppRefused>(() => bench.Service.DeployAsync(bench.Token, app, "live", ExternalAppComposeTests.Deploy(), default))).Status);
        Assert.Equal(409, Assert.Throws<ExternalAppRefused>(() => bench.Service.Start(app, "live")).Status);
        await Task.Run(() => bench.Service.Stop(app, "live", "too much"));

        Assert.Equal(("stopped", "too much", false), bench.Store.GetEnvironment(app.Id, "live") is var row ? (row!.State, row.Reason, row.Wanted) : default);
        Assert.EndsWith("stop --timeout 5", bench.Lines.Last());
    }

    [Fact]
    public async Task A_deploy_after_one_that_was_cut_off_finds_the_way_free()
    {
        using var bench = new Bench();
        var app = bench.App();
        using var reached = bench.CutOffAtTheOwner($"axtest-{app.Id[..12]}-live");
        await bench.Service.DeployAsync(bench.Token, app, "live", ExternalAppComposeTests.Deploy(), default);
        Assert.True(reached.Wait(TimeSpan.FromSeconds(20)));
        await Task.Run(() => bench.Service.Stop(app, "live"));

        Assert.Equal("running", (await bench.Deployed(app, 'b')).State);
    }

    [Fact]
    public async Task A_removal_that_cuts_off_a_deploy_removes_the_data_too()
    {
        using var bench = new Bench();
        var app = bench.App();
        using var reached = bench.CutOffAtTheOwner($"axtest-{app.Id[..12]}-live");
        await bench.Service.DeployAsync(bench.Token, app, "live", ExternalAppComposeTests.Deploy(), default);
        Assert.True(reached.Wait(TimeSpan.FromSeconds(20)));

        await Task.Run(() => bench.Service.Remove(app, null, data: true));

        Assert.Null(bench.Store.Find(bench.Token.Id, "app-1"));
        Assert.Empty(bench.Store.ListEnvironments(app.Id));
    }

    [Fact]
    public async Task An_app_whose_file_cannot_be_read_is_still_stopped_and_removed()
    {
        using var bench = new Bench();
        var app = bench.App();
        await bench.Deployed(app, 'a');
        File.WriteAllText(Path.Combine(bench.Root, "run", app.Id, "live", "compose.yaml"), "services: [}\n\tnull: \"");

        await Bench.Once(() => { bench.Service.Stop(app, "live"); return Task.FromResult(0); });
        Assert.Equal("stopped", bench.Store.GetEnvironment(app.Id, "live")!.State);
        Assert.EndsWith("-live stop --timeout 5", bench.Lines.Last());

        await Task.Run(() => bench.Service.Remove(app, "live", data: false));
        Assert.Contains($"compose axtest-{app.Id[..12]}-live down --timeout 5 --remove-orphans", bench.Lines);
        Assert.Empty(bench.Store.ListEnvironments(app.Id));
    }

    [Fact]
    public void Reading_the_log_before_there_is_a_file_writes_none()
    {
        using var bench = new Bench();
        var app = bench.App();
        // As a first deploy leaves it between its record and its file.
        bench.Store.SaveEnvironment(new(app.Id, "live", Revision('a'), "deploying", null, 20001, bench.Store.Keep("k", "t"), ExternalAppComposeTests.Deploy(), true, null));

        Assert.Equal("", bench.Service.Logs(app, "live", 100));

        Assert.Empty(bench.Runs);
        Assert.False(Directory.Exists(Path.Combine(bench.Root, "run")));
    }

    [Fact]
    public async Task Every_environment_has_a_port_of_its_own_and_keeps_it()
    {
        using var bench = new Bench();
        var (one, two) = (bench.App("one"), bench.App("two"));
        var ports = new List<int>();
        foreach (var (app, name) in new[] { (one, "live"), (one, "preview"), (two, "live") }) ports.Add((await bench.Deployed(app, 'a', name)).HostPort);
        Assert.Equal(3, ports.Distinct().Count());
        Assert.Equal(ports[0], (await bench.Deployed(one, 'b')).HostPort);
        Assert.Equal(2, bench.Lines.Where(l => l.StartsWith("volume create") && l.Contains(one.Id)).Select(l => l.Split(' ')[^1]).Distinct().Count());
    }

    // ---- remove

    [Fact]
    public async Task Removing_an_environment_keeps_its_data_unless_asked()
    {
        using var bench = new Bench();
        var app = bench.App();
        await bench.Deployed(app, 'a', env: new() { ["K"] = "env-secret" });
        await bench.Deployed(app, 'a', "preview");
        var p = $"axtest-{app.Id[..12]}-live";
        var before = bench.Runs.Count;

        await Task.Run(() => bench.Service.Remove(app, "live", data: false));

        Assert.Equal([$"compose {p} down --timeout 5 --remove-orphans", $"network rm --force {p}_inner {p}_outer", $"rm --force {p}-owner {p}-size"], bench.Lines.Skip(before));
        Assert.Equal("preview", Assert.Single(bench.Store.ListEnvironments(app.Id)).Name);
        Assert.False(Directory.Exists(Path.Combine(bench.Root, "run", app.Id, "live")));

        // Gone already is no failure, and the data that was kept can still go.
        before = bench.Runs.Count;
        bench.Service.Remove(app, "live", data: false);
        Assert.Equal(before, bench.Runs.Count);
        bench.Service.Remove(app, "live", data: true);
        Assert.Equal([$"rm --force {p}-owner {p}-size", $"volume rm --force {p}_data"], bench.Lines.Skip(before));
    }

    [Theory]
    [InlineData("compose down")]
    [InlineData("network rm")]
    [InlineData("volume rm --force axtest-")]
    [InlineData("image ls")]
    public async Task A_removal_that_failed_half_way_goes_on_at_the_next_call(string failing)
    {
        using var bench = new Bench();
        var app = bench.App();
        await bench.Deployed(app, 'a');
        await bench.Deployed(app, 'a', "preview");
        bench.Answers[failing] = new(false, "Cannot connect to tcp://10.1.2.3:2376");

        var refused = await Assert.ThrowsAsync<ExternalAppRefused>(() => Task.Run(() => bench.Service.Remove(app, null, data: true)));
        Assert.Equal((503, "external.not_ready"), (refused.Status, refused.Code));
        Assert.DoesNotContain("10.1.2.3", refused.Message);
        Assert.NotNull(bench.Store.Find(bench.Token.Id, "app-1"));
        Assert.Equal(2, bench.Store.ListBuilds(app.Id).Count);
        Assert.Equal(failing == "image ls" ? 0 : 2, bench.Store.ListEnvironments(app.Id).Count);

        bench.Answers.TryRemove(failing, out _);
        await Task.Run(() => bench.Service.Remove(app, null, data: true));
        Assert.Null(bench.Store.Find(bench.Token.Id, "app-1"));
        Assert.Empty(bench.Store.ListEnvironments(app.Id));
        Assert.False(Directory.EnumerateFiles(Path.Combine(bench.Root, "run"), "*", SearchOption.AllDirectories).Any());

        // Environments, then what the builds left.
        var lines = bench.Lines.ToList();
        Assert.True(lines.FindLastIndex(l => l.Contains(" down ")) < lines.FindLastIndex(l => l.StartsWith("rm --force --volumes")));
        Assert.Contains($"volume rm --force axtest-{app.Id[..12]}-live_data", lines);
        Assert.Contains($"volume rm --force axtest-{app.Id[..12]}-preview_data", lines);
    }

    [Fact]
    public async Task An_app_that_is_being_removed_takes_no_deploy()
    {
        using var bench = new Bench();
        var app = bench.App();
        var second = 0;
        bench.Before = (argv, _) =>
        {
            if (argv is not ["image", "ls", ..]) return;
            second = Assert.ThrowsAny<ExternalAppRefused>(() => bench.Service.DeployAsync(bench.Token, app, "live", ExternalAppComposeTests.Deploy(), default).GetAwaiter().GetResult()).Status;
        };

        await Task.Run(() => bench.Service.Remove(app, null, data: true));

        Assert.Equal(409, second);
        Assert.Equal(404, (await Assert.ThrowsAsync<ExternalAppRefused>(async () =>
        {
            bench.Store.SaveApp(app); bench.Store.SaveBuild(new(app.Id, Revision('a'), "succeeded", "", "i", null, "now", "now"));
            bench.Before = (argv, _) => { if (argv.Contains("df")) bench.Store.DeleteApp(app.Id); };   // a request that was on its way
            await bench.Service.DeployAsync(bench.Token, app, "live", ExternalAppComposeTests.Deploy(), default);
        })).Status);
    }

    // ---- asking whether it answers

    [Theory]
    [InlineData(200, "/health", true)]
    [InlineData(302, "/health", true)]
    [InlineData(404, "/health", false)]
    [InlineData(503, "/health", false)]
    [InlineData(404, null, true)]
    [InlineData(500, null, true)]
    [InlineData(502, null, false)]
    [InlineData(503, null, false)]
    [InlineData(504, null, false)]
    public void The_gateways_own_no_is_no_answer_of_the_app(int status, string? path, bool up) => Assert.Equal(up, ExternalAppService.IsUp(status, path));

    [Fact]
    public async Task An_app_is_asked_on_its_port_and_a_redirect_is_not_followed()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var asked = new ConcurrentQueue<string>();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var reader = new StreamReader(client.GetStream());
                asked.Enqueue(await reader.ReadLineAsync() ?? "");
                while (await reader.ReadLineAsync() is { Length: > 0 } line) if (line.StartsWith("X-App-Gateway-Key")) asked.Enqueue(line);
                await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nX-App-Answer: container\r\nLocation: http://localhost:{port}/elsewhere\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            }
        });
        using var bench = new Bench();
        var app = bench.App();
        var key = new string('7', 64);
        var row = bench.Store.SaveEnvironment(new(app.Id, "live", Revision('a'), "stopped", null, port, bench.Store.Keep(key, "t"),
            ExternalAppComposeTests.Deploy() with { HealthPath = "/health" }, false, null));
        var service = new ExternalAppService(bench.Store, bench.Builder, _ => new("local", "This machine", TargetKind.Local), (_, _, _, _, _) => new(true, ""),
            Path.Combine(bench.Root, "other"), _ => [], patience: TimeSpan.FromSeconds(20), log: bench.Log.Enqueue);

        service.Start(app, "live");

        Assert.Equal("running", (await bench.Settled(app)).State);
        Assert.Equal(["GET /health HTTP/1.1", "X-App-Gateway-Key: " + key], asked);
    }

    [Fact]
    public void Addresses_a_check_had_when_the_server_was_killed_are_free_after_the_restart()
    {
        using var bench = new Bench();
        Assert.Equal(["198.18.0.0/29"], bench.Store.Subnets(ExternalAppProbe.Holder, ["cut-off"], [], out _)!);
        bench.New().Recover();
        Assert.Equal(["198.18.0.0/29"], bench.Store.Subnets("app", ["live-inner"], [], out _)!);
    }

    [Fact]
    public void A_remote_host_is_asked_at_its_own_address()
    {
        Assert.Equal(["nas.local"], ExternalAppService.Addresses(new("a", "a", TargetKind.Ssh, PublicHost: "apps.example.com", Ssh: new("nas.local", 22, "root"))));
        Assert.Equal(["10.0.0.5"], ExternalAppService.Addresses(new("b", "b", TargetKind.DockerTcp, DockerHost: "tcp://10.0.0.5:2376")));
    }

    // ---- with docker

    internal static string Docker(params string[] argv)
    {
        var result = new DeployService().RunArgv(120_000, argv);
        Assert.True(result.Ok, string.Join(' ', argv) + ": " + result.Log);
        return result.Log.Trim();
    }

    // The image is built here and not by the builder, which has tests of its own.
    internal static async Task WithDocker(string command, Func<Bench, ExternalApp, string, Task> test)
    {
        var runner = new DeployService();
        using var bench = new Bench(docker: (_, env, line, stop, argv) => runner.WithEnvironment(env).RunArgv(line, stop, argv));
        var app = bench.App(revisions: "a");
        var image = bench.Store.GetBuild(app.Id, Revision('a'))!.Image!;
        var folder = Directory.CreateDirectory(Path.Combine(bench.Root, "image")).FullName;
        // /data belongs to root in it, as in most images that have one.
        File.WriteAllText(Path.Combine(folder, "Dockerfile"), $"FROM {HostCapabilities.ProbeImage}\nRUN mkdir /data && touch /data/of-the-image\nVOLUME /data\nCMD [\"sh\", \"-c\", {JsonSerializer.Serialize(command)}]\n");
        try
        {
            Docker("build", "--label", $"aspireui.external={app.Id}", "--label", "aspireui.external.test=1", "-t", image, folder);
            var row = await bench.Service.DeployAsync(bench.Token, app, "live", ExternalAppComposeTests.Deploy(memoryMb: 64), default);
            for (var i = 0; i < 6000 && row.State == "deploying"; i++, await Task.Delay(50)) row = bench.Store.GetEnvironment(app.Id, "live")!;
            Assert.True(row.State == "running", $"{row.Reason}\n{string.Join('\n', bench.Log)}");
            await test(bench, app, $"axtest-{app.Id[..12]}-live");
        }
        finally
        {
            await Bench.Once(() => { bench.Service.Remove(app, null, data: true); return Task.FromResult(0); });
        }
        var name = "name=axtest-" + app.Id[..12];
        Assert.Equal("", Docker("ps", "--all", "--quiet", "--filter", name));
        Assert.Equal("", Docker("network", "ls", "--quiet", "--filter", name));
        Assert.Equal("", Docker("volume", "ls", "--quiet", "--filter", name));
        Assert.Equal("", Docker("image", "ls", "--quiet", "--filter", $"label=aspireui.external={app.Id}"));
    }

    [Fact, Trait("Category", "Docker")]
    public Task A_container_has_no_capabilities_and_no_way_to_gain_any() => WithDocker("sleep 600", (bench, app, project) =>
    {
        var seen = Docker("exec", project + "-app-1", "sh", "-c", """
            grep -E '^(CapEff|CapBnd|CapPrm|CapInh|CapAmb|NoNewPrivs|Uid):' /proc/self/status | tr '\t' ' '
            touch /x 2>/dev/null && echo "root writable"
            touch /data/x && echo "data writable"
            touch /tmp/x && echo "tmp writable"
            ls /data
            ip route | grep -q ^default && echo "way out"
            echo "$PORT $DATA_DIR"
            """.ReplaceLineEndings("\n")).Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal(["Uid: 2000000001 2000000001 2000000001 2000000001", "CapInh: 0000000000000000", "CapPrm: 0000000000000000", "CapEff: 0000000000000000",
            "CapBnd: 0000000000000000", "CapAmb: 0000000000000000", "NoNewPrivs: 1", "data writable", "tmp writable", "x", "8080 /data"], seen);
        Assert.Equal("running", Docker("container", "inspect", "--format", "{{.State.Status}}", project + "-gateway-1"));   // it takes its configuration
        return Task.CompletedTask;
    });

    [Fact, Trait("Category", "Docker")]
    public Task An_app_that_takes_too_much_memory_is_ended_alone() =>
        WithDocker("echo started; sleep 5; head -c 200000000 /dev/zero | tail -c 199999999 > /dev/null; echo survived; sleep 600", async (bench, app, project) =>
        {
            string Of(string service, string what) => Docker("container", "inspect", "--format", what, $"{project}-{service}-1");
            // tail holds it all in memory; the kernel ends it, or the shell with it.
            var log = "";
            for (var i = 0; i < 120 && !(log.Contains("survived") || Of("app", "{{.RestartCount}}") != "0" || Of("app", "{{.State.OOMKilled}}") == "true"); i++, await Task.Delay(500))
                log = bench.Service.Logs(app, "live", 50);
            Assert.True(Of("app", "{{.RestartCount}}") != "0" || Of("app", "{{.State.OOMKilled}}") == "true", log);
            Assert.Equal("67108864 67108864 500000000 128", Of("app", "{{.HostConfig.Memory}} {{.HostConfig.MemorySwap}} {{.HostConfig.NanoCpus}} {{.HostConfig.PidsLimit}}"));
            Assert.Equal("running 0", Of("gateway", "{{.State.Status}} {{.RestartCount}}"));
        });

    [Fact, Trait("Category", "Docker")]
    public Task Networks_have_the_addresses_of_the_records_and_go_around_those_that_are_taken() => WithDocker("sleep 600", async (bench, app, project) =>
    {
        string Of(string network) => Docker("network", "inspect", "--format", "{{(index .IPAM.Config 0).Subnet}}", network);
        IReadOnlyList<string> Recorded(string environment) => bench.Store.Subnets(app.Id, [environment + "-inner", environment + "-outer"], [], out _)!;
        Assert.Equal(["198.18.0.0/29", "198.18.0.8/29"], Recorded("live"));
        Assert.Equal(Recorded("live"), [Of(project + "_inner"), Of(project + "_outer")]);

        var foreign = $"axtest-{app.Id[..12]}-foreign";
        Docker("network", "create", "--label", "aspireui.external.test=1", "--subnet", "198.18.0.16/28", foreign);
        try
        {
            var preview = project.Replace("-live", "-preview");
            Assert.True((await bench.Deployed(app, 'a', "preview")).State == "running", string.Join('\n', bench.Log));
            Assert.Equal(["198.18.0.32/29", "198.18.0.40/29"], [Of(preview + "_inner"), Of(preview + "_outer")]);
        }
        finally { Docker("network", "rm", foreign); }
    });

    // Docker has some thirty networks to give away by itself, and other projects need theirs.
    [Fact, Trait("Category", "Docker")]
    public Task Forty_environments_leave_dockers_own_addresses_to_others() => WithDocker("sleep 600", async (bench, app, project) =>
    {
        var image = bench.Store.GetBuild(app.Id, Revision('a'))!.Image!;
        var apps = Enumerable.Range(0, 19).Select(i => bench.App("many-" + i, "a")).ToList();
        var ordinary = new[] { "one", "two" }.Select(n => $"axtest-{app.Id[..12]}-ordinary-{n}").ToList();
        var file = Path.Combine(bench.Root, "ordinary.yml");
        File.WriteAllText(file, $"services:\n  web:\n    image: {HostCapabilities.ProbeImage}\n    command: [\"sleep\", \"600\"]\n    init: true\n");
        // All of it is removed, whatever fails on the way: what stays comes back with Docker.
        System.Collections.Concurrent.ConcurrentQueue<Exception> failed = [];
        async Task Try(Func<Task> what) { try { await what(); } catch (Exception e) { failed.Enqueue(e); } }
        Task Each(IEnumerable<ExternalApp> of, Func<ExternalApp, CancellationToken, ValueTask> what) => Parallel.ForEachAsync(of, new ParallelOptions { MaxDegreeOfParallelism = 4 }, what);
        await Try(async () =>
        {
            foreach (var other in apps) Docker("tag", image, bench.Store.GetBuild(other.Id, Revision('a'))!.Image!);
            await Each([app, .. apps], async (one, _) =>
            {
                foreach (var environment in one == app ? new[] { "preview" } : ["live", "preview"])
                {
                    var row = await bench.Service.DeployAsync(bench.Token, one, environment, ExternalAppComposeTests.Deploy(memoryMb: 64), default);
                    for (var i = 0; i < 2400 && row.State == "deploying"; i++, await Task.Delay(50)) row = bench.Store.GetEnvironment(one.Id, environment)!;
                    Assert.True(row.State == "running", $"{one.ExternalId} {environment}: {row.Reason}\n{string.Join('\n', bench.Log)}");
                }
            });
            foreach (var other in ordinary) Docker("compose", "--project-name", other, "--file", file, "up", "--detach");

            var ours = Docker("network", "ls", "--quiet", "--filter", "label=aspireui.external").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var subnets = Docker(["network", "inspect", "--format", "{{.Name}} {{(index .IPAM.Config 0).Subnet}}", .. ours]).Split('\n').Select(l => l.Trim().Split(' '))
                .Where(l => l[0].StartsWith("axtest-") && l[0].EndsWith("er")).Select(l => l[1]).ToList();   // inner and outer
            Assert.Equal((80, 80), (subnets.Count, subnets.Distinct().Count()));
            Assert.All(subnets, s => Assert.True(ExternalAppNetworks.Default.Contains(System.Net.IPNetwork.Parse(s).BaseAddress), s));
        });
        foreach (var other in ordinary) await Try(() => Task.FromResult(Docker("compose", "--project-name", other, "--file", file, "down", "--timeout", "1")));
        await Each(apps, async (one, _) => await Try(() => Bench.Once(() => { bench.Service.Remove(one, null, data: true); return Task.FromResult(0); })));
        foreach (var name in apps.Select(a => "axtest-" + a.Id[..12]).Concat(ordinary))
            await Try(() => { Assert.Equal((name, ""), (name, Docker("ps", "--all", "--quiet", "--filter", "name=" + name) + Docker("network", "ls", "--quiet", "--filter", "name=" + name))); return Task.CompletedTask; });
        if (!failed.IsEmpty) throw new AggregateException(failed);
    });

    // The kernel counts some things for each user, whatever the container: here the inotify instances.
    [Fact, Trait("Category", "Docker")]
    public Task What_one_app_uses_up_is_there_for_another_one() => WithDocker("sleep 600", async (bench, app, project) =>
    {
        string In(string container, string command) => Docker("exec", container, "sh", "-c", command);
        var other = bench.App("other", "");
        // Opens them until there are no more, says how many it got, and holds them when it is told to.
        const string open = "import ctypes,sys,time; c=ctypes.CDLL(None); n=0\nwhile c.inotify_init()>=0: n+=1\nprint(n,flush=True); time.sleep(int(sys.argv[1]))";
        var script = Path.Combine(bench.Root, "open.py");
        File.WriteAllText(script, open);
        // Not with a build: that would leave Python in Docker's build cache, where nothing has a name to remove it by.
        var python = $"axtest-{app.Id[..12]}-python";
        try
        {
            Docker("run", "--name", python, "--label", "aspireui.external.test=1", HostCapabilities.ProbeImage, "apk", "add", "--no-cache", "python3");
            Docker("cp", script, python + ":/open.py");
            foreach (var one in new[] { app, other })
            {
                var image = $"axtest-{one.Id[..12]}:{Revision('b')}";
                Docker("commit", "--change", $"LABEL aspireui.external={one.Id}", "--change", "CMD [\"sleep\", \"600\"]", python, image);
                bench.Store.SaveBuild(new(one.Id, Revision('b'), "succeeded", "", image, null, "now", "now"));
            }
            foreach (var (one, environment) in new[] { (app, "live"), (app, "preview"), (other, "live") })
                Assert.Equal("running", (await bench.Deployed(one, 'b', environment)).State);

            var most = int.Parse(In(project + "-app-1", "cat /proc/sys/fs/inotify/max_user_instances"));
            // A process may be allowed fewer files than that, so several of them hold them.
            var held = 0;
            for (var i = 0; i < 40 && held < most; i++)
                held += int.Parse(In(project + "-app-1", $"python3 /open.py 300 > /tmp/{i} 2>&1 & until [ -s /tmp/{i} ]; do sleep 0.2; done; cat /tmp/{i}"));
            Assert.Equal(most, held);
            Assert.Equal("0", In(project.Replace("-live", "-preview") + "-app-1", "python3 /open.py 0"));   // the same user: they are used up
            Assert.NotEqual("0", In($"axtest-{other.Id[..12]}-live-app-1", "python3 /open.py 0"));
        }
        finally
        {
            try { await Bench.Once(() => { bench.Service.Remove(other, null, data: true); return Task.FromResult(0); }); }
            finally { Docker("rm", "--force", python); }
        }
    });

    [Fact, Trait("Category", "Docker")]
    public Task A_port_another_container_has_taken_is_replaced() => WithDocker("sleep 600", async (bench, app, project) =>
    {
        await Bench.Once(() => { bench.Service.Stop(app, "live"); return Task.FromResult(0); });
        var port = bench.Store.GetEnvironment(app.Id, "live")!.HostPort;
        var other = $"axtest-{app.Id[..12]}-other";
        Docker("run", "--detach", "--name", other, "--label", "aspireui.external.test=1", "--publish", $"{port}:80", HostCapabilities.ProbeImage, "sleep", "600");
        try
        {
            await Bench.Once(() => { bench.Service.Start(app, "live"); return Task.FromResult(0); });
            var row = await bench.Settled(app);
            Assert.True(row.State == "running", $"{row.Reason}\n{string.Join('\n', bench.Log)}");
            Assert.NotEqual(port, row.HostPort);
            Assert.Contains($":{row.HostPort}", Docker("port", project + "-gateway-1"));
        }
        finally { Docker("rm", "--force", other); }
    });

    [Fact, Trait("Category", "Docker")]
    public Task An_image_somebody_removed_is_named_as_the_reason() => WithDocker("sleep 600", async (bench, app, project) =>
    {
        await Bench.Once(() => { bench.Service.Stop(app, "live"); return Task.FromResult(0); });
        Docker("rm", "--force", project + "-app-1");
        Docker("image", "rm", "--force", bench.Store.GetBuild(app.Id, Revision('a'))!.Image!);
        await Bench.Once(() => { bench.Service.Start(app, "live"); return Task.FromResult(0); });
        Assert.Equal(("failed", "The image is gone from the Docker host. Build it again."), await bench.Settled(app) is var row ? (row.State, row.Reason) : default);
        Assert.Equal("failed", bench.Store.GetBuild(app.Id, Revision('a'))!.State);
    });
}

[Collection("ServerIntegration")]
public class ExternalAppEnvironmentEndpointTests(ExternalAppFactory f) : IClassFixture<ExternalAppFactory>
{
    private const string Route = "/api/external/apps/app-1/environments/";
    private static readonly string Revision = new('a', 64);

    private async Task<(ExternalApp App, HttpClient Client)> Caller()
    {
        var store = f.Services.GetRequiredService<ExternalAppStore>();
        var (token, secret) = store.CreateToken("runs", new(), [], null);
        var client = f.CreateClient();
        client.DefaultRequestHeaders.Add("X-AspireUI-Token", secret);
        (await client.PutAsJsonAsync("/api/external/apps/app-1", new { name = "Orders", owner = "kim" })).EnsureSuccessStatusCode();
        var app = store.Find(token.Id, "app-1")!;
        store.SaveBuild(new(app.Id, Revision, "succeeded", "", "axtest-image:1", null, "now", "now"));
        return (app, client);
    }

    private static async Task<string> Expect(HttpStatusCode status, string code, HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"{response.StatusCode}: {text}");
        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal(["code", "message"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(code, body.GetProperty("code").GetString());
        return body.GetProperty("message").GetString()!;
    }

    [Fact]
    public async Task An_environment_is_deployed_stopped_started_read_and_removed()
    {
        var (app, client) = await Caller();
        f.Builds.Compose = (argv, line) => { if (argv.Contains("logs")) { line!("one"); line("two"); } return new(true, ""); };

        var answer = await client.PutAsJsonAsync(Route + "live", new { revision = Revision, port = 8080, healthPath = "/health", hosts = new[] { "https://api.example.com" },
            env = new { API_KEY = "env-secret" }, cpus = 0.25, memoryMb = 64, dataMb = 10 });
        Assert.Equal(HttpStatusCode.Accepted, answer.StatusCode);
        var text = await answer.Content.ReadAsStringAsync();
        Assert.Equal(["name", "revision", "state", "reason", "wanted", "checkedAt", "note"], JsonDocument.Parse(text).RootElement.EnumerateObject().Select(p => p.Name));
        Assert.DoesNotContain("env-secret", text);
        await State(client, "running");

        var before = f.Builds.Runs.Count;
        (await client.GetAsync("/api/external/apps")).EnsureSuccessStatusCode();
        Assert.Equal(before, f.Builds.Runs.Count);   // a list asks no docker

        Assert.Equal("one\ntwo", await client.GetStringAsync(Route + "live/logs?tail=2"));
        Assert.StartsWith("text/plain", (await client.GetAsync(Route + "live/logs")).Content.Headers.ContentType!.ToString());
        Assert.Contains(f.Builds.Runs, r => r.Argv.Contains("200") && r.Argv.Contains("logs"));

        Assert.Equal("stopped", (await Again(() => client.PostAsync(Route + "live/stop", null))).GetProperty("state").GetString());
        Assert.Equal("deploying", (await Again(() => client.PostAsync(Route + "live/start", null))).GetProperty("state").GetString());
        await State(client, "running");

        var volume = $"volume rm --force axtest-{app.Id[..12]}-live_data";
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(Route + "live")).StatusCode);
        Assert.DoesNotContain(volume, f.Builds.Lines);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(Route + "live?data=true")).StatusCode);
        Assert.Contains(volume, f.Builds.Lines);
        await Expect(HttpStatusCode.NotFound, "external.not_found", await client.GetAsync(Route + "live/logs"));
        await Expect(HttpStatusCode.NotFound, "external.not_found", await client.PostAsync(Route + "live/start", null));
        await Expect(HttpStatusCode.NotFound, "external.not_found", await client.PostAsync(Route + "live/stop", null));
    }

    [Fact]
    public async Task The_log_of_an_environment_without_a_file_is_empty()
    {
        var (app, client) = await Caller();
        var store = f.Services.GetRequiredService<ExternalAppStore>();
        store.SaveEnvironment(new(app.Id, "live", Revision, "deploying", null, 20001, store.Keep("k", "t"), ExternalAppComposeTests.Deploy(), true, null));
        f.Builds.Compose = (_, line) => { line?.Invoke("of docker"); return new(true, ""); };

        var answer = await client.GetAsync(Route + "live/logs");

        Assert.Equal((HttpStatusCode.OK, ""), (answer.StatusCode, await answer.Content.ReadAsStringAsync()));
    }

    private static async Task<JsonElement> Again(Func<Task<HttpResponseMessage>> ask)
    {
        for (var i = 0; i < 500; i++, await Task.Delay(20))
            if (await ask() is { StatusCode: not HttpStatusCode.Conflict } answer) return await answer.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        throw new TimeoutException();
    }

    private static async Task State(HttpClient client, string state)
    {
        for (var i = 0; i < 500; i++, await Task.Delay(20))
            if ((await client.GetFromJsonAsync<JsonElement>("/api/external/apps/app-1")).GetProperty("environments")[0].GetProperty("state").GetString() == state) return;
        Assert.Fail($"it did not become {state}");
    }

    public static TheoryData<string> Refused => new()
    {
        """{"port":8080}""",
        """{"revision":"latest","port":8080}""",
        """{"revision":"R"}""",
        """{"revision":"R","port":80}""",
        """{"revision":"R","port":70000}""",
        """{"revision":"R","port":8080,"healthPath":"health"}""",
        """{"revision":"R","port":8080,"healthPath":"//evil.example.com/"}""",
        """{"revision":"R","port":8080,"healthPath":"/a?b"}""",
        """{"revision":"R","port":8080,"healthPath":"/a b"}""",
        """{"revision":"R","port":8080,"hosts":["api.example.com"]}""",
        """{"revision":"R","port":8080,"hosts":["https://10.0.0.1"]}""",
        """{"revision":"R","port":8080,"hosts":[null]}""",
        """{"revision":"R","port":8080,"env":{"PORT":"1"}}""",
        """{"revision":"R","port":8080,"env":{"DATA_DIR":"/"}}""",
        """{"revision":"R","port":8080,"env":{"A B":"1"}}""",
        """{"revision":"R","port":8080,"env":{"A":null}}""",
        """{"revision":"R","port":8080,"env":{"A":"\u0000"}}""",
        """{"revision":"R","port":8080,"cpus":0}""",
        """{"revision":"R","port":8080,"cpus":-1}""",
        """{"revision":"R","port":8080,"memoryMb":0}""",
        """{"revision":"R","port":8080,"memoryMb":-1}""",
        """{"revision":"R","port":8080,"dataMb":0}""",
        """{"revision":"R","port":8080,"dataMb":1025}""",   // more than the token allows
        """{"revision":"R","port":8080,"pids":0}""",
        """{"revision":"R","port":8080,"privileged":true}""",
        """{"revision":"R","port":8080,"volumes":["/:/host"]}""",
        "null",
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task What_a_deploy_may_not_ask_for_is_refused(string body)
    {
        var (app, client) = await Caller();
        var before = f.Builds.Runs.Count;

        await Expect(HttpStatusCode.UnprocessableEntity, "external.invalid",
            await client.PutAsync(Route + "live", new StringContent(body.Replace("\"R\"", $"\"{Revision}\""), Encoding.UTF8, "application/json")));

        Assert.Empty(f.Services.GetRequiredService<ExternalAppStore>().ListEnvironments(app.Id));
        Assert.Equal(before, f.Builds.Runs.Count);
    }

    [Fact]
    public async Task What_is_not_there_or_not_built_is_not_run()
    {
        var (_, client) = await Caller();
        var (_, stranger) = await Caller();
        var good = new { revision = Revision, port = 8080 };
        await Expect(HttpStatusCode.UnprocessableEntity, "external.invalid", await client.PutAsJsonAsync(Route + "live", new { revision = new string('b', 64), port = 8080 }));
        await Expect(HttpStatusCode.UnprocessableEntity, "external.invalid", await client.PutAsJsonAsync(Route + "staging", good));
        foreach (var tail in new[] { "0", "2001", "-1", "x" })
            await Expect(HttpStatusCode.UnprocessableEntity, "external.invalid", await client.GetAsync(Route + "live/logs?tail=" + tail));
        await Expect(HttpStatusCode.UnprocessableEntity, "external.invalid", await client.DeleteAsync(Route + "live?data=yes"));

        (await client.PutAsJsonAsync("/api/external/apps/mine", new { name = "Mine", owner = "kim" })).EnsureSuccessStatusCode();
        const string mine = "/api/external/apps/mine/environments/live";
        await Expect(HttpStatusCode.NotFound, "external.not_found", await stranger.PutAsJsonAsync(mine, good));
        await Expect(HttpStatusCode.NotFound, "external.not_found", await stranger.PostAsync(mine + "/stop", null));
        await Expect(HttpStatusCode.NotFound, "external.not_found", await stranger.DeleteAsync(mine + "?data=true"));
        await Expect(HttpStatusCode.NotFound, "external.not_found", await stranger.GetAsync(mine + "/logs"));
    }

    [Fact]
    public async Task Nothing_is_run_on_a_host_that_failed_the_probe()
    {
        var (app, client) = await Caller();
        var local = f.Services.GetRequiredService<TargetService>().Resolve(null);
        var probe = f.Services.GetRequiredService<ExternalAppProbe>();
        var good = f.Docker.Answers["version"];
        f.Docker.Answers["version"] = new(false, "no");
        try
        {
            await probe.Check(local, refresh: true);
            await Expect(HttpStatusCode.ServiceUnavailable, "external.not_ready", await client.PutAsJsonAsync(Route + "live", new { revision = Revision, port = 8080 }));
            await Expect(HttpStatusCode.ServiceUnavailable, "external.not_ready", await client.PostAsync(Route + "live/start", null));
            Assert.Empty(f.Services.GetRequiredService<ExternalAppStore>().ListEnvironments(app.Id));
        }
        finally
        {
            f.Docker.Answers["version"] = good;
            await probe.Check(local, refresh: true);
        }
    }
}
