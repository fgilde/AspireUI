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

    private static ExternalAppSweep Sweep(Bench bench, Clock? clock = null, bool ready = true, Func<string?, DeployTarget?>? targets = null) =>
        new(bench.Store, bench.Service, targets ?? (_ => Bench.Target), bench.Docker, _ => Task.FromResult(new ExternalProbeResult(ready, ready ? null : "no")),
            "axtest-probe-", clock ?? new Clock(), bench.Log.Enqueue);

    private static string Project(ExternalApp app, string environment = "live") => $"axtest-{app.Id[..12]}-{environment}";

    private static string Line(string name, string project, string service, string state, string status, string appId, string created = "2026-01-01 10:00:00 +0100 CET") =>
        JsonSerializer.Serialize(new[] { name, project, service, state, status, created, appId });

    /// <summary>What "ps" says about both containers of an environment.</summary>
    private static string Both(ExternalApp app, string environment = "live", string state = "running", string status = "Up 5 minutes", string created = "2026-01-01 10:00:00 +0100 CET") =>
        string.Join('\n', new[] { "app", "gateway" }.Select(s => Line($"{Project(app, environment)}-{s}-1", Project(app, environment), s, state, status, app.Id, created)));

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
        Assert.Equal("app keeps restarting.", Row(bench, apps[1]).Reason);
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
        Assert.Equal(("unhealthy", "It does not answer.", "then"), Row(bench, app) is var row ? (row.State, row.Reason, row.CheckedAt) : default);

        // Better at the next look, and then asked once a minute only.
        var asked = 0;
        bench.Answering = _ => { asked++; return true; };
        await sweep.Look();
        Assert.Equal(("running", null), Row(bench, app) is var good ? (good.State, good.Reason) : default);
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
        { true, """[1,2,3,4,5,6,7]""" },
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
        Assert.Matches(@"\ANot asked since \d{4}-\d\d-\d\d \d\d:\d\d:\d\d UTC: the Docker host does not answer\.\z", row.Reason);
        Assert.StartsWith("Not asked since", Row(bench, app, "preview").Reason);
        Assert.Equal(("failed", "why"), Row(bench, failed) is var f ? (f.State, f.Reason) : default);
        Assert.Equal(("stopped", "over"), Row(bench, over) is var o ? (o.State, o.Reason) : default);
        Assert.Single(bench.Log);   // said once, not at every look
        Assert.DoesNotContain("10.1.2.3", row.Reason);

        Ps(bench, Both(app));
        await sweep.Look();
        Assert.Equal(("running", null), Row(bench, app) is var again ? (again.State, again.Reason) : default);
        Assert.Equal(("stopped", null), Row(bench, app, "preview") is var still ? (still.State, still.Reason) : default);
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
        Assert.StartsWith("Not asked since", Row(bench, app).Reason);
    }

    // A deploy says itself what becomes of it, and the reason of a failure is what its author needs.
    [Fact]
    public async Task What_a_deploy_said_is_not_written_over()
    {
        using var bench = new Bench();
        var app = bench.App();
        Saved(bench, app, state: "deploying", checkedAt: null);
        Saved(bench, app, "preview", "failed", reason: "It did not answer.");
        Ps(bench, Both(app), Both(app, "preview"));
        await Sweep(bench).Look();
        Assert.Equal("deploying", Row(bench, app).State);
        Assert.Equal(("failed", "It did not answer.", "then"), Row(bench, app, "preview") is var row ? (row.State, row.Reason, row.CheckedAt) : default);

        // What happened after the question was asked counts more than the answer.
        var other = bench.App("other");
        Saved(bench, other);
        bench.Before = (argv, _) => { if (argv[0] == "ps") bench.Store.SetState(other.Id, "live", "running", null, "later"); };
        Ps(bench);
        await Sweep(bench).Look();
        Assert.Equal(("running", "later"), Row(bench, other) is var raced ? (raced.State, raced.CheckedAt) : default);
    }

    // ---- the data limit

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

        Size(bench, app, new(true, $"{limit * 1024 + 1}\t/data"));
        var before = bench.Runs.Count;
        await sweep.Measure();

        var p = Project(app);
        Assert.Equal([$"rm --force {p}-size",
            $"run --rm --name {p}-size --label aspireui.external={app.Id} --network none --read-only --cap-drop ALL --cap-add DAC_READ_SEARCH "
                + $"--security-opt no-new-privileges --memory 64m --volumes-from {p}-app-1:ro {HostCapabilities.ProbeImage} sh -c du -sk /data 2>/dev/null || echo partial",
            $"compose {p} stop --timeout 5"], bench.Lines.Skip(before));
        var reason = $"The app keeps more than {limit} MB in /data.";
        void IsStopped() => Assert.Equal(("stopped", reason, false, limit), Row(bench, app) is var row ? (row.State, row.Reason, row.Wanted, row.OverMb) : default);
        IsStopped();

        void Refused(Action what)
        {
            var refused = Assert.Throws<ExternalAppRefused>(what);
            Assert.Equal((409, "external.limit", reason), (refused.Status, refused.Code, refused.Message));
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
        Assert.Equal("The note.", (await bench.Deployed(app, 'b')).Note);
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
            if (!argv[^1].StartsWith("du ") || up.IsSet) return;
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
        Assert.Equal(["stopped", "stopped", "failed"], apps.Skip(4).Select(a => Row(bench, a).State));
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
        Assert.Equal((before.State, before.Reason, before.Wanted, before.CheckedAt), Row(bench, app) is var row ? (row.State, row.Reason, row.Wanted, row.CheckedAt) : default);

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
    }

    // The second guard, in the service itself, whatever the one who asks believes.
    [Fact]
    public async Task What_answered_after_the_look_is_not_started_again()
    {
        using var bench = new Bench();
        var app = bench.App();
        var look = DateTimeOffset.UtcNow.AddMinutes(-1);
        await bench.Deployed(app, 'a');
        Task? Again(DateTimeOffset looked) => bench.Service.StartAgain(app, "live", looked, _ => true);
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

    // Files come and go in /data all the time, many of them, so that some vanish while they are counted.
    private const string Churn = "while :; do for n in $(seq 2000); do : > /data/t$n; done; rm -f /data/t*; done";

    private static ExternalAppSweep WithRealDocker(Bench bench)
    {
        var runner = new DeployService();
        return new(bench.Store, bench.Service, _ => Bench.Target, (_, env, line, stop, argv) => runner.WithEnvironment(env).RunArgv(line, stop, argv),
            _ => Task.FromResult(new ExternalProbeResult(true, null)), "axtest-probe-", log: bench.Log.Enqueue);
    }

    [Fact, Trait("Category", "Docker")]
    public Task An_app_over_its_limit_is_stopped_although_its_files_come_and_go() =>
        ExternalAppServiceTests.WithDocker("head -c 3000000 /dev/zero > /data/file; " + Churn, async (bench, app, project) =>
        {
            bench.Store.SaveToken(bench.Token with { Limits = new(DataMb: 2) });
            var sweep = WithRealDocker(bench);
            await sweep.Look();
            for (var i = 0; i < 2 && Row(bench, app).State != "stopped"; i++) await sweep.Measure();
            Assert.Equal(("stopped", "The app keeps more than 2 MB in /data."), Row(bench, app) is var row ? (row.State, row.Reason) : default);
            Assert.Equal("exited", ExternalAppServiceTests.Docker("container", "inspect", "--format", "{{.State.Status}}", project + "-app-1"));
        });

    // That files vanish while they are counted is likely each time and not certain, so it may take more than three.
    [Fact, Trait("Category", "Docker")]
    public Task An_app_below_its_limit_whose_files_come_and_go_runs_on_with_a_note() =>
        ExternalAppServiceTests.WithDocker(Churn, async (bench, app, project) =>
        {
            var sweep = WithRealDocker(bench);
            await sweep.Look();
            for (var i = 0; i < 2; i++) await sweep.Measure();
            Assert.Null(Row(bench, app).Note);
            for (var i = 0; i < 30 && Row(bench, app).Note is null; i++) await sweep.Measure();
            Assert.StartsWith("Its data could not be measured since ", Row(bench, app).Note);
            Assert.Equal(("running", true), Row(bench, app) is var row ? (row.State, row.Wanted) : default);
            Assert.Equal("running", ExternalAppServiceTests.Docker("container", "inspect", "--format", "{{.State.Status}}", project + "-app-1"));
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
