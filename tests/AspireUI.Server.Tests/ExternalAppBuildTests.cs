using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AspireUI.Server.Models;
using AspireUI.Server.Services;
using AspireUI.Server.Services.ExternalApps;
using Microsoft.Extensions.DependencyInjection;

// What strangers upload is built here, so what may not happen is most of what is tested.
public class ExternalAppBuildTests
{
    /// <summary>A Docker host that records what it is asked and answers from a list.</summary>
    internal sealed class FakeDocker
    {
        public ConcurrentQueue<(string[] Argv, IReadOnlyDictionary<string, string> Env)> Runs { get; } = new();
        public ConcurrentDictionary<string, DeployResult> Answers { get; } = new()
        {
            ["context inspect"] = new(true, "tcp://10.1.2.3:2376"),
            ["container inspect"] = new(true, "172.30.0.2"),
            ["image inspect"] = new(true, "1000 null"),
            ["image ls"] = new(true, "id1\nid2\nid1"),
        };

        public Action<string[]> Before { get; set; } = _ => { };

        /// <summary>The build itself: gets the lines it writes and the token that kills it.</summary>
        public Func<string[], Action<string>, CancellationToken, DeployResult> Build { get; set; } = (_, _, _) => new(true, "");

        public bool Unreachable { get; set; }

        public IEnumerable<string> Lines => Runs.Select(r => string.Join(' ', r.Argv));

        public DeployResult Run(DeployTarget target, IReadOnlyDictionary<string, string> env, Action<string>? line, CancellationToken stop, string[] argv)
        {
            Runs.Enqueue((argv, env));
            // As the CLI does (cli/command/container/opts.go).
            var networks = After(argv, "--network").Select(n => n.Replace("name=", "")).ToList();
            if (networks.Contains("bridge") && networks.Count > 1)
                return new(false, "conflicting options: cannot attach both user-defined and non-user-defined network-modes");
            Before(argv);
            if (Unreachable) return new(false, "Cannot connect to the Docker daemon at tcp://10.1.2.3:2376");
            if (argv is ["buildx", "build", ..]) return Build(argv, line!, stop);
            return Answers.GetValueOrDefault($"{argv[0]} {argv[1]}") ?? new(true, "");
        }
    }

    private sealed class Bench : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("aspireui-ext-").FullName;
        public FakeDocker Docker { get; } = new();
        public ConcurrentQueue<string> Log { get; } = new();
        public ExternalAppStore Store { get; }
        public ExternalToken Token { get; }
        public ExternalAppBuilder Builder { get; }

        public Bench(ExternalAppLimits? limits = null, ExternalDocker? docker = null)
        {
            var db = Path.Combine(Root, "t.db");
            Store = new ExternalAppStore(db, new SecretStore(db));
            Token = Store.CreateToken("orders", limits ?? new(), [], null).Token;
            Builder = New(docker);
        }

        public ExternalAppBuilder New(ExternalDocker? docker = null) => new(Store, _ => new("local", "This machine", TargetKind.Local),
            docker ?? Docker.Run, Path.Combine(Root, "builds"), "axtest-", docker is null ? TimeSpan.FromMilliseconds(300) : null, Log.Enqueue);

        public ExternalApp App(string externalId = "app-1", params string[] keep)
        {
            var app = new ExternalApp(ExternalAppStore.NewAppId(), Token.Id, externalId, "Orders", "kim", new Dictionary<string, string>(), keep);
            Store.SaveApp(app);
            return app;
        }

        public string Upload(string dockerfile = "FROM scratch")
        {
            var directory = Directory.CreateDirectory(Path.Combine(Root, "upload-" + Guid.NewGuid().ToString("n"))).FullName;
            File.WriteAllText(Path.Combine(directory, "Dockerfile"), dockerfile.ReplaceLineEndings("\n"));
            return directory;
        }

        public ExternalBuild? Enqueue(ExternalApp app, string revision, string dockerfile = "FROM scratch") =>
            Builder.Enqueue(app, Token, revision, Upload(dockerfile));

