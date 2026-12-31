using System.Text.Json;
using AspireUI.Server.Models;
using AspireUI.Server.Services;
using AspireUI.Server.Services.ExternalApps;
using Bench = ExternalAppServiceTests.Bench;

// It stops and removes things while nobody looks, so most of this is about what it leaves alone. The host is a fake:
// that docker understands the questions is for the tests with docker at the end.
public class ExternalAppSweepTests
{
    private static string Revision(char c) => new(c, 64);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static ExternalAppSweep Sweep(Bench bench, Clock? clock = null, bool ready = true, Func<string?, DeployTarget?>? targets = null, ExternalDocker? docker = null,
        TimeSpan? every = null, Func<Task<ExternalProbeResult>>? probe = null) =>
        new(bench.Store, bench.Service, targets ?? (_ => Bench.Target), docker ?? bench.Docker, _ => probe?.Invoke() ?? Task.FromResult(new ExternalProbeResult(ready, ready ? null : "no")),
            "axtest-probe-", clock ?? new Clock(), bench.Log.Enqueue, every);

    private static async Task Until(Func<bool> what)
    {
        for (var i = 0; i < 1000 && !what(); i++) await Task.Delay(20);
        Assert.True(what());
    }

    private static void Sql(Bench bench, string sql)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(bench.Root, "t.db")}");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string Project(ExternalApp app, string environment = "live") => $"axtest-{app.Id[..12]}-{environment}";

    private static string Line(string name, string project, string service, string state, string status, string appId, string created = "2026-01-01 10:00:00 +0100 CET", string image = "gateway") =>
        JsonSerializer.Serialize(new[] { name, project, service, state, status, created, appId, image });

    /// <summary>What "ps" says about both containers of an environment.</summary>
    private static string Both(ExternalApp app, string environment = "live", string state = "running", string status = "Up 5 minutes", string created = "2026-01-01 10:00:00 +0100 CET",
        string? image = null) =>
        string.Join('\n', new[] { "app", "gateway" }.Select(s => Line($"{Project(app, environment)}-{s}-1", Project(app, environment), s, state, status, app.Id, created,
            s == "app" ? image ?? Image(app, 'a') : "gateway")));

    private static string Image(ExternalApp app, char revision) => $"axtest-{app.Id[..12]}:{Revision(revision)}";

    private const string LookLine = "ps --all --no-trunc --filter label=aspireui.external --format", OneLine = "ps --all --no-trunc --filter label=aspireui.external=";
    private static void Ps(Bench bench, params string[] lines)
    {
        foreach (var one in new[] { LookLine, OneLine }) bench.Answers.TryRemove(one, out _);
        bench.Answers["ps "] = new(true, string.Join('\n', lines));
    }
    /// <summary>What a look at the host says, and what the question for one project says right before a start.</summary>
    private static void PsThen(Bench bench, string look, DeployResult before)
    {
        bench.Answers.TryRemove("ps ", out _);
        bench.Answers[LookLine] = new(true, look);
        bench.Answers[OneLine] = before;
    }

    private static void Size(Bench bench, ExternalApp app, DeployResult result, string environment = "live") =>
        bench.Answers[$"run --rm --name {Project(app, environment)}-size"] = result;

    private static ExternalEnvironment Row(Bench bench, ExternalApp app, string environment = "live") => bench.Store.GetEnvironment(app.Id, environment)!;

    private static ExternalEnvironment Saved(Bench bench, ExternalApp app, string environment = "live", string state = "running", bool wanted = true,
        string? checkedAt = "then", string? reason = null, int? dataMb = null, int? overMb = null) =>
        bench.Store.SaveEnvironment(new(app.Id, environment, Revision('a'), state, reason, 20001, bench.Store.Keep(Revision('c'), "t"),
            ExternalAppComposeTests.Deploy() with { DataMb = dataMb }, wanted, checkedAt, OverMb: overMb));

    private static bool Destroys(string line) => line.StartsWith("rm ") || line.StartsWith("network rm") || line.StartsWith("volume rm") || line.StartsWith("image rm")
        || line.StartsWith("compose") && (line.Contains(" stop") || line.Contains(" down"));

    // ---- the state

    [Fact]
    public async Task One_look_updates_all_environments()
    {
        using var bench = new Bench();
        var apps = Enumerable.Range(0, 10).Select(i => bench.App($"app-{i}")).ToList();
        foreach (var app in apps) { Saved(bench, app); Saved(bench, app, "preview"); }
        // The first is gone, the second is started again and again, the third has one half only; the rest runs.
        Ps(bench, [.. apps.Select((app, i) => i switch
        {
            0 => "",
            1 => Both(app, state: "restarting", status: "Restarting (1) 5 seconds ago"),
            2 => Both(app).Split('\n')[1],
            3 => Both(app, state: "exited", status: "Exited (0) 3 minutes ago"),
            _ => Both(app),
        }), .. apps.Select(app => Both(app, "preview"))]);

        await Sweep(bench).Look();

        Assert.StartsWith("ps --all --no-trunc --filter label=aspireui.external --format ", Assert.Single(bench.Lines));
        Assert.Equal(["stopped", "unhealthy", "unhealthy", "stopped", .. Enumerable.Repeat("running", 6)], apps.Select(a => Row(bench, a).State));
        Assert.All(apps, a => Assert.Equal("running", Row(bench, a, "preview").State));
        Assert.Equal((null, "app keeps restarting."), (Row(bench, apps[1]).Reason, Row(bench, apps[1]).Seen));
        Assert.All(apps.Take(4), a => Assert.Equal((true, "then"), (Row(bench, a).Wanted, Row(bench, a).CheckedAt)));
        Assert.All(apps.Skip(4), a => Assert.NotEqual("then", Row(bench, a).CheckedAt));
    }

    [Fact]
    public async Task An_app_that_runs_and_does_not_answer_is_unhealthy_and_not_good()
    {
        using var bench = new Bench { Answering = _ => false };
        var (app, unchecked_) = (bench.App("one"), bench.App("two"));
        Saved(bench, app);
        Saved(bench, unchecked_, checkedAt: null);
        Ps(bench, Both(app), Both(unchecked_));
        var clock = new Clock();
        var sweep = Sweep(bench, clock);

        await sweep.Look();
        Assert.Equal(("unhealthy", "It does not answer.", "then"), Row(bench, app) is var row ? (row.State, row.Seen, row.CheckedAt) : default);

        // Better at the next look, and then asked once a minute only.
        var asked = 0;
        bench.Answering = _ => { asked++; return true; };
        await sweep.Look();
        Assert.Equal(("running", null, null), Row(bench, app) is var good ? (good.State, good.Reason, good.Seen) : default);
        Assert.NotEqual("then", Row(bench, app).CheckedAt);
        // Only a deploy or a start says of a version for the first time that it is good.
        Assert.Equal(("running", null), Row(bench, unchecked_) is var other ? (other.State, other.CheckedAt) : default);
        Assert.Equal(2, asked);
        await sweep.Look();
        Assert.Equal(2, asked);
        clock.Now += TimeSpan.FromSeconds(61);
        await sweep.Look();
        Assert.Equal(4, asked);
    }

    public static TheoryData<bool, string> NoAnswer => new()
    {
        { false, "Cannot connect to the Docker daemon at tcp://10.1.2.3:2376" },
        { false, "stopped" },
        { true, "not json" },
        { true, """["a","b"]""" },
        { true, """[1,2,3,4,5,6,7,8]""" },
        { true, """{"Names":"x"}""" },
    };

    [Theory]
    [MemberData(nameof(NoAnswer))]
    public async Task A_host_that_does_not_answer_is_not_a_host_without_containers(bool ok, string says)
    {
        using var bench = new Bench();
        var (app, failed, over, gone) = (bench.App("one"), bench.App("two"), bench.App("three"), bench.App("four"));
        Saved(bench, app);
        Saved(bench, app, "preview", "stopped", wanted: false);
        Saved(bench, failed, state: "failed", reason: "why");
        Saved(bench, over, state: "stopped", wanted: false, reason: "over", overMb: 1);
        Saved(bench, gone);
        bench.Store.DeleteApp(gone.Id);
        // A good line in front of a bad one does not make the answer a good one.
        bench.Answers["ps "] = new(ok, ok ? Both(gone) + "\n" + says : says);
        var clock = new Clock { Now = DateTimeOffset.UtcNow.AddHours(1) };
        var sweep = Sweep(bench, clock);

        for (var i = 0; i < 3; i++, clock.Now += TimeSpan.FromMinutes(10))
        {
            await sweep.Look(everywhere: true);
            await sweep.Measure();
            await sweep.TidyUp();
            await sweep.StartAgain();
        }

        Assert.All(bench.Lines, l => Assert.StartsWith("ps ", l));
        var row = Row(bench, app);
        Assert.Equal(("running", true, "then"), (row.State, row.Wanted, row.CheckedAt));
        Assert.Matches(@"\ANot asked since \d{4}-\d\d-\d\d \d\d:\d\d:\d\d UTC: the Docker host does not answer\.\z", row.Seen);
        Assert.StartsWith("Not asked since", Row(bench, app, "preview").Seen);
        Assert.Equal(("failed", "why"), Row(bench, failed) is var f ? (f.State, f.Reason) : default);
        Assert.Equal(("stopped", "over"), Row(bench, over) is var o ? (o.State, o.Reason) : default);
        Assert.Single(bench.Log);   // said once, not at every look
        Assert.DoesNotContain("10.1.2.3", row.Seen);

        Ps(bench, Both(app));
        await sweep.Look();
        Assert.Equal(("running", null), Row(bench, app) is var again ? (again.State, again.Seen) : default);
        Assert.Equal(("stopped", null), Row(bench, app, "preview") is var still ? (still.State, still.Seen) : default);
    }

    [Fact]
    public async Task A_token_without_a_host_changes_no_state()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        var sweep = Sweep(bench, targets: _ => null);

        await sweep.Look(everywhere: true);
        await sweep.StartAgain();

        Assert.Empty(bench.Runs);
        Assert.Equal(("running", "then"), Row(bench, app) is var row ? (row.State, row.CheckedAt) : default);
        Assert.Matches(@"\ANot asked since .* UTC: AspireUI does not know its Docker host any more\.\z", Row(bench, app).Seen);
    }

    // A deploy says itself what becomes of it, and the reason of a failure is what its author needs, also when the version
    // before it runs and the state says so.
    [Fact]
    public async Task What_a_deploy_said_is_not_written_over()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app, state: "deploying", checkedAt: null);
        Saved(bench, app, "preview", "failed", reason: "It did not answer.");
        Ps(bench, Both(app), Both(app, "preview"));
        var sweep = Sweep(bench);
        for (var i = 0; i < 2; i++)
        {
            await sweep.Look();
            Assert.Equal("deploying", Row(bench, app).State);
            Assert.Equal(("running", "It did not answer."), Row(bench, app, "preview") is var row ? (row.State, row.Reason) : default);
            Assert.NotEqual("then", Row(bench, app, "preview").CheckedAt);
        }

        // What happened after the question was asked counts more than the answer.
        var other = bench.App("other");
        Saved(bench, other);
        bench.Before = (argv, _) => { if (argv[0] == "ps") bench.Store.SetState(other.Id, "live", "running", null, "later"); };
        Ps(bench);
        await Sweep(bench).Look();
        Assert.Equal(("running", "later"), Row(bench, other) is var raced ? (raced.State, raced.CheckedAt) : default);
    }

    [Theory]
    [InlineData("exited", "Exited (1) 1 minute ago", true)]
    [InlineData("restarting", "Restarting (1) 5 seconds ago", true)]
    [InlineData("paused", "Up 5 minutes (Paused)", true)]
    [InlineData("running", "Up 5 minutes", false)]   // and does not answer
    public async Task What_failed_and_is_not_well_stays_failed(string state, string status, bool answers)
    {
        using var bench = new Bench { Answering = _ => answers };
        var app = bench.App();
        Saved(bench, app, state: "failed", reason: "why");
        Ps(bench, Both(app, state: state, status: status));
        await Sweep(bench).Look();
        Assert.Equal(("failed", "why", "then"), Row(bench, app) is var row ? (row.State, row.Reason, row.CheckedAt) : default);
        // And what was found stands beside it.
        Assert.Equal(state switch { "exited" => "It does not run on the Docker host.", "restarting" => "app keeps restarting.", "paused" => "app is paused on the Docker host.", _ => "It does not answer." },
            Row(bench, app).Seen);
        bench.Answers["ps "] = new(false, "no");
        await Sweep(bench).Look();
        Assert.Equal(("failed", "why"), Row(bench, app) is var silent ? (silent.State, silent.Reason) : default);
        Assert.StartsWith("Not asked since ", Row(bench, app).Seen);
    }

    [Fact]
    public async Task A_version_that_was_brought_back_runs_and_the_reason_of_the_failed_deploy_stays_until_the_next_one()
    {
        using var bench = new Bench();
        var app = bench.App(revisions: "abc");
        await bench.Deployed(app, 'a');
        bench.Answering = revision => revision != Revision('b');
        var failed = await bench.Deployed(app, 'b');
        Assert.Equal("failed", failed.State);
        await Task.Delay(100);   // the deploy lets go
        Ps(bench, Both(app));
        await Sweep(bench).Look();
        Assert.Equal(("running", failed.Reason, Revision('a')), Row(bench, app) is var row ? (row.State, row.Reason, row.Revision) : default);
        Assert.Equal(("running", null, Revision('c')), await bench.Deployed(app, 'c') is var next ? (next.State, next.Reason, next.Revision) : default);
    }

    [Fact]
    public async Task What_the_last_deploy_said_stays_whatever_the_looks_find()
    {
        using var bench = new Bench();
        var app = bench.App();
        await bench.Deployed(app, 'a');
        bench.Answering = revision => revision != Revision('b');
        var said = (await bench.Deployed(app, 'b')).Reason;
        Assert.StartsWith("It did not answer within", said);
        await Task.Delay(100);
        var clock = new Clock();
        var sweep = Sweep(bench, clock);
        async Task Look(string state, string? seen)
        {
            clock.Now += TimeSpan.FromMinutes(2);   // so that the app is asked too
            await sweep.Look();
            Assert.Equal((state, said, seen, Revision('a')), Row(bench, app) is var row ? (row.State, row.Reason, row.Seen, row.Revision) : default);
        }
        Ps(bench, Both(app));
        await Look("running", null);
        bench.Answering = _ => false;
        await Look("unhealthy", "It does not answer.");
        bench.Answering = _ => true;
        await Look("running", null);
        Ps(bench);
        await Look("stopped", "It does not run on the Docker host.");
        Ps(bench, Both(app, state: "paused", status: "Up 5 minutes (Paused)"));
        await Look("unhealthy", "app is paused on the Docker host.");
        bench.Answers["ps "] = new(false, "no");
        await sweep.Look();
        Assert.Equal(("unhealthy", said), Row(bench, app) is var silent ? (silent.State, silent.Reason) : default);
        Assert.StartsWith("Not asked since ", Row(bench, app).Seen);
        Ps(bench, Both(app));
        await Look("running", null);

        bench.Service.Stop(app, "live");
        Assert.Equal(("stopped", null, null), Row(bench, app) is var row ? (row.State, row.Reason, row.Seen) : default);
    }

    // Who started it again did so with Docker itself, and then nobody has stopped it.
    [Fact]
    public async Task Why_an_app_was_stopped_is_not_said_of_one_that_runs()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        bench.Service.Stop(app, "live", "Somebody stopped it.");
        Ps(bench);
        var sweep = Sweep(bench);
        await sweep.Look();
        Assert.Equal(("stopped", "Somebody stopped it."), Row(bench, app) is var row ? (row.State, row.Reason) : default);
        Ps(bench, Both(app));
        await sweep.Look();
        Assert.Equal(("running", null), Row(bench, app) is var runs ? (runs.State, runs.Reason) : default);
    }

    // ---- which version runs after a deploy that was cut off

    private const string CameUp = "AspireUI was restarted during the deployment, but the version came up and answers.";

    /// <summary>A answered, and AspireUI was restarted while B was deployed.</summary>
    private static async Task CutOff(Bench bench, ExternalApp app)
    {
        await bench.Deployed(app, 'a');
        await Task.Delay(100);
        var good = Row(bench, app);
        bench.Store.SaveEnvironment(good with { Spec = good.Spec with { Revision = Revision('b') }, State = "deploying", CheckedAt = null, Good = new(good.Spec, good.CheckedAt!) });
        bench.Service.Recover();
    }

    /// <summary>What runs when AspireUI looks, what the row says then, and which version a later start of AspireUI brings up.</summary>
    [Theory]
    [InlineData("b", true, "running", 'b', true, 'b')]
    [InlineData("b", false, "failed", 'b', false, 'a')]   // never answered
    [InlineData("a", true, "running", 'a', false, 'a')]
    [InlineData("other version", true, "running", null, false, 'b')]
    [InlineData("other app", true, "running", null, false, 'b')]
    [InlineData("an id", true, "running", null, false, 'b')]   // docker says that when the tag is of another image by now
    [InlineData("", true, "running", null, false, 'b')]
    public async Task After_a_deploy_that_was_cut_off_the_row_says_what_runs(string runs, bool answers, string state, char? version, bool cameUp, char later)
    {
        using var bench = new Bench();
        var app = bench.App();
        await CutOff(bench, app);
        Saved(bench, app, "preview");   // the same images, and nothing to do with it
        bench.Answering = _ => answers;
        var image = runs switch
        {
            "a" or "b" => Image(app, runs[0]), "other version" => Image(app, 'c'), "other app" => Image(app with { Id = ExternalAppStore.NewAppId() }, 'b'),
            "an id" => "sha256:" + Revision('e'), _ => "",
        };
        Ps(bench, Both(app, image: image), Both(app, "preview", image: Image(app, runs == "b" ? 'a' : 'b')));
        var clock = new Clock();
        var before = bench.Runs.Count;
        await Sweep(bench, clock).Look();
        Assert.Single(bench.Lines.Skip(before));   // still one question for all of them

        var row = Row(bench, app);
        Assert.Equal((state, cameUp ? CameUp : ExternalAppService.Restarted, version is { } v ? Revision(v) : ""), (row.State, row.Reason, row.Revision));
        Assert.Equal((cameUp, cameUp), (row.CheckedAt is not null, row.Good is null));
        Assert.Equal((Revision('b'), Revision('a')), (row.Spec.Revision, Row(bench, app, "preview").Revision));

        // AspireUI starts again, much later, and nothing runs any more.
        bench.Answering = _ => true;
        Ps(bench, Both(app, "preview"));
        var restarted = Sweep(bench, clock);
        await restarted.Look();
        var ups = bench.Up.Count;
        await restarted.StartAgain();
        Assert.Contains(Image(app, later), Assert.Single(bench.Up.Skip(ups)));
        row = Row(bench, app);
        Assert.Equal(("running", Revision(later), Revision(later)), (row.State, row.Revision, row.Spec.Revision));
        Assert.Equal(later == 'a', row.Reason is not null);   // that it went back
    }

    [Fact]
    public async Task A_first_deploy_that_was_cut_off_and_came_up_is_good()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app, state: "deploying", checkedAt: null);
        bench.Service.Recover();
        Ps(bench, Both(app));
        await Sweep(bench).Look();
        var row = Row(bench, app);
        Assert.Equal(("running", CameUp, Revision('a')), (row.State, row.Reason, row.Revision));
        Assert.NotNull(row.CheckedAt);
    }

    // The new one failed, the one before was being started again, and then AspireUI ended: the containers may be of either.
    [Fact]
    public async Task A_way_back_that_was_cut_off_claims_no_version_it_does_not_see()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app, state: "deploying");
        bench.Service.Recover();
        Ps(bench, Both(app, image: Image(app, 'b')));
        await Sweep(bench).Look();
        Assert.Equal(("running", ExternalAppService.Restarted, ""), Row(bench, app) is var row ? (row.State, row.Reason, row.Revision) : default);
        Ps(bench, Both(app));
        await Sweep(bench).Look();
        Assert.Equal(("running", ExternalAppService.Restarted, Revision('a')), Row(bench, app) is var again ? (again.State, again.Reason, again.Revision) : default);
    }

    // A stop that somebody asked for is nothing Docker says, and the one that waits for its app is not asked for it.
    [Fact]
    public async Task What_a_look_saw_is_not_written_while_something_is_done_with_the_environment()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app, wanted: false);
        Saved(bench, app, "preview", wanted: false);
        var during = new List<string>();
        void Look(string environment)
        {
            var row = Row(bench, app, environment);
            bench.Service.Saw(row, row with { State = "unhealthy", Seen = "seen" });
            during.Add($"{environment} {Row(bench, app, environment).State}");
        }
        bench.Before = (argv, _) => { if (argv.Contains("stop")) Look("live"); };
        bench.Service.Stop(app, "live");
        Assert.Equal(["live running"], during);
        Saved(bench, app, wanted: false);
        // The whole app goes, one environment after the other: nothing is done with the second one yet.
        bench.Before = (argv, _) => { if (argv.Contains("down") && argv.Contains(Project(app, "preview"))) Look("live"); };
        bench.Service.Remove(app, null, data: false);
        Assert.Equal(["live running", "live running"], during);
    }

    [Fact]
    public async Task A_container_of_another_app_under_the_same_name_says_nothing_about_this_one()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        Ps(bench, Both(app).Replace(app.Id, app.Id[..12] + new string('0', 20)));
        await Sweep(bench).Look();
        Assert.Equal("stopped", Row(bench, app).State);
    }

    [Fact]
    public async Task A_stopped_app_that_should_run_says_so_again_when_the_host_is_back()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        Ps(bench);
        var sweep = Sweep(bench);
        await sweep.Look();
        const string notRunning = "It does not run on the Docker host.";
        Assert.Equal(("stopped", notRunning), Row(bench, app) is var row ? (row.State, row.Seen) : default);
        bench.Answers["ps "] = new(false, "no");
        await sweep.Look();
        Assert.StartsWith("Not asked since ", Row(bench, app).Seen);
        Ps(bench);
        await sweep.Look();
        Assert.Equal(("stopped", notRunning), Row(bench, app) is var again ? (again.State, again.Seen) : default);
    }

    // ---- the data limit

    // A new container starts a new count, and what is written about the old one is no longer true of it.
    [Fact]
    public async Task Failed_measurements_of_an_environment_that_was_removed_do_not_count_for_the_next_one()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        Ps(bench, Both(app));
        Size(bench, app, new(false, "no"));
        var clock = new Clock();
        var sweep = Sweep(bench, clock);
        async Task Turn() { clock.Now += TimeSpan.FromMinutes(5); await sweep.Look(); await sweep.Measure(); }
        for (var i = 0; i < 3; i++) await Turn();
        Assert.NotNull(Row(bench, app).Note);
        Assert.Single(bench.Log);

        bench.Service.Remove(app, "live", data: true);
        await bench.Deployed(app, 'a');
        await Task.Delay(100);
        Ps(bench, Both(app, created: "2026-02-02 10:00:00 +0100 CET"));
        for (var i = 0; i < 2; i++) await Turn();
        Assert.Null(Row(bench, app).Note);
        await Turn();
        Assert.Equal($"Its data could not be measured since {clock.Now.AddMinutes(-10).UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC.", Row(bench, app).Note);
        Assert.Equal(2, bench.Log.Count);
    }

    [Theory]
    [InlineData(null, 10)]   // the token's
    [InlineData(4, 4)]
    [InlineData(4000, 10)]   // stored before a deploy was held to the token
    public async Task An_app_over_its_data_limit_is_stopped(int? dataMb, int limit)
    {
        using var bench = new Bench(new(DataMb: 10));
        var app = bench.App(revisions: "ab");
        Saved(bench, app, dataMb: dataMb);
        Ps(bench, Both(app));
        var sweep = Sweep(bench);
        await sweep.Look();
        Size(bench, app, new(true, $"{limit * 1024}\t/data"));
        await sweep.Measure();
        Assert.DoesNotContain(bench.Lines, l => l.Contains(" stop"));   // the limit itself is allowed
        Assert.Equal(limit * 1024, Row(bench, app).UsedKb);

        Size(bench, app, new(true, $"{limit * 1024 + 1}\t/data"));
        var before = bench.Runs.Count;
        await sweep.Measure();

        var p = Project(app);
        Assert.Equal([$"rm --force {p}-size",
            $"run --rm --name {p}-size --label aspireui.external={app.Id} --network none --read-only --cap-drop ALL --cap-add DAC_READ_SEARCH "
                + $"--security-opt no-new-privileges --memory 64m --volumes-from {p}-app-1:ro {HostCapabilities.ProbeImage} sh -c {bench.Runs.First(r => r.Contains(p + "-size") && r[0] == "run")[^1]}",
            $"compose {p} stop --timeout 5"], bench.Lines.Skip(before));
        var reason = $"The app keeps more than {limit} MB in /data.";
        void IsStopped() => Assert.Equal(("stopped", reason, false, limit), Row(bench, app) is var row ? (row.State, row.Reason, row.Wanted, row.OverMb) : default);
        IsStopped();
        Assert.Equal(limit * 1024 + 1, Row(bench, app).UsedKb);

        void Refused(Action what)
        {
            var refused = Assert.Throws<ExternalAppRefused>(what);
            Assert.Equal((409, "external.data_limit", reason), (refused.Status, refused.Code, refused.Message));
        }
        void Deploy(char revision, int? mb) => bench.Service.DeployAsync(bench.Store.FindToken(bench.Token.Id)!, app, "live",
            ExternalAppComposeTests.Deploy() with { Revision = Revision(revision), DataMb = mb }, default).GetAwaiter().GetResult();
        Refused(() => bench.Service.Start(app, "live"));
        // Neither another version nor the same limit again is a way around it, nor a stop by hand, a look or a restart.
        Refused(() => Deploy('a', dataMb is 4000 ? null : dataMb));
        Refused(() => Deploy('b', limit));
        bench.Service.Stop(app, "live");
        IsStopped();
        Ps(bench, Both(app, state: "exited", status: "Exited (143) 1 minute ago"));
        var restarted = Sweep(bench);
        await restarted.Look();
        await restarted.StartAgain();
        IsStopped();
        Assert.Empty(bench.Up);
        // Nor a removal that keeps the data.
        bench.Service.Remove(app, "live", data: false);
        Refused(() => Deploy('b', limit));

        bench.Store.SaveToken(bench.Token with { Limits = new(DataMb: limit + 1) });
        Deploy('b', limit + 1);
        Assert.Equal(("running", null, (int?)null), (await bench.Settled(app)) is var row ? (row.State, row.Reason, row.OverMb) : default);
    }

    [Fact]
    public async Task A_higher_limit_or_no_data_opens_the_way_again()
    {
        using var bench = new Bench(new(DataMb: 10));
        var app = bench.App();
        Saved(bench, app, state: "stopped", wanted: false, dataMb: 4, overMb: 4);
        Saved(bench, app, "preview", "stopped", wanted: false, dataMb: 4, overMb: 4);
        ExternalDeploy deploy = ExternalAppComposeTests.Deploy();

        await bench.Service.DeployAsync(bench.Token, app, "live", deploy with { DataMb = 5 }, default);
        Assert.Equal(("stopped", (int?)null), Row(bench, app) is var row ? (row.State, row.OverMb) : default);   // as after any stop: the same version waits for a start
        await Bench.Once(() => { bench.Service.Start(app, "live"); return Task.FromResult(0); });
        Assert.Equal("running", (await bench.Settled(app)).State);

        bench.Service.Remove(app, "preview", data: true);
        await bench.Service.DeployAsync(bench.Token, app, "preview", deploy with { DataMb = 4 }, default);
        Assert.Equal("running", (await bench.Settled(app, "preview")).State);
    }

    [Fact]
    public async Task A_deploy_may_not_ask_for_more_data_than_the_token_allows()
    {
        using var bench = new Bench(new(DataMb: 10));
        var app = bench.App();
        ExternalDeploy deploy = ExternalAppComposeTests.Deploy();
        var refused = await Assert.ThrowsAsync<ExternalAppRefused>(() => bench.Service.DeployAsync(bench.Token, app, "live", deploy with { DataMb = 11 }, default));
        Assert.Equal((422, "external.invalid"), (refused.Status, refused.Code));
        Assert.Empty(bench.Runs);
        await bench.Service.DeployAsync(bench.Token, app, "live", deploy with { DataMb = 10 }, default);
        await bench.Settled(app);
    }

    [Theory]
    [InlineData(false, "stopped")]
    [InlineData(false, "99999999\t/data")]   // docker itself says that it failed
    [InlineData(true, "")]
    [InlineData(true, "99999999")]
    [InlineData(true, "du: warning\n99999999\t/data")]
    [InlineData(true, "99999999999999999999999\t/data")]
    [InlineData(true, "-1\t/data")]
    [InlineData(true, "1\t/data\npartial")]   // at least that much, which says nothing
    [InlineData(true, "1024\t/data\npartial")]   // the limit itself
    [InlineData(true, "partial")]
    [InlineData(true, "partial\n99999999\t/data")]
    [InlineData(true, "99999999\t/data partial")]
    [InlineData(true, "99999999\t/data\npartial\npartial")]
    [InlineData(true, "99999999\t/data\n99999999\t/data")]
    [InlineData(true, "99999999\t/data\n99999999\t/data\npartial")]
    [InlineData(true, "99999999\t/data\nsomething")]
    public async Task A_measurement_that_failed_stops_nothing(bool ok, string says)
    {
        using var bench = new Bench(new(DataMb: 1));
        var app = bench.App();
        Saved(bench, app);
        Ps(bench, Both(app));
        Size(bench, app, new(ok, says));
        var clock = new Clock();
        var sweep = Sweep(bench, clock);
        await sweep.Look();

        void NotStopped()
        {
            Assert.DoesNotContain(bench.Lines, l => l.Contains(" stop"));
            Assert.Equal(("running", null, true, null), Row(bench, app) is var row ? (row.State, row.Reason, row.Wanted, row.OverMb) : default);
        }
        // Twice can happen. Three times in a row is something to know.
        for (var round = 1; round < 3; round++)
        {
            for (var i = 0; i < 2; i++) await sweep.Measure();
            NotStopped();
            Assert.Null(Row(bench, app).Note);
            Assert.Equal(round - 1, bench.Log.Count);
            var since = clock.Now;
            for (var i = 0; i < 3; i++) { clock.Now += TimeSpan.FromMinutes(5); await sweep.Measure(); await sweep.Look(); }
            NotStopped();
            Assert.Equal($"Its data could not be measured since {since.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC.", Row(bench, app).Note);
            Assert.Equal(round, bench.Log.Count);
            Assert.Contains("app-1 live", bench.Log.Last());

            // Until it can be measured again.
            Size(bench, app, new(true, "1024\t/data"));
            await sweep.Measure();
            NotStopped();
            Assert.Null(Row(bench, app).Note);
            Size(bench, app, new(ok, says));
        }
    }

    // Docker answered: it is what the app keeps that made the count run out of time or memory.
    [Theory]
    [InlineData("unfinished")]
    [InlineData("7\t/data\nunfinished")]
    public async Task An_app_whose_data_cannot_be_counted_is_stopped_after_the_third_time(string says)
    {
        const string reason = "Its /data holds too many files to be measured.";
        using var bench = new Bench(new(DataMb: 10));
        var app = bench.App();
        Saved(bench, app, dataMb: 5);
        Ps(bench, Both(app));
        var sweep = Sweep(bench);
        await sweep.Look();
        void Runs() { Assert.DoesNotContain(bench.Lines, l => l.Contains(" stop")); Assert.Equal(("running", true, null), Row(bench, app) is var row ? (row.State, row.Wanted, row.OverMb) : default); }

        Size(bench, app, new(true, says));
        for (var i = 0; i < 2; i++) await sweep.Measure();
        Runs();
        Size(bench, app, new(true, "1\t/data"));   // in a row
        await sweep.Measure();
        Size(bench, app, new(true, says));
        for (var i = 0; i < 2; i++) await sweep.Measure();
        Size(bench, app, new(false, "Cannot connect to the Docker daemon"));   // says nothing about the app
        for (var i = 0; i < 5; i++) await sweep.Measure();
        Runs();
        Size(bench, app, new(true, says));
        await sweep.Measure();

        void IsStopped() => Assert.Equal(("stopped", reason, false, 5), Row(bench, app) is var row ? (row.State, row.Reason, row.Wanted, row.OverMb) : default);
        IsStopped();
        Assert.Contains(bench.Log, l => l.Contains("app-1 live") && l.Contains(reason));
        // As after the data limit: neither a start nor the same limit nor a removal that keeps the data is a way around it.
        Ps(bench, Both(app, state: "exited", status: "Exited (143) 1 minute ago"));
        await Sweep(bench).Look();
        bench.Service.Stop(app, "live");
        IsStopped();
        void Refused(Action what) => Assert.Equal((409, "external.data_limit", reason), Assert.Throws<ExternalAppRefused>(what) is var no ? (no.Status, no.Code, no.Message) : default);
        void Deploy(int mb) => bench.Service.DeployAsync(bench.Token, app, "live", ExternalAppComposeTests.Deploy() with { Revision = Revision('b'), DataMb = mb }, default).GetAwaiter().GetResult();
        Refused(() => bench.Service.Start(app, "live"));
        Refused(() => Deploy(5));
        bench.Service.Remove(app, "live", data: false);
        Refused(() => Deploy(5));
        Deploy(6);
        Assert.Equal(("running", null, null), (await bench.Settled(app)) is var again ? (again.State, again.Reason, again.OverMb) : default);
    }

    [Fact]
    public async Task A_deploy_in_between_does_not_begin_the_count_anew()
    {
        using var bench = new Bench(new(DataMb: 10));
        var app = bench.App();
        Saved(bench, app);
        Size(bench, app, new(true, "unfinished"));
        var sweep = Sweep(bench);
        for (var round = 1; round <= 3; round++)
        {
            Assert.Equal("running", Row(bench, app).State);
            Ps(bench, Both(app, created: $"2026-01-0{round} 10:00:00 +0100 CET"));   // a container of its own each time
            await sweep.Look();
            await sweep.Measure();
        }
        Assert.Equal(("stopped", "Its /data holds too many files to be measured."), Row(bench, app) is var row ? (row.State, row.Reason) : default);
    }

    [Theory]
    [InlineData(true, "running")]
    [InlineData(false, "stopped")]   // the same data: a removal in between is no way around the count
    public async Task The_count_is_forgotten_with_the_data_and_only_with_it(bool data, string state)
    {
        using var bench = new Bench(new(DataMb: 10));
        var app = bench.App();
        Saved(bench, app);
        Size(bench, app, new(true, "unfinished"));
        Ps(bench, Both(app, created: "2026-01-01 10:00:00 +0100 CET"));
        var sweep = Sweep(bench);
        await sweep.Look();
        for (var i = 0; i < 2; i++) await sweep.Measure();

        bench.Service.Remove(app, "live", data);
        Saved(bench, app);
        Ps(bench, Both(app, created: "2026-01-02 10:00:00 +0100 CET"));
        await sweep.Look();
        await sweep.Measure();
        Assert.Equal(state, Row(bench, app).State);
    }

    [Fact]
    public async Task What_was_counted_in_an_unfinished_measurement_counts_when_it_is_over_the_limit()
    {
        using var bench = new Bench(new(DataMb: 1));
        var app = bench.App();
        Saved(bench, app);
        Ps(bench, Both(app));
        var sweep = Sweep(bench);
        await sweep.Look();
        Size(bench, app, new(true, "1025\t/data\nunfinished"));
        await sweep.Measure();
        Assert.Equal(("stopped", "The app keeps more than 1 MB in /data."), Row(bench, app) is var row ? (row.State, row.Reason) : default);
    }

    // The first try is a short one; who does not end in it is counted beside the others and not in front of them.
    [Fact]
    public async Task An_app_that_takes_long_to_measure_holds_no_other_up()
    {
        using var bench = new Bench();
        var (slow, other) = (bench.App("a-slow"), bench.App("b-other"));
        foreach (var app in new[] { slow, other }) Saved(bench, app);
        Ps(bench, Both(slow), Both(other));
        Size(bench, slow, new(true, "unfinished"));
        Size(bench, other, new(true, "1\t/data"));
        using var counting = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        bench.Before = (argv, _) =>
        {
            if (argv[0] != "run" || !argv.Contains(Project(slow) + "-size") || !argv[^1].Contains("KILL 120 ")) return;
            counting.Set();
            go.Wait(TimeSpan.FromSeconds(30));
        };
        using var sweep = Sweep(bench, every: Fast);
        await sweep.StartAsync(default);
        try
        {
            await Until(() => counting.IsSet);
            int Measured() => bench.Lines.Count(l => l.StartsWith($"run --rm --name {Project(other)}-size"));
            var before = Measured();
            await Until(() => Measured() >= before + 2);
            Assert.False(go.IsSet);
        }
        finally { go.Set(); await sweep.StopAsync(default); }
    }

    // Within five minutes an app can fill what is left.
    [Fact]
    public async Task On_a_host_with_little_space_the_data_is_measured_at_once()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        Ps(bench, Both(app));
        Size(bench, app, new(true, "1\t/data"));
        bench.Answers["run --rm --name axtest-space"] = new(true, ExternalAppBuildTests.FakeDocker.Disk(4000));
        using var sweep = Sweep(bench, every: Fast);
        await sweep.StartAsync(default);
        try { await Until(() => bench.Lines.Count(l => l.StartsWith($"run --rm --name {Project(app)}-size")) >= 4); }
        finally { await sweep.StopAsync(default); }
        Assert.InRange(bench.Lines.Count(l => l.StartsWith(LookLine)), 1, 80);   // every thirtieth would be after ninety
    }

    // Its gateway alone is not started beside an app nobody can name the version of.
    [Fact]
    public async Task An_app_of_an_unknown_version_is_made_anew_and_not_completed()
    {
        using var bench = new Bench();
        var app = bench.App();
        bench.Store.SaveEnvironment(Saved(bench, app) with { Revision = "" });
        Ps(bench, Both(app).Split('\n')[0], Both(app, state: "exited", status: "Exited (0) 1 hour ago").Split('\n')[1]);
        var sweep = Sweep(bench);
        await sweep.Look();
        await sweep.StartAgain();
        Assert.Contains(" --force-recreate ", Assert.Single(bench.Lines, l => l.Contains(" up ")));
    }

    // The dialog says that what runs there goes on, also when the host is added again.
    [Fact]
    public async Task What_only_lost_its_records_is_no_leftover()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        var gone = new ExternalAppService(bench.Store, bench.Builder, _ => null, bench.Docker, Path.Combine(bench.Root, "run"), _ => [], namePrefix: "axtest-", log: bench.Log.Enqueue);
        Assert.True(gone.DropRecords(app));
        Assert.Null(bench.Store.FindApp(app.Id));
        Ps(bench, Both(app));
        var sweep = Sweep(bench, new Clock { Now = DateTimeOffset.UtcNow.AddHours(1) });
        var before = bench.Runs.Count;
        await sweep.Look(everywhere: true);
        await sweep.TidyUp();
        Assert.DoesNotContain(bench.Lines.Skip(before), Destroys);
    }

    // Files that vanish while they are counted make it less, never more.
    [Fact]
    public async Task What_was_counted_is_enough_when_it_is_over_the_limit()
    {
        using var bench = new Bench(new(DataMb: 1));
        var app = bench.App();
        Saved(bench, app);
        Ps(bench, Both(app));
        var sweep = Sweep(bench);
        await sweep.Look();
        Size(bench, app, new(true, "7\t/data\npartial"));
        for (var i = 0; i < 3; i++) await sweep.Measure();
        Assert.NotNull(Row(bench, app).Note);

        Size(bench, app, new(true, "1025\t/data\npartial"));
        await sweep.Measure();

        Assert.Equal(("stopped", "The app keeps more than 1 MB in /data.", false, 1, null),
            Row(bench, app) is var row ? (row.State, row.Reason, row.Wanted, row.OverMb, row.Note) : default);
    }

    [Fact]
    public async Task A_deploy_does_not_make_the_note_go()
    {
        using var bench = new Bench();
        var app = bench.App();
        await bench.Deployed(app, 'a');
        bench.Store.SetNote(app.Id, "live", "The note.");
        bench.Store.SetUsed(app.Id, "live", 7);
        Assert.Equal(("The note.", 7), await bench.Deployed(app, 'b') is var row ? (row.Note, row.UsedKb) : default);
    }

    // Its new limit may be a higher one, and what was measured was under the old one.
    [Fact]
    public async Task A_measurement_does_not_end_a_deploy_and_does_not_count_for_what_came_after_it()
    {
        using var bench = new Bench(new(DataMb: 10));
        var app = bench.App();
        await bench.Deployed(app, 'a');
        Ps(bench, Both(app));
        var sweep = Sweep(bench);
        await sweep.Look();
        Size(bench, app, new(true, $"{20 * 1024}\t/data"));
        using var up = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        bench.Before = (argv, _) =>
        {
            if (argv.Contains("up")) { up.Set(); go.Wait(TimeSpan.FromSeconds(20)); }
            if (!argv[^1].Contains("du -sk /data") || up.IsSet) return;
            bench.Store.SaveToken(bench.Token with { Limits = new(DataMb: 30) });
            Bench.Once(() => bench.Service.DeployAsync(bench.Store.FindToken(bench.Token.Id)!, app, "live", ExternalAppComposeTests.Deploy() with { Revision = Revision('b') }, default)).GetAwaiter().GetResult();
            up.Wait(TimeSpan.FromSeconds(20));
        };
        await sweep.Measure();
        go.Set();
        Assert.Equal("running", (await bench.Settled(app)).State);
        await Task.Delay(100);
        await sweep.Measure();   // 20 of 30 now

        Assert.DoesNotContain(bench.Lines, l => l.Contains(" stop"));
        Assert.True(Row(bench, app).Wanted);
    }

    [Fact]
    public async Task A_stop_for_the_limit_that_did_not_work_is_tried_again()
    {
        using var bench = new Bench(new(DataMb: 1));
        var app = bench.App();
        Saved(bench, app);
        Ps(bench, Both(app));
        Size(bench, app, new(true, "2000\t/data"));
        bench.Answers["compose stop"] = new(false, "no");
        var sweep = Sweep(bench);
        await sweep.Look();
        await sweep.Measure();
        await sweep.Look();
        // Said as it is: it runs, and why it should not.
        Assert.Equal(("running", "The app keeps more than 1 MB in /data.", false), Row(bench, app) is var row ? (row.State, row.Reason, row.Wanted) : default);
        bench.Answers.TryRemove("compose stop", out _);
        await sweep.Measure();
        Assert.Equal("stopped", Row(bench, app).State);
    }

    // ---- after a start of the server

    [Fact]
    public async Task What_is_wanted_runs_again_one_after_the_other()
    {
        using var bench = new Bench();
        var apps = Enumerable.Range(0, 7).Select(i => bench.App($"app-{i}")).ToList();
        foreach (var app in apps.Take(3)) Saved(bench, app);
        Saved(bench, apps[3]);                                                              // runs already
        Saved(bench, apps[4], state: "stopped", wanted: false);
        Saved(bench, apps[5], state: "stopped", wanted: true, overMb: 1);                    // whatever the row says beside it
        Saved(bench, apps[6], state: "failed", reason: "It did not answer.");                // docker still has the version before
        Ps(bench, Both(apps[1], state: "exited", status: "Exited (137) 2 hours ago"), Both(apps[3]), Both(apps[6]));
        var (at, most) = (0, 0);
        bench.Before = (argv, _) =>
        {
            if (!argv.Contains("up")) return;
            most = Math.Max(most, Interlocked.Increment(ref at));
            Thread.Sleep(50);
            Interlocked.Decrement(ref at);
        };
        var sweep = Sweep(bench);

        await sweep.StartAgain();
        Assert.Empty(bench.Up);   // nobody has looked yet
        await sweep.Look();
        await sweep.StartAgain();

        Assert.Equal((3, 1), (bench.Up.Count, most));
        Assert.All(apps.Take(3), a => Assert.Equal("running", Row(bench, a).State));
        Assert.Equal(["stopped", "stopped", "running"], apps.Skip(4).Select(a => Row(bench, a).State));
        Assert.Equal("It did not answer.", Row(bench, apps[6]).Reason);
        // Once: what ends later was ended by somebody.
        Ps(bench);
        await sweep.Look();
        await sweep.StartAgain();
        Assert.Equal(3, bench.Up.Count);
        Assert.Equal("stopped", Row(bench, apps[0]).State);
    }

    [Fact]
    public async Task A_start_that_fails_is_tried_again_after_a_growing_pause()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        Ps(bench);
        bench.Answers["compose up"] = new(false, "no");
        var clock = new Clock();
        var sweep = Sweep(bench, clock);
        int Tries() => bench.Lines.Count(l => l.Contains(" up "));
        async Task Turn(double minutes) { clock.Now += TimeSpan.FromMinutes(minutes); await sweep.Look(); await sweep.StartAgain(); }

        await Turn(0);
        Assert.Equal(1, Tries());
        Assert.Equal(("failed", "It could not be started on the Docker host.", true, "then"), Row(bench, app) is var row ? (row.State, row.Reason, row.Wanted, row.CheckedAt) : default);
        foreach (var (minutes, tries) in new[] { (0.5, 1), (0.6, 2), (1.5, 2), (0.6, 3), (3.5, 3), (0.6, 4) })
        {
            await Turn(minutes);
            Assert.Equal(tries, Tries());
        }
        for (var i = 0; i < 10; i++) await Turn(61);   // never more than an hour
        Assert.Equal(14, Tries());

        // Somebody stops it, and that is the end of it.
        bench.Service.Stop(app, "live");
        await Turn(61);
        Assert.Equal(14, Tries());
        Assert.False(Row(bench, app).Wanted);
    }

    [Fact]
    public async Task On_a_host_that_failed_the_probe_nothing_is_started()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        Ps(bench);
        var sweep = Sweep(bench, ready: false);
        await sweep.Look();
        await sweep.StartAgain();
        Assert.Empty(bench.Up);
        Assert.True(Row(bench, app).Wanted);
    }

    // An application that sees its app stopped starts it, and that may be while the sweep waits for the probe.
    [Fact]
    public async Task An_app_somebody_started_during_the_probe_is_not_made_again()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        PsThen(bench, "", new(true, ""));   // so that the row alone has to tell
        var sweep = new ExternalAppSweep(bench.Store, bench.Service, _ => Bench.Target, bench.Docker, async _ =>
        {
            bench.Service.Start(app, "live");
            await bench.Settled(app);
            return new(true, null);
        }, "axtest-probe-", log: bench.Log.Enqueue);
        await sweep.Look();
        await sweep.StartAgain();

        Assert.Single(bench.Up);   // the caller's own
        Assert.Equal(("running", true), Row(bench, app) is var row ? (row.State, row.Wanted) : default);
    }

    [Fact]
    public async Task An_app_somebody_started_while_another_one_was_started_is_not_made_again()
    {
        using var bench = new Bench();
        var (first, second) = (bench.App("one"), bench.App("two"));
        Saved(bench, first);
        Saved(bench, second);
        Ps(bench);
        bench.Before = (argv, _) =>
        {
            if (!argv.Contains("up") || !argv.Contains(Project(first))) return;
            PsThen(bench, "", new(true, Both(second)));
            bench.Service.Start(second, "live");
            bench.Settled(second).GetAwaiter().GetResult();
        };
        var sweep = Sweep(bench);
        await sweep.Look();
        await sweep.StartAgain();

        Assert.Equal(2, bench.Up.Count);
        Assert.Equal(["running", "running"], new[] { first, second }.Select(a => Row(bench, a).State));
    }

    // Started past this server: nothing in the row tells, only docker does.
    [Fact]
    public async Task An_app_that_runs_by_now_is_not_made_again_and_its_state_says_so()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        PsThen(bench, "", new(true, Both(app)));
        var busy = 0;
        bench.Before = (argv, _) =>
        {
            if (!argv.Contains("label=aspireui.external=" + app.Id)) return;
            // Asked while nobody else can do anything with it.
            busy = Assert.Throws<ExternalAppRefused>(() => bench.Service.Start(app, "live")).Status;
        };
        var sweep = Sweep(bench);
        await sweep.Look();
        Assert.Equal("stopped", Row(bench, app).State);
        await sweep.StartAgain();

        Assert.StartsWith($"ps --all --no-trunc --filter label=aspireui.external={app.Id} --filter label=com.docker.compose.project={Project(app)} --format ", bench.Lines.Last());
        Assert.Equal(409, busy);
        Assert.Empty(bench.Up);
        Assert.Equal(("running", null), Row(bench, app) is var row ? (row.State, row.Reason) : default);
        Assert.NotEqual("then", Row(bench, app).CheckedAt);
        // And that was it: what ends later was ended by somebody.
        Ps(bench);
        await sweep.Look();
        await sweep.StartAgain();
        Assert.Empty(bench.Up);
    }

    [Theory]
    [MemberData(nameof(NoAnswer))]
    public async Task Without_an_answer_right_before_it_nothing_is_started(bool ok, string says)
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        PsThen(bench, "", new(ok, says));
        var clock = new Clock();
        var sweep = Sweep(bench, clock);
        int Asked() => bench.Lines.Count(l => l.Contains("label=aspireui.external=" + app.Id));
        async Task Turn(double minutes) { clock.Now += TimeSpan.FromMinutes(minutes); await sweep.Look(); await sweep.StartAgain(); }

        await Turn(0);
        var before = Row(bench, app);
        // After the same pauses as a start that failed.
        foreach (var (minutes, asked) in new[] { (0.5, 1), (0.6, 2), (1.5, 2), (0.6, 3) })
        {
            await Turn(minutes);
            Assert.Equal(asked, Asked());
        }

        Assert.Empty(bench.Up);
        Assert.Equal(("stopped", true, "then"), (before.State, before.Wanted, before.CheckedAt));
        Assert.Equal((before.State, before.Seen, before.Wanted, before.CheckedAt), Row(bench, app) is var row ? (row.State, row.Seen, row.Wanted, row.CheckedAt) : default);

        Ps(bench);
        await Turn(61);
        Assert.Single(bench.Up);
    }

    [Fact]
    public async Task A_later_try_does_not_make_an_app_again_that_came_up_meanwhile()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        Ps(bench);
        bench.Answers["compose up"] = new(false, "no");
        var clock = new Clock();
        var sweep = Sweep(bench, clock);
        int Tries() => bench.Lines.Count(l => l.Contains(" up "));
        for (var i = 1; i < 3; i++, clock.Now += TimeSpan.FromMinutes(61))
        {
            await sweep.Look();
            await sweep.StartAgain();
            Assert.Equal(i, Tries());
        }

        PsThen(bench, "", new(true, Both(app)));
        await sweep.Look();
        await sweep.StartAgain();
        Assert.Equal(2, Tries());
        // It runs, and what failed before is still there to be read.
        Assert.Equal(("running", "It could not be started on the Docker host."), Row(bench, app) is var row ? (row.State, row.Reason) : default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // the first start fails too, the second one works
    public async Task A_deploy_that_was_cut_off_goes_back_to_the_version_that_answered(bool works)
    {
        using var bench = new Bench();
        var app = bench.App();
        await bench.Deployed(app, 'a', env: new() { ["V"] = "of-a" });
        await Task.Delay(100);
        var good = Row(bench, app);
        bench.Store.SaveEnvironment(good with { Spec = good.Spec with { Revision = Revision('b') }, State = "deploying", CheckedAt = null, Good = new(good.Spec, good.CheckedAt!) });
        var service = bench.New();
        service.Recover();
        Ps(bench, Both(app, image: Image(app, 'b')).Split('\n')[0]);   // the new version, that nobody has seen answer
        if (!works) bench.Answers["compose up"] = new(false, "no");
        var clock = new Clock();
        var sweep = new ExternalAppSweep(bench.Store, service, _ => Bench.Target, bench.Docker, _ => Task.FromResult(new ExternalProbeResult(true, null)), "axtest-probe-", clock, bench.Log.Enqueue);
        await sweep.Look();
        await sweep.StartAgain();

        const string back = "A restart of AspireUI cut the deployment off. The version before it was started again. Deploy again for the new one.";
        if (!works)
        {
            Assert.Equal(("failed", "It could not be started on the Docker host.\n" + back, Revision('a')), Row(bench, app) is var no ? (no.State, no.Reason, no.Spec.Revision) : default);
            bench.Answers.TryRemove("compose up", out _);
            clock.Now += TimeSpan.FromMinutes(2);
            await sweep.Look();
            await sweep.StartAgain();
        }
        void IsBack() => Assert.Equal(("running", back, Revision('a'), Revision('a'), null), Row(bench, app) is var row ? (row.State, row.Reason, row.Revision, row.Spec.Revision, row.Good) : default);
        IsBack();
        Assert.Equal(2, bench.Up.Count);
        Assert.Contains("\"V\": \"of-a\"", bench.Up.Last());
        Assert.Contains(Revision('a'), bench.Up.Last());
        Assert.All(bench.Lines.Where(l => l.Contains(" up ")), l => Assert.Contains("--force-recreate", l));
        Ps(bench, Both(app));
        await sweep.Look();
        IsBack();   // also after a look
    }

    [Fact]
    public async Task A_first_deploy_that_was_cut_off_is_started_as_it_is()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app, state: "deploying", checkedAt: null);
        bench.Service.Recover();
        Ps(bench);
        var sweep = Sweep(bench);
        await sweep.Look();
        await sweep.StartAgain();
        Assert.Equal(("running", null, Revision('a')), Row(bench, app) is var row ? (row.State, row.Reason, row.Revision) : default);
        Assert.Single(bench.Up);
    }

    [Fact]
    public async Task An_app_that_answered_while_docker_was_asked_is_not_made_again()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        PsThen(bench, "", new(true, ""));
        var clock = new Clock();
        bench.Before = (argv, _) =>
        {
            if (argv[0] != "ps" || !argv.Contains("label=aspireui.external")) return;
            clock.Now += TimeSpan.FromSeconds(5);
            bench.Store.SetState(app.Id, "live", "running", null, clock.Now.UtcDateTime.ToString("O"));
            clock.Now += TimeSpan.FromSeconds(5);
        };
        var sweep = Sweep(bench, clock);
        await sweep.Look();
        await sweep.StartAgain();
        Assert.Empty(bench.Up);
    }

    // Paused is what somebody chose, and what docker restarts is docker's to start.
    [Theory]
    [InlineData("paused", "Up 5 minutes (Paused)", "app is paused on the Docker host.", false)]
    [InlineData("paused", "Up 5 minutes (Paused)", "app is paused on the Docker host.", true)]
    [InlineData("restarting", "Restarting (1) 5 seconds ago", "app keeps restarting.", false)]
    public async Task What_somebody_may_have_chosen_is_not_made_anew(string state, string status, string reason, bool sinceTheLook)
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        var parts = Both(app, state: state, status: status);
        if (sinceTheLook) PsThen(bench, "", new(true, parts)); else Ps(bench, parts.Split('\n')[0]);   // the gateway is not even there
        var sweep = Sweep(bench);
        await sweep.Look();
        await sweep.StartAgain();
        Assert.Equal(("unhealthy", reason, true), Row(bench, app) is var row ? (row.State, row.Seen, row.Wanted) : default);
        Assert.Contains($"its app is {state}", Assert.Single(bench.Log));
        // Whoever ends it now has chosen that too.
        Ps(bench);
        await sweep.Look();
        await sweep.StartAgain();
        Assert.DoesNotContain(bench.Lines, l => l.StartsWith("compose"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_app_that_runs_goes_on_when_only_its_gateway_is_started(bool answers)
    {
        using var bench = new Bench { Answering = _ => answers };
        var app = bench.App();
        Saved(bench, app);
        Ps(bench, Both(app).Split('\n')[0], Both(app, state: "exited", status: "Exited (0) 1 hour ago").Split('\n')[1]);
        var sweep = Sweep(bench);
        await sweep.Look();
        await sweep.StartAgain();
        Assert.Equal($"compose {Project(app)} up --detach --no-recreate --no-build --quiet-pull", Assert.Single(bench.Lines, l => l.Contains(" up ")));
        Assert.DoesNotContain(bench.Lines, l => l.Contains(" stop"));
        Assert.Equal(answers ? "running" : "failed", Row(bench, app).State);
    }

    // The second guard, in the service itself, whatever the one who asks believes.
    [Fact]
    public async Task What_answered_after_the_look_is_not_started_again()
    {
        using var bench = new Bench();
        var app = bench.App();
        var look = DateTimeOffset.UtcNow.AddMinutes(-1);
        await bench.Deployed(app, 'a');
        Task? Again(DateTimeOffset looked) => bench.Service.StartAgain(app, "live", looked, _ => ExternalStart.Anew);
        await Task.Delay(200);   // the deploy lets go
        Assert.Null(Again(look));
        Assert.Single(bench.Up);

        await Again(DateTimeOffset.UtcNow.AddMinutes(1))!;
        Assert.Equal(2, bench.Up.Count);
    }

    // Who asked for a removal does not want it back because the host failed half way.
    [Fact]
    public async Task An_environment_whose_removal_failed_is_not_started_again()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        bench.Answers["network rm"] = new(false, "in use");
        Assert.Throws<ExternalAppRefused>(() => bench.Service.Remove(app, "live", data: true));
        Ps(bench);

        var sweep = Sweep(bench);
        await sweep.Look();
        await sweep.StartAgain();

        Assert.Empty(bench.Up);
        Assert.Equal(("stopped", false), Row(bench, app) is var row ? (row.State, row.Wanted) : default);
    }

    [Fact]
    public async Task The_service_does_all_of_it_by_itself()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        Ps(bench);
        using var sweep = Sweep(bench);
        await sweep.StartAsync(default);
        try
        {
            for (var i = 0; i < 1000 && bench.Up.IsEmpty; i++) await Task.Delay(20);
            Assert.Single(bench.Up);
        }
        finally { await sweep.StopAsync(default); }
        await bench.Settled(app);
    }

    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(20);

    [Fact]
    public async Task The_clock_measures_and_tidies_up_by_itself_and_again()
    {
        using var bench = new Bench();
        var (app, gone) = (bench.App("one"), bench.App("two"));
        Saved(bench, app);
        bench.Store.DeleteApp(gone.Id);
        Ps(bench, Both(app), Both(gone));
        Size(bench, app, new(true, "1\t/data"));
        using var sweep = Sweep(bench, new Clock { Now = DateTimeOffset.UtcNow.AddMinutes(11) }, every: Fast);
        await sweep.StartAsync(default);
        try
        {
            await Until(() => bench.Lines.Count(l => l.StartsWith($"run --rm --name {Project(app)}-size")) >= 2
                && bench.Lines.Count(l => l.StartsWith($"compose {Project(gone)} down")) >= 2);
        }
        finally { await sweep.StopAsync(default); }
        // At the first turn and every thirtieth. A slow machine makes fewer looks than turns: none begins while one goes on.
        var looks = bench.Lines.Count(l => l.StartsWith(LookLine));
        Assert.InRange(looks, 10, 1000);
        Assert.InRange(bench.Lines.Count(l => l.StartsWith("network ls")), 2, looks / 5);
    }

    [Fact]
    public async Task A_host_that_hangs_keeps_no_other_one_waiting_and_looks_do_not_pile_up()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        Ps(bench, Both(app));
        var token = bench.Store.CreateToken("hangs", new(), [], "hangs").Token;
        var other = new ExternalApp(ExternalAppStore.NewAppId(), token.Id, "app-2", "Orders", "kim", new Dictionary<string, string>(), []);
        bench.Store.SaveApp(other);
        Saved(bench, other);
        var (hanging, good) = (new System.Collections.Concurrent.ConcurrentQueue<string>(), 0);
        DeployResult Docker(DeployTarget target, IReadOnlyDictionary<string, string> env, Action<string>? line, CancellationToken stop, string[] argv)
        {
            if (target.Id != "hangs") { if (argv[0] == "ps") Interlocked.Increment(ref good); return bench.Docker(target, env, line, stop, argv); }
            hanging.Enqueue(string.Join(' ', argv));
            stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
            return new(false, "stopped");
        }
        using var sweep = Sweep(bench, targets: id => id == "hangs" ? Bench.Target with { Id = "hangs" } : Bench.Target, docker: Docker, every: Fast);
        await sweep.StartAsync(default);
        try { await Until(() => good >= 10); }
        finally { await sweep.StopAsync(default); }
        Assert.Single(hanging);   // ten looks later still the first one
        Assert.Equal(("running", null), Row(bench, other) is var row ? (row.State, row.Reason) : default);
    }

    [Fact]
    public async Task A_shutdown_while_docker_is_asked_is_no_silent_host()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        using var asked = new ManualResetEventSlim();
        bench.Before = (_, stop) => { asked.Set(); stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(20)); };
        using var sweep = Sweep(bench);
        await sweep.StartAsync(default);
        Assert.True(await Task.Run(() => asked.Wait(TimeSpan.FromSeconds(20))));
        await sweep.StopAsync(default);
        Assert.Equal(("running", null, "then"), Row(bench, app) is var row ? (row.State, row.Reason, row.CheckedAt) : default);
        Assert.Empty(bench.Log);
    }

    [Fact]
    public async Task A_shutdown_while_an_app_is_asked_does_not_make_it_unhealthy()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        Ps(bench, Both(app));
        using var asked = new ManualResetEventSlim();
        using var ends = new ManualResetEventSlim();
        // As the client says it when it is cancelled: no answer.
        bench.Answering = _ => { asked.Set(); ends.Wait(TimeSpan.FromSeconds(20)); return false; };
        using var sweep = Sweep(bench);
        await sweep.StartAsync(default);
        Assert.True(await Task.Run(() => asked.Wait(TimeSpan.FromSeconds(20))));
        var stop = sweep.StopAsync(default);
        ends.Set();
        await stop;
        Assert.Equal(("running", null, "then"), Row(bench, app) is var row ? (row.State, row.Reason, row.CheckedAt) : default);
    }

    [Fact]
    public async Task A_shutdown_does_not_wait_for_the_probe()
    {
        using var bench = new Bench();
        Saved(bench, bench.App());
        Ps(bench);
        var asked = new TaskCompletionSource();
        using var sweep = Sweep(bench, probe: () => { asked.TrySetResult(); return new TaskCompletionSource<ExternalProbeResult>().Task; });
        await sweep.StartAsync(default);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(20));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await sweep.StopAsync(limit.Token);
        Assert.True(sweep.ExecuteTask!.IsCompleted);
        Assert.Empty(bench.Up);
    }

    [Fact]
    public async Task An_error_of_the_database_ends_one_look_and_is_said_again_after_a_good_one()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        Ps(bench, Both(app));
        // Only what is asked for behind the list of apps.
        void Break() => Sql(bench, "ALTER TABLE external_environments RENAME TO gone");
        void Mend() => Sql(bench, "ALTER TABLE gone RENAME TO external_environments");
        Break();
        using var sweep = Sweep(bench, every: Fast);
        await sweep.StartAsync(default);
        try
        {
            await Until(() => bench.Log.Count >= 1);
            await Task.Delay(200);
            Assert.Contains("the look on target local failed", Assert.Single(bench.Log));
            Mend();
            await Until(() => Row(bench, app).CheckedAt != "then");
            await Until(() => bench.Lines.Count(l => l.StartsWith(LookLine)) >= 3);
            Break();
            await Until(() => bench.Log.Count(l => l.Contains("the look on target local failed")) == 2);
        }
        finally { await sweep.StopAsync(default); }
    }

    [Fact]
    public async Task A_second_refusal_of_a_start_is_said_too()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        Ps(bench);
        var clock = new Clock();
        var sweep = Sweep(bench, clock);
        var build = bench.Store.GetBuild(app.Id, Revision('a'))!;
        async Task Turn() { clock.Now += TimeSpan.FromMinutes(61); await sweep.Look(); await sweep.StartAgain(); }
        bench.Store.DeleteBuild(app.Id, Revision('a'));
        for (var i = 0; i < 2; i++) await Turn();
        Assert.Single(bench.Log, l => l.Contains("was not started again"));
        bench.Store.SaveBuild(build);
        bench.Answers["compose up"] = new(false, "no");   // accepted this time
        await Turn();
        bench.Store.DeleteBuild(app.Id, Revision('a'));
        await Turn();
        Assert.Equal(2, bench.Log.Count(l => l.Contains("was not started again")));
    }

    // ---- leftovers

    [Fact]
    public async Task Leftovers_without_a_row_are_removed()
    {
        using var bench = new Bench();
        var (app, there) = (bench.App("gone"), bench.App("there"));
        Saved(bench, app);
        Saved(bench, there);
        bench.Service.Remove(there, "live", data: false);   // only the environment
        bench.Store.DeleteApp(app.Id);
        Ps(bench, Both(app), Line(Project(there) + "-size", "", "", "created", "Created", there.Id));
        var sweep = Sweep(bench, new Clock { Now = DateTimeOffset.UtcNow.AddMinutes(11) });
        await sweep.Look(everywhere: true);
        var before = bench.Runs.Count;

        await sweep.TidyUp();

        string[] Of(string p) => [$"compose {p} down --timeout 5 --remove-orphans", $"network rm --force {p}_inner {p}_outer", $"rm --force {p}-owner {p}-size"];
        Assert.Equal([.. Of(Project(app)), .. Of(Project(there))], bench.Lines.Skip(before).Where(Destroys));
        Assert.DoesNotContain(bench.Lines, l => l.StartsWith("volume rm"));   // data never goes by itself
    }

    [Theory]
    [InlineData("unknown")]        // of another server on this host, or of a database that was replaced
    [InlineData("row")]
    [InlineData("just removed")]
    [InlineData("made later")]
    [InlineData("no date")]
    [InlineData("other name")]
    [InlineData("other label")]
    [InlineData("shared project")]
    [InlineData("no id")]
    public async Task What_is_not_surely_a_leftover_of_this_server_stays(string why)
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        if (why is not ("row" or "unknown")) bench.Store.DeleteApp(app.Id);
        var id = why == "unknown" ? app with { Id = ExternalAppStore.NewAppId() } : app;
        var line = Line(Project(id) + "-app-1", why == "other name" ? "shop" : Project(id), "app", "exited", "Exited (0) 2 days ago",
            why switch { "other label" => ExternalAppStore.NewAppId(), "no id" => "space", _ => id.Id },
            why switch { "made later" => "2040-01-01 10:00:00 +0100 CET", "no date" => "a while ago", _ => "2026-01-01 10:00:00 +0100 CET" });
        Ps(bench, line, why == "shared project" ? Line("x", Project(id), "x", "running", "Up", ExternalAppStore.NewAppId()) : "");
        var sweep = Sweep(bench, new Clock { Now = DateTimeOffset.UtcNow.AddMinutes(why == "just removed" ? 9 : 60) });

        for (var i = 0; i < 2; i++)
        {
            await sweep.Look(everywhere: true);
            await sweep.TidyUp();
        }

        Assert.DoesNotContain(bench.Lines, Destroys);
        if (why == "unknown") Assert.Contains("left alone", Assert.Single(bench.Log));
    }

    [Fact]
    public async Task What_was_deployed_again_in_the_meantime_is_no_leftover()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        bench.Service.Remove(app, "live", data: false);
        Ps(bench, Both(app));
        var sweep = Sweep(bench, new Clock { Now = DateTimeOffset.UtcNow.AddMinutes(60) });
        await sweep.Look(everywhere: true);
        await bench.Deployed(app, 'a');   // after the look
        var before = bench.Runs.Count;
        await sweep.TidyUp();
        Assert.DoesNotContain(bench.Lines.Skip(before), Destroys);
    }

    // Between the sweep's look at the rows and the removal somebody deploys it again.
    [Fact]
    public async Task What_has_a_row_by_now_is_not_taken_down()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app);
        bench.Service.Remove(app, "live", data: false);
        await bench.Deployed(app, 'a');
        await Task.Delay(100);
        var before = bench.Runs.Count;
        bench.Service.RemoveLeftover(Bench.Target, app.Id, "live", DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Equal(before, bench.Runs.Count);
        // Without the row it would go.
        bench.Store.DeleteEnvironment(app.Id, "live", data: false);
        bench.Service.RemoveLeftover(Bench.Target, app.Id, "live", DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Contains(bench.Lines.Skip(before), Destroys);
    }

    [Fact]
    public async Task Old_networks_of_the_probe_go_and_no_other_network()
    {
        using var bench = new Bench();
        bench.App();
        Ps(bench);
        string Network(string name, string created) => JsonSerializer.Serialize(new[] { name, created });
        var now = DateTimeOffset.UtcNow;
        string Docker(DateTimeOffset at) => at.ToString("yyyy-MM-dd HH:mm:ss.fffffff") + "89 +0000 UTC";   // as docker prints it
        bench.Answers["network ls"] = new(true, string.Join('\n',
            Network("axtest-probe-0123456789ab", Docker(now.AddHours(-2))),
            Network("axtest-probe-0123456789ac", Docker(now.AddMinutes(-50))),   // a slow probe may still use it
            Network("axtest-probe-0123456789ad", "some day"),
            Network("axtest-probe-x", Docker(now.AddHours(-2))),
            Network("bridge", Docker(now.AddHours(-2)))));
        var sweep = Sweep(bench, new Clock { Now = now });
        await sweep.Look(everywhere: true);
        await sweep.TidyUp();
        Assert.Equal(["network rm axtest-probe-0123456789ab"], bench.Lines.Where(Destroys));
        Assert.Contains(bench.Lines, l => l.StartsWith("network ls --no-trunc --filter label=aspireui.external.probe=1 --format"));

        bench.Answers["network ls"] = new(true, Network("axtest-probe-0123456789ab", Docker(now.AddHours(-2))) + "\nnot json");
        await sweep.TidyUp();
        Assert.Single(bench.Lines, Destroys);
    }

    // ---- with docker

    [Fact, Trait("Category", "Docker")]
    public Task Docker_understands_the_questions_and_an_app_over_its_limit_is_stopped() =>
        ExternalAppServiceTests.WithDocker("head -c 3000000 /dev/zero > /data/file; mkdir -m 000 /data/closed; sleep 600", async (bench, app, project) =>
        {
            var runner = new DeployService();
            var sweep = new ExternalAppSweep(bench.Store, bench.Service, _ => Bench.Target, (_, env, line, stop, argv) => runner.WithEnvironment(env).RunArgv(line, stop, argv),
                _ => Task.FromResult(new ExternalProbeResult(true, null)), "axtest-probe-", log: bench.Log.Enqueue);
            string State(string service) => ExternalAppServiceTests.Docker("container", "inspect", "--format", "{{.State.Status}}", $"{project}-{service}-1");
            await sweep.Look();
            Assert.Equal(("running", null), Row(bench, app) is var row ? (row.State, row.Reason) : default);
            await sweep.Measure();   // 3 of 1024 MB
            Assert.Equal("running", State("app"));
            Assert.Empty(bench.Log);

            bench.Store.SaveToken(bench.Token with { Limits = new(DataMb: 2) });
            await sweep.Measure();
            Assert.Equal(("stopped", "The app keeps more than 2 MB in /data."), Row(bench, app) is var over ? (over.State, over.Reason) : default);
            Assert.Equal(("exited", "exited"), (State("app"), State("gateway")));
            Assert.Equal("", ExternalAppServiceTests.Docker("ps", "--all", "--quiet", "--filter", $"name={project}-size"));
            await sweep.Look();
            Assert.Equal("stopped", Row(bench, app).State);
        });

    [Fact, Trait("Category", "Docker")]
    public Task Docker_says_which_version_runs_after_a_deploy_that_was_cut_off() =>
        ExternalAppServiceTests.WithDocker("sleep 600", async (bench, app, project) =>
        {
            var folder = Directory.CreateDirectory(Path.Combine(bench.Root, "image-b")).FullName;
            File.WriteAllText(Path.Combine(folder, "Dockerfile"), $"FROM {Image(app, 'a')}\nENV VERSION=b\n");
            ExternalAppServiceTests.Docker("build", "-t", Image(app, 'b'), folder);   // with the labels of the first one
            bench.Store.SaveBuild(new(app.Id, Revision('b'), "succeeded", "", Image(app, 'b'), null, "now", "now"));
            var good = Row(bench, app);
            var sweep = WithRealDocker(bench, []);
            async Task<ExternalEnvironment> Seen()
            {
                var row = Row(bench, app);
                bench.Store.SaveEnvironment(row with { Spec = good.Spec with { Revision = Revision('b') }, Revision = Revision('a'), State = "deploying",
                    CheckedAt = null, Good = new(good.Spec, good.CheckedAt!) });
                bench.Service.Recover();
                await sweep.Look();
                return Row(bench, app);
            }

            Assert.Equal(("running", Revision('a'), null), await Seen() is var a ? (a.State, a.Revision, a.CheckedAt) : default);
            Assert.Equal("running", (await bench.Deployed(app, 'b')).State);
            await Task.Delay(500);
            Assert.Equal(("running", Revision('b'), CameUp, null), await Seen() is var b ? (b.State, b.Revision, b.Reason, b.Good) : default);
            // The tag goes to another image: docker names the container's by its id then.
            ExternalAppServiceTests.Docker("tag", Image(app, 'a'), Image(app, 'b'));
            Assert.Equal(("running", "", null), await Seen() is var other ? (other.State, other.Revision, other.CheckedAt) : default);
        });

    // Files come and go in /data all the time, many of them, so that some vanish while they are counted.
    private const string Churn = "while :; do for n in $(seq 2000); do : > /data/t$n; done; rm -f /data/t*; done";

    /// <param name="sizes">What each measurement answered.</param>
    /// <param name="onlyPartial">A measurement that lost no file is made again, 60 times at most: about every fourth does.</param>
    private static ExternalAppSweep WithRealDocker(Bench bench, List<string> sizes, bool onlyPartial = false)
    {
        var runner = new DeployService();
        return new(bench.Store, bench.Service, _ => Bench.Target, (_, env, line, stop, argv) =>
        {
            for (var i = 1; ; i++)
            {
                var said = runner.WithEnvironment(env).RunArgv(line, stop, argv);
                if (argv[0] != "run") return said;
                sizes.Add($"{(said.Ok ? "" : "failed: ")}{said.Log}");
                if (!onlyPartial || i == 60 || PartialTotals([sizes[^1]]).Count > 0) return said;
            }
        }, _ => Task.FromResult(new ExternalProbeResult(true, null)), "axtest-probe-", log: bench.Log.Enqueue);
    }

    /// <summary>
    /// The totals, in KB, that du printed although files vanished while it counted. Without one of them a green test says
    /// nothing about that case.
    /// </summary>
    private static List<long> PartialTotals(List<string> sizes) =>
        [.. sizes.Select(s => System.Text.RegularExpressions.Regex.Match(s, @"\A([0-9]+)[ \t]+/data\r?\npartial\s*\z")).Where(m => m.Success).Select(m => long.Parse(m.Groups[1].Value))];

    private static string NoPartial(List<string> sizes) => $"no partial total was ever seen in {sizes.Count} measurements:\n{string.Join('\n', sizes)}";

    [Fact, Trait("Category", "Docker")]
    public Task An_app_over_its_limit_is_stopped_although_its_files_come_and_go() =>
        ExternalAppServiceTests.WithDocker("head -c 3000000 /dev/zero > /data/file; " + Churn, async (bench, app, project) =>
        {
            var sizes = new List<string>();
            var sweep = WithRealDocker(bench, sizes);
            await sweep.Look();
            // Below the limit first, where every measurement goes on: until one was seen that lost files and has a total.
            for (var i = 0; i < 60 && PartialTotals(sizes).Count == 0; i++) await sweep.Measure();
            Assert.True(PartialTotals(sizes).Count > 0, NoPartial(sizes));
            Assert.All(PartialTotals(sizes), kb => Assert.True(kb > 2048, $"{kb} KB were counted, and one file alone has 3,000,000 bytes"));
            Assert.Equal("running", Row(bench, app).State);

            bench.Store.SaveToken(bench.Token with { Limits = new(DataMb: 2) });
            for (var i = 0; i < 2 && Row(bench, app).State != "stopped"; i++) await sweep.Measure();
            Assert.Equal(("stopped", "The app keeps more than 2 MB in /data."), Row(bench, app) is var row ? (row.State, row.Reason) : default);
            Assert.Equal("exited", ExternalAppServiceTests.Docker("container", "inspect", "--format", "{{.State.Status}}", project + "-app-1"));
        });

    [Fact, Trait("Category", "Docker")]
    public Task An_app_below_its_limit_whose_files_come_and_go_runs_on_with_a_note() =>
        ExternalAppServiceTests.WithDocker(Churn, async (bench, app, project) =>
        {
            var sizes = new List<string>();
            var sweep = WithRealDocker(bench, sizes, onlyPartial: true);
            await sweep.Look();
            for (var i = 0; i < 2; i++) await sweep.Measure();
            Assert.Null(Row(bench, app).Note);
            await sweep.Measure();
            Assert.True(PartialTotals(sizes).Count == 3, NoPartial(sizes));
            Assert.StartsWith("Its data could not be measured since ", Row(bench, app).Note);
            Assert.Equal(("running", true), Row(bench, app) is var row ? (row.State, row.Wanted) : default);
            Assert.Equal("running", ExternalAppServiceTests.Docker("container", "inspect", "--format", "{{.State.Status}}", project + "-app-1"));
        });

    // Paths longer than the kernel takes, with a file du never gets to.
    [Fact, Trait("Category", "Docker")]
    public Task An_app_whose_folders_are_too_deep_to_be_counted_is_stopped() =>
        ExternalAppServiceTests.WithDocker("cd /data; n=0; while [ $n -lt 1500 ] && mkdir deep && cd -P deep; do n=$((n+1)); done; head -c 3000000 /dev/zero > file; echo made $n; sleep 600", async (bench, app, project) =>
        {
            for (var i = 0; i < 240 && !bench.Service.Logs(app, "live", 5).Contains("made"); i++) await Task.Delay(500);
            Assert.Contains("made 1500", bench.Service.Logs(app, "live", 5));
            var sizes = new List<string>();
            var sweep = WithRealDocker(bench, sizes);
            await sweep.Look();
            for (var i = 0; i < 3; i++) await sweep.Measure();
            Assert.True(Row(bench, app).State == "stopped", string.Join('\n', sizes));
            Assert.Equal("Its /data holds too many files to be measured.", Row(bench, app).Reason);
        });

    [Fact, Trait("Category", "Docker")]
    public Task Compose_starts_the_gateway_and_leaves_the_app_as_it_is() =>
        ExternalAppServiceTests.WithDocker("sleep 600", async (bench, app, project) =>
        {
            string Of(string service, string what) => ExternalAppServiceTests.Docker("container", "inspect", "--format", what, $"{project}-{service}-1");
            var before = Of("app", "{{.Id}} {{.State.StartedAt}}");
            ExternalAppServiceTests.Docker("stop", "--time", "1", project + "-gateway-1");
            var sweep = WithRealDocker(bench, []);
            await sweep.Look();
            Assert.Equal("unhealthy", Row(bench, app).State);
            await sweep.StartAgain();
            Assert.Equal(("running", null), Row(bench, app) is var row ? (row.State, row.Reason) : default);
            Assert.Equal("running", Of("gateway", "{{.State.Status}}"));
            Assert.Equal(before, Of("app", "{{.Id}} {{.State.StartedAt}}"));

            // Paused by hand: left alone.
            ExternalAppServiceTests.Docker("pause", project + "-app-1");
            sweep = WithRealDocker(bench, []);
            await sweep.Look();
            await sweep.StartAgain();
            Assert.Equal(("unhealthy", "app is paused on the Docker host."), Row(bench, app) is var paused ? (paused.State, paused.Seen) : default);
            Assert.Equal("paused", Of("app", "{{.State.Status}}"));
            ExternalAppServiceTests.Docker("unpause", project + "-app-1");
        });

    [Fact, Trait("Category", "Docker")]
    public Task Docker_gives_up_a_leftover_and_keeps_its_data() =>
        ExternalAppServiceTests.WithDocker("echo kept > /data/file; sleep 600", async (bench, app, project) =>
        {
            var runner = new DeployService();
            var clock = new Clock();
            var sweep = new ExternalAppSweep(bench.Store, bench.Service, _ => Bench.Target, (_, env, line, stop, argv) => runner.WithEnvironment(env).RunArgv(line, stop, argv),
                _ => Task.FromResult(new ExternalProbeResult(true, null)), "axtest-probe-", clock, bench.Log.Enqueue);
            string Containers() => ExternalAppServiceTests.Docker("ps", "--all", "--quiet", "--filter", "label=com.docker.compose.project=" + project);
            await sweep.Look(everywhere: true);
            await sweep.TidyUp();
            Assert.NotEqual("", Containers());

            bench.Store.DeleteEnvironment(app.Id, "live", data: false);
            clock.Now += TimeSpan.FromMinutes(11);
            await sweep.Look(everywhere: true);
            await sweep.TidyUp();
            Assert.Equal("", Containers());
            Assert.Equal(project + "_data", ExternalAppServiceTests.Docker("volume", "ls", "--quiet", "--filter", "name=" + project));
        });
}