        public async Task<ExternalBuild> Ended(ExternalApp app, string revision, int seconds = 20)
        {
            for (var i = 0; i < seconds * 50; i++, await Task.Delay(20))
                if (Store.GetBuild(app.Id, revision) is { State: "succeeded" or "failed" } build) return build;
            throw new TimeoutException($"the build is {Store.GetBuild(app.Id, revision)?.State ?? "gone"}: {string.Join('\n', Log)}");
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(Root, true); } catch (IOException) { }
        }
    }

    private static string Revision(char c) => new(c, 64);

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 1000 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition(), "it did not happen in time");
    }

    private static MemoryStream Zip(params (string Name, string Content)[] entries)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in entries)
                using (var writer = new StreamWriter(zip.CreateEntry(name).Open())) writer.Write(content);
        stream.Position = 0;
        return stream;
    }

    // ---- the archive

    [Theory]
    [InlineData("../x", "leaves its folder")]
    [InlineData("/etc/x", "leaves its folder")]
    [InlineData("a/../../x", "leaves its folder")]
    [InlineData("C:/x", "leaves its folder")]
    [InlineData("a/../x", "leaves its folder")]
    [InlineData("..\\x", "leaves its folder")]
    [InlineData("x:stream", "leaves its folder")]
    [InlineData("nul", "reserved")]
    [InlineData("src/COM1.txt", "reserved")]
    [InlineData("a//x", "reserved")]
    [InlineData("./x", "reserved")]
    [InlineData("x.", "reserved")]
    [InlineData("x\n", "reserved")]
    [InlineData(".git/config", ".git")]
    [InlineData("sub/.GIT/config", ".git")]
    [InlineData("Dockerfile", "twice")]
    public void An_archive_that_leaves_its_folder_is_refused(string entry, string reason)
    {
        using var bench = new Bench();
        var directory = Path.Combine(bench.Root, "deep", "er", "target");

        Assert.Contains(reason, bench.Builder.Unpack(Zip(("Dockerfile", "FROM scratch"), (entry, "x")), directory, 1));

        var written = Directory.EnumerateFiles(bench.Root, "*", SearchOption.AllDirectories).Where(f => !f.Contains("t.db") && !f.Contains("_keys"));
        Assert.All(written, f => Assert.StartsWith(directory + Path.DirectorySeparatorChar, f));
    }

    [Fact]
    public void An_archive_that_unpacks_to_more_than_allowed_is_refused()
    {
        using var bench = new Bench();
        var zip = Zip(("Dockerfile", "FROM scratch"), ("a", new string('0', 700_000)), ("b", new string('0', 700_000)));
        Assert.True(zip.Length < 10_000);

        Assert.Contains("larger than the 1 MB", bench.Builder.Unpack(zip, Path.Combine(bench.Root, "a"), 1));
        Assert.Null(bench.Builder.Unpack(zip, Path.Combine(bench.Root, "b"), 2));
    }

    [Fact]
    public void An_archive_with_a_link_or_without_a_dockerfile_is_refused()
    {
        using var bench = new Bench();
        var link = new MemoryStream();
        using (var zip = new ZipArchive(link, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntry("Dockerfile");
            zip.CreateEntry("etc").ExternalAttributes = unchecked((int)0xA1FF0000);
        }
        Assert.Contains("link", bench.Builder.Unpack(link, Path.Combine(bench.Root, "a"), 1));
        Assert.Contains("Dockerfile", bench.Builder.Unpack(Zip(("sub/Dockerfile", "x"), ("dockerfile", "x")), Path.Combine(bench.Root, "b"), 1));
        Assert.Contains("not a ZIP", bench.Builder.Unpack(new MemoryStream(new byte[100]), Path.Combine(bench.Root, "c"), 1));
        Assert.Contains("entries", bench.Builder.Unpack(Zip([.. Enumerable.Range(0, 10_001).Select(i => ($"f{i}", ""))]), Path.Combine(bench.Root, "d"), 1));
    }

    // ---- what is run

    [Fact]
    public async Task An_uploaded_compose_file_or_apphost_is_only_a_file()
    {
        using var bench = new Bench();
        var app = bench.App();
        var body = Zip(("Dockerfile", "FROM scratch"), ("docker-compose.yml", "services: {}"), ("compose.yaml", "services: {}"),
            ("aspireui.json", "{}"), ("AppHost/AppHost.csproj", "<Project/>"), ("AppHost/Program.cs", "//"), ("build.sh", "exit 1"));
        var (directory, problem) = await bench.Builder.Receive(app, body, 1, default);
        Assert.Null(problem);
        var seen = Array.Empty<string>();
        bench.Docker.Build = (argv, _, _) => { seen = Directory.GetFiles(argv[^1], "*", SearchOption.AllDirectories); return new(true, ""); };

        bench.Builder.Enqueue(app, bench.Token, Revision('a'), directory!);
        Assert.Equal("succeeded", (await bench.Ended(app, Revision('a'))).State);

        Assert.Equal(7, seen.Length);
        Assert.NotEmpty(bench.Docker.Runs);
        Assert.All(bench.Docker.Runs, r => Assert.DoesNotContain(r.Argv, a => Regex.IsMatch(a, @"(^|[\s/])(compose|aspire|dotnet)(\s|$)")));
        Assert.All(bench.Docker.Runs, r => Assert.Contains(r.Argv[0], new[] { "context", "network", "create", "start", "run", "container", "exec", "buildx", "rm", "image" }));
        await Until(() => !Directory.Exists(directory));
    }

    [Fact]
    public async Task The_builder_has_no_rights_and_the_build_no_credentials()
    {
        using var bench = new Bench();
        var app = bench.App();
        bench.Enqueue(app, Revision('a'));
        await bench.Ended(app, Revision('a'));

        var lines = bench.Docker.Lines.ToList();
        Assert.DoesNotContain(lines, l => Regex.IsMatch(l, @"--privileged|docker\.sock|--network host|--allow|--secret|--ssh"));
        var builder = Assert.Single(bench.Docker.Runs, r => r.Argv[0] == "run" && r.Argv.Contains(ExternalAppBuilder.BuilderImage)).Argv;
        Assert.Equal([$"axtest-{app.Id[..12]}-build"], After(builder, "--network"));
        Assert.Equal([$"axtest-{app.Id[..12]}-cache:/home/user/.local/share/buildkit"], After(builder, "--volume"));
        Assert.Equal(["SETUID", "SETGID"], After(builder, "--cap-add"));
        Assert.Contains(lines, l => l.StartsWith("network create --internal --ipv6=false --opt com.docker.network.bridge.gateway_mode_ipv4=isolated"));

        var (build, env) = Assert.Single(bench.Docker.Runs, r => r.Argv is ["buildx", "build", ..]);
        Assert.Contains("--load", build);
        Assert.Contains("--provenance=false", build);
        Assert.Equal([$"aspireui.external={app.Id}"], After(build, "--label"));
        Assert.Equal([$"axtest-{app.Id[..12]}:{Revision('a')[..16]}"], After(build, "-t"));
        Assert.Equal(["HTTP_PROXY=http://172.30.0.2:3128", "HTTPS_PROXY=http://172.30.0.2:3128"], After(build, "--build-arg"));
        // No sign-in of this server, no git in the folder, no request of buildx to an address a registry names.
        Assert.StartsWith(bench.Root, env["DOCKER_CONFIG"]);
        Assert.Equal(("0", "0", "1"), (env["BUILDX_GIT_INFO"], env["BUILDX_GIT_LABELS"], env["BUILDKIT_NO_CLIENT_TOKEN"]));
        Assert.Equal("tcp://10.1.2.3:2376", env["DOCKER_HOST"]);
    }

    // docker refuses both networks in one command, and the pinned image has no program named "squid".
    [Fact]
    public async Task The_proxy_is_made_in_the_isolated_network_then_connected_then_started()
    {
        using var bench = new Bench();
        var app = bench.App();
        bench.Enqueue(app, Revision('a'));
        Assert.Equal("succeeded", (await bench.Ended(app, Revision('a'))).State);

        var name = $"axtest-{app.Id[..12]}";
        var runs = bench.Docker.Runs.Select(r => r.Argv).ToList();
        var create = runs.FindIndex(a => a.Contains(ExternalAppBuilder.ProxyImage));
        Assert.Equal("create", runs[create][0]);
        Assert.Equal([name + "-build"], After(runs[create], "--network"));
        Assert.Equal(["network", "connect", "bridge", name + "-proxy"], runs[create + 1]);
        Assert.Equal(["start", name + "-proxy"], runs[create + 2]);
        Assert.Equal(["container", "inspect"], runs[create + 3][..2]);   // it has an address only once it runs

        Assert.EndsWith("exec /usr/sbin/squid-gnutls -N -d 1 -f /tmp/squid.conf", runs[create][^1]);
        var config = Assert.Single(After(runs[create], "--env"));
        Assert.Contains("\npinger_enable off\n", config);
    }

    [Theory]
    [InlineData("network connect")]
    [InlineData("start")]
    public async Task A_proxy_that_does_not_start_is_no_build(string step)
    {
        using var bench = new Bench();
        var app = bench.App();
        bench.Docker.Answers[step == "start" ? $"start axtest-{app.Id[..12]}-proxy" : step] = new(false, "no");

        bench.Enqueue(app, Revision('a'));

        Assert.Equal("The builder could not be started on the Docker host.", (await bench.Ended(app, Revision('a'))).Error);
        Assert.DoesNotContain(bench.Docker.Lines, l => l.StartsWith("buildx build"));
    }

    // The clean-up of the cache comes after the build and is not on its time.
    [Fact]
    public async Task A_build_that_ended_in_time_is_good_however_long_the_cleaning_takes()
    {
        using var bench = new Bench(new ExternalAppLimits(BuildMinutes: 1));   // 300 ms here
        var app = bench.App();
        bench.Docker.Before = argv => { if (argv.Contains("prune")) Thread.Sleep(900); };

        bench.Enqueue(app, Revision('a'));
        var build = await bench.Ended(app, Revision('a'));

        Assert.Equal(("succeeded", null), (build.State, build.Error));
        Assert.DoesNotContain(bench.Docker.Lines, l => l.StartsWith("image rm") || l.StartsWith("volume rm"));
    }

    // Each of them alone: what one command leaves is as forgotten as what all of them leave.
    [Theory]
    [InlineData("image ls")]
    [InlineData("rm --force")]
    [InlineData("network rm")]
    [InlineData("volume rm")]
    [InlineData("image rm")]
    public async Task A_removal_that_left_something_says_so(string failing)
    {
        using var bench = new Bench();
        var app = bench.App();
        var good = bench.Docker.Answers.GetValueOrDefault(failing) ?? new(true, "");
        bench.Docker.Answers[failing] = new(false, "Cannot connect to the Docker daemon");
        Assert.False(await bench.Builder.Remove(app));

        bench.Docker.Answers[failing] = good;
        Assert.True(await bench.Builder.Remove(app));
    }

    [Fact]
    public async Task A_removal_without_its_docker_host_says_so()
    {
        using var bench = new Bench();
        var app = bench.App();
        var builder = new ExternalAppBuilder(bench.Store, _ => null, bench.Docker.Run, Path.Combine(bench.Root, "other"), "axtest-", log: bench.Log.Enqueue);

        Assert.False(await builder.Remove(app));
        Assert.Empty(bench.Docker.Runs);
        Assert.Contains(bench.Log, l => l.Contains("does not exist any more"));
    }

    // The app stays when its removal failed, so a build that only waited must not stay "queued" for ever.
    [Fact]
    public async Task A_waiting_build_of_an_app_that_could_not_be_removed_can_be_sent_again()
    {
        using var bench = new Bench();
        var (first, app) = (bench.App("first"), bench.App());
        using var go = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        bench.Docker.Build = (_, _, _) => { started.Set(); go.Wait(TimeSpan.FromSeconds(20)); return new(true, ""); };
        bench.Enqueue(first, Revision('a'));
        bench.Enqueue(app, Revision('a'));
        Assert.True(started.Wait(TimeSpan.FromSeconds(20)));
        bench.Docker.Answers["volume rm"] = new(false, "no");

        Assert.False(await bench.Builder.Remove(app));
        go.Set();

        Assert.Equal("failed", (await bench.Ended(app, Revision('a'))).State);
        Assert.Equal("queued", bench.Enqueue(app, Revision('a'))!.State);
        await Until(() => bench.Store.GetBuild(app.Id, Revision('a'))!.State == "succeeded");
    }

    private static List<string> After(string[] argv, string option) => [.. argv.Zip(argv.Skip(1)).Where(p => p.First == option).Select(p => p.Second)];

    [Fact]
    public async Task The_same_revision_is_built_once()
    {
        using var bench = new Bench();
        var app = bench.App();
        using var go = new ManualResetEventSlim();
        var builds = 0;
        bench.Docker.Build = (_, _, _) => { Interlocked.Increment(ref builds); go.Wait(); return new(builds > 1, ""); };

        Assert.Equal("queued", bench.Enqueue(app, Revision('a'))!.State);
        await Until(() => builds == 1);
        Assert.Equal("running", bench.Enqueue(app, Revision('a'))!.State);
        go.Set();
        Assert.Equal("failed", (await bench.Ended(app, Revision('a'))).State);
        Assert.Equal(1, builds);

        // A failed one is built anew, a good one is there.
        Assert.Equal("queued", bench.Enqueue(app, Revision('a'))!.State);
        await Until(() => bench.Store.GetBuild(app.Id, Revision('a'))!.State == "succeeded");
        Assert.Equal("succeeded", bench.Enqueue(app, Revision('a'))!.State);
        Assert.Equal(2, builds);
    }

    [Fact]
    public async Task A_build_ends_at_its_limits()
    {
        using var bench = new Bench(new ExternalAppLimits(BuildMinutes: 1));
        var (slow, next) = (bench.App("slow"), bench.App("next"));
        var both = 0;
        var most = 0;
        bench.Docker.Build = (argv, _, stop) =>
        {
            most = Math.Max(most, Interlocked.Increment(ref both));
            if (argv.Any(a => a.Contains(slow.Id))) stop.WaitHandle.WaitOne();
            Interlocked.Decrement(ref both);
            return new(!stop.IsCancellationRequested, "stopped");
        };

        bench.Enqueue(slow, Revision('a'));
        bench.Enqueue(next, Revision('b'));
        Assert.Equal("queued", bench.Store.GetBuild(next.Id, Revision('b'))!.State);

        var ended = await bench.Ended(slow, Revision('a'));
        Assert.Equal(("failed", null), (ended.State, ended.Image));
        Assert.Contains("longer than the 1 minutes", ended.Error);
        Assert.Equal("succeeded", (await bench.Ended(next, Revision('b'))).State);
        Assert.Equal(1, most);
        await Until(() => bench.Docker.Lines.Count(l => l.StartsWith("rm --force")) >= 4);
        var lines = bench.Docker.Lines.ToList();
        // What a killed build left in its cache was never measured, so it goes; the other one was brought to its limit.
        Assert.Contains($"volume rm --force axtest-{slow.Id[..12]}-cache", lines);
        Assert.DoesNotContain($"volume rm --force axtest-{next.Id[..12]}-cache", lines);
        Assert.Contains($"exec axtest-{next.Id[..12]}-builder buildctl prune --keep-storage 2000", lines);
        var killed = lines.FindLastIndex(l => l.StartsWith($"rm --force --volumes axtest-{slow.Id[..12]}-builder"));
        Assert.InRange(killed, lines.FindIndex(l => l.Contains(slow.Id) && l.StartsWith("buildx build")), lines.FindIndex(l => l.Contains(next.Id) && l.StartsWith("network create")));
    }

    [Fact]
    public async Task The_log_is_capped()
    {
        using var bench = new Bench();
        var app = bench.App();
        bench.Docker.Build = (_, line, _) =>
        {
            for (var i = 0; i < 30_000; i++) line($"#5 0.1 line {i}");
            return new(true, "");
        };

        bench.Enqueue(app, Revision('a'));
        var log = (await bench.Ended(app, Revision('a'))).Log;

        Assert.InRange(log.Length, 200 * 1024 - 100, 200 * 1024);
        Assert.EndsWith("line 29999\n", log);
    }

    // buildx speaks about the Docker host too, and its address is not the caller's business.
    [Fact]
    public async Task The_log_and_the_error_hold_only_what_the_build_said()
    {
        using var bench = new Bench();
        var app = bench.App();
        bench.Docker.Build = (_, line, _) =>
        {
            line("#5 0.1 npm error");
            line("#6 ERROR: failed to copy to tcp://10.1.2.3:2376");
            line("ERROR: Cannot connect to the Docker daemon at tcp://10.1.2.3:2376");
            line("ERROR: failed to build: failed to solve: dockerfile parse error on line 2");
            return new(false, "");
        };

        bench.Enqueue(app, Revision('a'));
        var build = await bench.Ended(app, Revision('a'));

        Assert.Equal("The build failed. Its log says why.", build.Error);
        Assert.Contains("npm error", build.Log);
        Assert.Contains("parse error on line 2", build.Log);
        Assert.DoesNotContain("10.1.2.3", build.Log);
        Assert.DoesNotContain("Cannot connect", build.Log);
        Assert.Contains(bench.Log, l => l.Contains("Cannot connect"));

        bench.Docker.Answers["network create"] = new(false, "Error response from daemon at tcp://10.1.2.3:2376");
        bench.Enqueue(app, Revision('b'));
        Assert.Equal("The builder could not be started on the Docker host.", (await bench.Ended(app, Revision('b'))).Error);
        Assert.Single(bench.Docker.Lines, l => l.StartsWith("buildx build"));
    }

    [Theory]
    [InlineData("""1000 {"/var/lib/data":{}}""", "volume of its own")]
    [InlineData("""1000 {"/data":{},"/data/../x":{}}""", "volume of its own")]
    [InlineData("""3000000 null""", "The image has 2 MB, and this token allows 1 MB")]
    [InlineData("", "could not be read")]
    [InlineData("""1000 {"/data":{}}""", null)]
    [InlineData("1000 null", null)]
    public async Task An_image_with_a_volume_of_its_own_is_refused(string inspected, string? reason)
    {
        using var bench = new Bench(new ExternalAppLimits(ImageMb: 1));
        var app = bench.App();
        bench.Docker.Answers["image inspect"] = new(true, inspected);

        bench.Enqueue(app, Revision('a'));
        var build = await bench.Ended(app, Revision('a'));

        var image = $"axtest-{app.Id[..12]}:{Revision('a')[..16]}";
        Assert.Equal(reason is null ? ("succeeded", image) : ("failed", null), (build.State, build.Image));
        if (reason is not null) Assert.Contains(reason, build.Error);
        Assert.Equal(reason is not null, bench.Docker.Lines.Contains("image rm --force " + image));
    }

    [Fact]
    public async Task A_build_cut_off_by_a_restart_is_failed()
    {
        using var bench = new Bench();
        var app = bench.App();
        foreach (var (revision, state) in new[] { ('a', "running"), ('b', "queued"), ('c', "succeeded") })
            bench.Store.SaveBuild(new(app.Id, Revision(revision), state, "log", null, null, "now", null));
        var left = Directory.CreateDirectory(Path.Combine(bench.Root, "builds", app.Id, "x")).FullName;

        bench.New().Recover();

        foreach (var revision in "ab")
        {
            var build = bench.Store.GetBuild(app.Id, Revision(revision))!;
            Assert.Equal(("failed", "AspireUI was restarted. Build again.", "log"), (build.State, build.Error, build.Log));
        }
        Assert.Equal("succeeded", bench.Store.GetBuild(app.Id, Revision('c'))!.State);
        Assert.False(Directory.Exists(left));
        await Until(() => bench.Docker.Lines.Any(l => l == $"rm --force --volumes axtest-{app.Id[..12]}-builder axtest-{app.Id[..12]}-proxy"));
    }

    [Fact]
    public async Task An_app_deleted_during_its_build_leaves_nothing()
    {
        using var bench = new Bench();
        var (app, other) = (bench.App(), bench.App("other"));
        var started = new ManualResetEventSlim();
        bench.Docker.Build = (argv, _, stop) =>
        {
            if (!argv.Any(a => a.Contains(app.Id))) return new(true, "");
            started.Set();
            stop.WaitHandle.WaitOne();
            return new(true, "");   // the image was just loaded when it was stopped
        };
        bench.Enqueue(app, Revision('a'));
        bench.Enqueue(app, Revision('b'));
        bench.Enqueue(other, Revision('a'));
        started.Wait(TimeSpan.FromSeconds(20));

        await bench.Builder.Remove(app);
        bench.Store.DeleteApp(app.Id);

        Assert.Equal("succeeded", (await bench.Ended(other, Revision('a'))).State);
        Assert.Empty(bench.Store.ListBuilds(app.Id));
        var lines = bench.Docker.Lines.ToList();
        Assert.Single(lines, l => l.StartsWith("buildx build") && l.Contains(app.Id));
        Assert.Contains($"volume rm --force axtest-{app.Id[..12]}-cache", lines);
        Assert.Contains("image rm --force id1 id2", lines);
        Assert.False(Directory.Exists(Path.Combine(bench.Root, "builds", app.Id)));

        // Deleted by its records only, the build itself sees that it has no app any more.
        var late = bench.App("late");
        bench.Docker.Build = (_, _, _) => { bench.Store.DeleteApp(late.Id); return new(true, ""); };
        bench.Enqueue(late, Revision('a'));
        await Until(() => bench.Docker.Lines.Contains($"volume rm --force axtest-{late.Id[..12]}-cache"));
        Assert.Empty(bench.Store.ListBuilds(late.Id));
        Assert.Null(bench.Enqueue(late, Revision('b')));
    }

    [Fact]
    public async Task Only_images_that_can_be_asked_for_stay()
    {
        using var bench = new Bench();
        var app = bench.App("app-1", Revision('0'));
        foreach (var c in "012345")
        {
            if (c == '3')
                bench.Store.SaveEnvironment(new(app.Id, "live", Revision('1'), "running", null, 20001, bench.Store.Keep("key", "test"),
                    new(Revision('1'), 8080, null, [], new Dictionary<string, string>(), null, null, null), true, null));
            bench.Enqueue(app, Revision(c));
            await bench.Ended(app, Revision(c));
        }

        await Until(() => bench.Store.ListBuilds(app.Id).Count == 5);
        Assert.Equal(["0", "1", "3", "4", "5"], bench.Store.ListBuilds(app.Id).Select(b => b.Revision[..1]).Order());
        Assert.Equal([$"image rm axtest-{app.Id[..12]}:{Revision('2')[..16]}"], bench.Docker.Lines.Where(l => l.StartsWith("image rm")));
    }

    // ---- with docker

    private static Bench WithDocker(Action<DeployTarget, string[]>? before = null)
    {
        var runner = new DeployService();
        return new Bench(docker: (target, env, line, stop, argv) =>
        {
            before?.Invoke(target, argv);
            return runner.WithEnvironment(env).RunArgv(line, stop, argv);
        });
    }

    private static string Docker(params string[] argv)
    {
        var result = new DeployService().RunArgv(120_000, argv);
        Assert.True(result.Ok, string.Join(' ', argv) + ": " + result.Log);
        return result.Log.Trim();
    }

    private static async Task Built(Bench bench, ExternalApp app, string revision, string dockerfile)
    {
        bench.Enqueue(app, revision, dockerfile);
        var build = await bench.Ended(app, revision, seconds: 900);
        Assert.True(build.State == "succeeded", $"{build.Error}\n{build.Log}\n{string.Join('\n', bench.Log)}");
    }

    private static void NothingLeft(ExternalApp app)
    {
        var name = "name=axtest-" + app.Id[..12];
        Assert.Equal("", Docker("ps", "--all", "--quiet", "--filter", name));
        Assert.Equal("", Docker("network", "ls", "--quiet", "--filter", name));
        Assert.Equal("", Docker("volume", "ls", "--quiet", "--filter", name));
        Assert.Equal("", Docker("image", "ls", "--quiet", "--filter", $"label=aspireui.external={app.Id}"));
    }

    [Fact, Trait("Category", "Docker")]
    public async Task A_dockerfile_with_a_package_install_builds()
    {
        var builder = "";
        using var bench = WithDocker((_, argv) =>
        {
            if (argv is not ["buildx", "build", ..]) return;
            var name = argv[Array.IndexOf(argv, "--builder") + 1] + "-builder";
            builder = Docker("container", "inspect", "--format",
                "privileged={{.HostConfig.Privileged}} user={{.Config.User}} mounts={{range .Mounts}}{{.Type}}:{{.Destination}} {{end}}networks={{range $n, $_ := .NetworkSettings.Networks}}{{$n}} {{end}}", name);
        });
        var app = bench.App();
        try
        {
            await Built(bench, app, Revision('a'), """
                # syntax=docker/dockerfile:1
                FROM alpine:3.20
                RUN apk add --no-cache nodejs npm && mkdir /app && cd /app && npm init -y && npm install is-number@7.0.0
                CMD ["node", "-e", "console.log('is-number', require('/app/node_modules/is-number')(1))"]
                """);

            Assert.Equal($"privileged=false user=1000:1000 mounts=volume:/home/user/.local/share/buildkit networks=axtest-{app.Id[..12]}-build", builder);
            Assert.Equal("is-number true", Docker("run", "--rm", "--name", $"axtest-{app.Id[..12]}-run", bench.Store.GetBuild(app.Id, Revision('a'))!.Image!));
        }
        finally { await bench.Builder.Remove(app); }
        NothingLeft(app);
    }

    [Fact, Trait("Category", "Docker")]
    public async Task A_build_step_reaches_no_private_address()
    {
        using var bench = WithDocker();
        var app = bench.App();
        var web = $"axtest-{app.Id[..12]}-web";
        try
        {
            Docker("run", "--detach", "--name", web, "--network", "bridge", HostCapabilities.ProbeImage,
                "sh", "-c", "while true; do printf 'HTTP/1.0 200 OK\\r\\n\\r\\nhello' | nc -l -p 80; done");
            var address = Docker("container", "inspect", "--format", "{{(index .NetworkSettings.Networks \"bridge\").IPAddress}}", web);
            var host = Docker("network", "inspect", "--format", "{{(index .IPAM.Config 0).Gateway}}", "bridge");
            // It answers where nothing is in the way, so silence below means something.
            Assert.Equal("hello", Docker("run", "--rm", "--name", web + "-control", "--network", "bridge", HostCapabilities.ProbeImage, "wget", "-T", "5", "-qO-", $"http://{address}/"));

            var proxied = string.Join(' ', $"http://{address}/", $"http://{host}/", $"http://[::ffff:{address}]/", "http://169.254.169.254/", "http://localhost/",
                $"http://axtest-{app.Id[..12]}-proxy/", "http://example.com:8080/");
            await Built(bench, app, Revision('a'), $"""
                FROM {HostCapabilities.ProbeImage}
                RUN for t in {proxied}; do echo "proxied $t: $(wget -T 5 -O /dev/null $t 2>&1 | tail -1)"; done
                RUN unset HTTP_PROXY HTTPS_PROXY http_proxy https_proxy; for t in http://{address}/ http://{host}/ http://1.1.1.1/; do wget -T 5 -O /dev/null $t 2>/dev/null && echo "direct $t: reached" || echo "direct $t: no"; done
                RUN for a in {address} {host} 192.168.0.1 10.0.0.1; do echo "tunnel $a: $(printf "CONNECT $a:443 HTTP/1.1\r\nHost: $a:443\r\n\r\n" | nc -w 5 $(echo $HTTP_PROXY | sed 's,http://,,;s,:, ,') | head -1)"; done
                RUN wget -T 20 -O /dev/null http://example.com/ && echo "internet: $?"
                """);

            var log = bench.Store.GetBuild(app.Id, Revision('a'))!.Log;
            string[] Said(string what) => [.. log.Split('\n').Select(l => Regex.Match(l, $@"\A#\d+ [\d.]+ ({what}.*)").Groups[1].Value).Where(l => l.Length > 0)];
            Assert.Equal(7, Said("proxied ").Length);
            Assert.All(Said("proxied "), l => Assert.Contains("403 Forbidden", l));
            Assert.Equal(3, Said("direct ").Length);
            Assert.All(Said("direct "), l => Assert.EndsWith(": no", l));
            Assert.Equal(4, Said("tunnel ").Length);
            Assert.All(Said("tunnel "), l => Assert.Contains("403 Forbidden", l));
            Assert.Equal(["internet: 0"], Said("internet: "));
        }
        finally
        {
            Docker("rm", "--force", web);
            await bench.Builder.Remove(app);
        }
        NothingLeft(app);
    }

    [Fact, Trait("Category", "Docker")]
    public async Task Two_apps_share_no_build_cache()
    {
        using var bench = WithDocker();
        var (one, two) = (bench.App("one"), bench.App("two"));
        string Dockerfile(string step) => $"""
            FROM {HostCapabilities.ProbeImage}
            RUN --mount=type=cache,id=shared,target=/cache echo {step}; echo "found: $(cat /cache/mark 2>/dev/null)."; echo left-by-one >> /cache/mark
            """;
        string Found(ExternalApp app, char revision) =>
            Regex.Match(bench.Store.GetBuild(app.Id, Revision(revision))!.Log, @"(?m)^#\d+ [\d.]+ found: (.*)\.").Groups[1].Value;
        try
        {
            await Built(bench, one, Revision('a'), Dockerfile("1"));
            await Built(bench, one, Revision('b'), Dockerfile("2"));
            await Built(bench, two, Revision('a'), Dockerfile("3"));

            Assert.Equal(("", "left-by-one", ""), (Found(one, 'a'), Found(one, 'b'), Found(two, 'a')));
        }
        finally
        {
            await bench.Builder.Remove(one);
            await bench.Builder.Remove(two);
        }
        NothingLeft(one);
        NothingLeft(two);
    }
}

[Collection("ServerIntegration")]
public class ExternalAppBuildEndpointTests(ExternalAppFactory f) : IClassFixture<ExternalAppFactory>
{
    private static readonly string Revision = new('a', 64);

    private (ExternalToken Token, HttpClient Client) Caller(ExternalAppLimits? limits = null)
    {
        var (token, secret) = f.Services.GetRequiredService<ExternalAppStore>().CreateToken("builds", limits ?? new(), [], null);
        var client = f.CreateClient();
        client.DefaultRequestHeaders.Add("X-AspireUI-Token", secret);
        return (token, client);
    }

    private static ByteArrayContent Zip(int bytes = 10, string type = "application/zip", string name = "Dockerfile")
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open()) entry.Write(new byte[bytes]);
        return new ByteArrayContent(stream.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue(type) } };
    }

    private static async Task<JsonElement> Expect(HttpStatusCode status, HttpResponseMessage response)
    {
        Assert.Equal(status, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task A_project_is_uploaded_built_read_and_removed()
    {
        var (token, client) = Caller();
        (await client.PutAsJsonAsync("/api/external/apps/app-1", new { name = "Orders", owner = "kim" })).EnsureSuccessStatusCode();
        var id = f.Services.GetRequiredService<ExternalAppStore>().Find(token.Id, "app-1")!.Id;
        f.Builds.Build = (_, line, _) => { line("#1 one"); line("#2 two"); line("#3 three"); return new(true, ""); };
        const string route = "/api/external/apps/app-1/builds/";

        var build = await Expect(HttpStatusCode.Accepted, await client.PostAsync(route + Revision, Zip()));
        Assert.Equal(["revision", "state", "error", "log", "createdAt", "finishedAt"], build.EnumerateObject().Select(p => p.Name));
        for (var i = 0; i < 500 && build.GetProperty("state").GetString() != "succeeded"; i++, await Task.Delay(20))
            build = await client.GetFromJsonAsync<JsonElement>(route + Revision);
        Assert.Equal("#1 one\n#2 two\n#3 three\n", build.GetProperty("log").GetString());
        Assert.Equal("#2 two\n#3 three", (await client.GetFromJsonAsync<JsonElement>(route + Revision + "?tail=2")).GetProperty("log").GetString());
        Assert.DoesNotContain(id, build.GetRawText());
        // The build that is there: what is sent with it is not even looked at.
        Assert.Equal("succeeded", (await Expect(HttpStatusCode.Accepted, await client.PostAsync(route + Revision, null))).GetProperty("state").GetString());

        var (_, stranger) = Caller();
        await Expect(HttpStatusCode.NotFound, await stranger.GetAsync(route + Revision));
        await Expect(HttpStatusCode.NotFound, await stranger.PostAsync(route + Revision, Zip()));
        await Expect(HttpStatusCode.NotFound, await client.GetAsync(route + new string('b', 64)));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/external/apps/app-1")).StatusCode);
        Assert.Contains($"volume rm --force axtest-{id[..12]}-cache", f.Builds.Lines);
        await Expect(HttpStatusCode.NotFound, await client.GetAsync(route + Revision));
    }

    [Fact]
    public async Task An_app_is_kept_until_its_docker_host_removed_everything()
    {
        var (token, client) = Caller();
        (await client.PutAsJsonAsync("/api/external/apps/app-1", new { name = "Orders", owner = "kim" })).EnsureSuccessStatusCode();
        var store = f.Services.GetRequiredService<ExternalAppStore>();
        var id = store.Find(token.Id, "app-1")!.Id;
        store.SaveBuild(new(id, Revision, "succeeded", "log", "image", null, "now", "now"));

        f.Builds.Unreachable = true;
        try
        {
            var answer = await Expect(HttpStatusCode.ServiceUnavailable, await client.DeleteAsync("/api/external/apps/app-1"));
            Assert.Equal("external.not_ready", answer.GetProperty("code").GetString());
            Assert.DoesNotContain("10.1.2.3", answer.GetRawText());
            Assert.NotNull(store.Find(token.Id, "app-1"));
            Assert.Single(store.ListBuilds(id));
        }
        finally { f.Builds.Unreachable = false; }

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/external/apps/app-1")).StatusCode);
        Assert.Null(store.Find(token.Id, "app-1"));
        Assert.Empty(store.ListBuilds(id));
        Assert.Contains($"volume rm --force axtest-{id[..12]}-cache", f.Builds.Lines);
        Assert.Contains("image rm --force id1 id2", f.Builds.Lines);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/external/apps/app-1")).StatusCode);
    }

    [Fact]
    public async Task What_is_no_archive_for_a_build_is_refused()
    {
        var (token, client) = Caller(new ExternalAppLimits(ContextMb: 1));
        (await client.PutAsJsonAsync("/api/external/apps/app-1", new { name = "Orders", owner = "kim" })).EnsureSuccessStatusCode();
        async Task Refused(string reason, string revision, HttpContent? body, string query = "")
        {
            var answer = await Expect(HttpStatusCode.UnprocessableEntity, await client.PostAsync($"/api/external/apps/app-1/builds/{revision}{query}", body));
            Assert.Equal("external.invalid", answer.GetProperty("code").GetString());
            Assert.Contains(reason, answer.GetProperty("message").GetString());
        }

        await Refused("64 hexadecimal", "latest", Zip());
        await Refused("application/zip", Revision, Zip(type: "application/json"));
        await Refused("application/zip", Revision, null);
        await Refused("not a ZIP", Revision, new ByteArrayContent(new byte[9]) { Headers = { ContentType = new("application/zip") } });
        await Refused("named Dockerfile", Revision, Zip(name: "readme"));
        await Refused("larger than the 1 MB", Revision, Zip(bytes: 2_000_000));
        // Without a length that could be believed.
        var chunked = new StreamContent(new Endless(3_000_000)) { Headers = { ContentType = new("application/zip") } };
        await Refused("larger than the 1 MB", Revision, chunked);
        var folder = Path.Combine(f.WorkspaceDir, "_external", f.Services.GetRequiredService<ExternalAppStore>().Find(token.Id, "app-1")!.Id);
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    private sealed class Endless(int length) : Stream
    {
        private int _left = length;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) { var n = Math.Min(count, _left); _left -= n; return n; }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
