using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AspireUI.Server.Models;

namespace AspireUI.Server.Services.ExternalApps;

/// <summary>Runs docker for a target until it ends or is stopped. With <paramref name="line"/> the output goes there and not into the result.</summary>
public delegate DeployResult ExternalDocker(DeployTarget target, IReadOnlyDictionary<string, string> env, Action<string>? line,
    CancellationToken stop, string[] argv);

/// <summary>
/// Builds the image of an uploaded project. Nothing of the project runs on this server: its Dockerfile is
/// built by BuildKit in a container without root rights on the host, in an isolated network whose only way
/// out is a proxy that knows the internet and no private address. One build at a time; the tokens take turns.
/// </summary>
public class ExternalAppBuilder
{
    public const string NamePrefix = "ax";

    /// <summary>On everything a build leaves on the Docker host, with the id of the app.</summary>
    public const string Label = "aspireui.external";

    public const string BuilderImage = "moby/buildkit:v0.35.2-rootless@sha256:0d706fe3ed5604c894881c3c2b15a15f786f90520c3e40d3954b93c03db52585";
    public const string ProxyImage = "ubuntu/squid:7.2-26.04_stable@sha256:d7071432c0d1966bbae3ca2663a26392acbd98d7472a3fbc6147d9da5e5e652f";

    /// <summary>
    /// What BuildKit needs to run without being privileged (docs/rootless.md of BuildKit): the calls that make
    /// user namespaces and mounts, and an unmasked /proc, which every build step gets one of its own from.
    /// The two capabilities are for newuidmap; nothing else is left.
    /// </summary>
    public static readonly string[] Rootless =
    [
        "--cap-drop", "ALL", "--cap-add", "SETUID", "--cap-add", "SETGID", "--security-opt", "seccomp=unconfined",
        "--security-opt", "apparmor=unconfined", "--security-opt", "systempaths=unconfined",
    ];

    public const string Restarted = "AspireUI was restarted. Build again.";
    private const string Stopped = "The build was stopped, because its app is to be removed.";

    private const int Megabyte = 1024 * 1024;
    private const int LogLength = 200 * 1024;
    private const int MaxUnfinished = 3;
    private const int GoodToKeep = 3;
    private const int FailedToKeep = 10;
    private const string BuildNetwork = "build";   // in the records of the addresses
    private const int UnreadToEnd = 3;   // questions for space in a row without an answer
    private static readonly TimeSpan CommandTime = TimeSpan.FromMinutes(10);   // the first one pulls an image
    internal static readonly TimeSpan CleanTime = TimeSpan.FromSeconds(30);   // somebody waits for a removal

    // `dst` decides on the address a name resolves to, and refuses a name when any of its addresses is private.
    // The time to live of an answer is longer than a build and the proxy is a new one for each: the address that
    // was checked is the one that is connected to, whatever the name server says a second later. A name without an
    // address matches no `dst` at all, so only what `resolved` matches is let through.
    private const string ProxyConfig = """
        http_port 3128
        acl plain port 80
        acl tls port 443
        acl private dst 0.0.0.0/8 10.0.0.0/8 100.64.0.0/10 127.0.0.0/8 169.254.0.0/16 172.16.0.0/12 192.0.0.0/24 192.168.0.0/16 198.18.0.0/15 224.0.0.0/3
        acl private dst ::/128 ::1/128 64:ff9b::/96 64:ff9b:1::/48 100::/64 2001::/32 2002::/16 fc00::/7 fe80::/10 fec0::/10 ff00::/8
        acl resolved dst all
        http_access deny manager
        http_access deny CONNECT !tls
        http_access deny !CONNECT !plain
        http_access deny private
        http_access allow resolved
        http_access deny all
        positive_dns_ttl 25 hours
        negative_dns_ttl 24 hours
        cache deny all
        access_log none
        cache_log /dev/null
        pid_filename none
        pinger_enable off
        coredump_dir /tmp
        max_filedescriptors 4096
        visible_hostname proxy
        """;

    // A "# syntax=" line names an image that translates the Dockerfile: only the official one.
    private const string BuilderConfig = """
        [worker.oci]
          gc = true
          reservedSpace = "100MB"
          maxUsedSpace = "2GB"
        [frontend."gateway.v0"]
          enabled = true
          allowedRepositories = ["docker/dockerfile"]
        """;

    private sealed class Job(ExternalApp app, ExternalToken token, string directory, ExternalBuild build)
    {
        public ExternalApp App => app;
        public ExternalToken Token => token;
        public string Directory => directory;
        public ExternalBuild Build { get; set; } = build;
        public bool Started { get; set; }
        public CancellationTokenSource Stop { get; } = new();
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly record struct Names(string App, string Prefix)
    {
        public string Base { get; } = Prefix + App[..12];
        public string Builder => Base + "-builder";
        public string Proxy => Base + "-proxy";
        public string Network => Base + "-build";
        public string Cache => Base + "-cache";
        // The whole revision: two that begin alike must not overwrite each other's image.
        public string Image(string revision) => $"{Base}:{revision}";
    }

    private readonly ExternalAppStore _store;
    private readonly Func<string?, DeployTarget?> _targets;
    private readonly ExternalDocker _docker;
    private readonly string _root, _prefix, _proxyConfig;
    private readonly TimeSpan _minute;
    private readonly Action<string> _log;
    private readonly Lock _gate = new();
    private readonly List<Job> _jobs = [];
    private readonly Dictionary<string, long> _turns = [];   // of a token: when it was last built for, by the count of builds
    private long _turn;
    private readonly Dictionary<string, int> _uploads = [];
    private Task _queue = Task.CompletedTask;

    /// <param name="targets">The Docker host of a token's target id; null when it is gone.</param>
    /// <param name="root">A folder of its own: it is emptied at the start.</param>
    /// <param name="refused">More ranges a build may not reach, from <see cref="ExternalAppNetworks.Refused"/>.</param>
    public ExternalAppBuilder(ExternalAppStore store, Func<string?, DeployTarget?> targets, ExternalDocker docker, string root,
        string namePrefix = NamePrefix, TimeSpan? minute = null, Action<string>? log = null, IReadOnlyList<string>? refused = null)
    {
        (_store, _targets, _docker, _root, _prefix) = (store, targets, docker, Path.GetFullPath(root), namePrefix);
        _minute = minute ?? TimeSpan.FromMinutes(1);
        _log = log ?? Console.Error.WriteLine;
        _proxyConfig = ProxyConfig.ReplaceLineEndings("\n").Replace("acl resolved ", string.Concat((refused ?? []).Select(r => $"acl private dst {r}\n")) + "acl resolved ");
    }

    public ExternalAppBuilder(ExternalAppStore store, TargetService targets, string root, string namePrefix = NamePrefix, IReadOnlyList<string>? refused = null)
        : this(store, targets.Find, targets.Docker, root, namePrefix, refused: refused) { }

    // ---- the archive

    /// <summary>Takes an upload and unpacks it into a folder for <see cref="Enqueue"/>, or says what is wrong with it.</summary>
    public async Task<(string? Directory, string? Problem)> Receive(ExternalApp app, Stream body, int maxMb, CancellationToken stop)
    {
        var directory = Path.Combine(_root, app.Id, Guid.NewGuid().ToString("n"));
        var upload = directory + ".zip";
        var good = false;
        try
        {
            Directory.CreateDirectory(directory);
            await using var zip = new FileStream(upload, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
            var buffer = new byte[81920];
            for (int read; (read = await body.ReadAsync(buffer, stop)) > 0;)
            {
                if (zip.Length + read > (long)maxMb * Megabyte) return (null, ExternalAppArchive.TooLarge(maxMb));
                await zip.WriteAsync(buffer.AsMemory(0, read), stop);
            }
            zip.Position = 0;
            var problem = ExternalAppArchive.Unpack(zip, directory, maxMb, _log);
            good = problem is null;
            return (good ? directory : null, problem);
        }
        catch (IOException e) when (ExternalAppArchive.IsDiskFull(e))
        {
            _log($"external apps: an archive could not be stored: {e.Message}");
            throw new ExternalAppRefused(StatusCodes.Status503ServiceUnavailable, "external.not_ready", "This server has no space left for the archive.");
        }
        finally { if (!good) Discard(directory); }
    }

    // ---- the queue

    /// <summary>
    /// A place for an upload among the unfinished builds of an app, until it is given back; refused when all are taken.
    /// </summary>
    public IDisposable TakePlace(string appId)
    {
        lock (_gate)
        {
            var uploads = _uploads.GetValueOrDefault(appId);
            if (Unfinished(appId) + uploads >= MaxUnfinished) throw Full();
            _uploads[appId] = uploads + 1;
            return new Place(() =>
            {
                lock (_gate) if (--_uploads[appId] == 0) _uploads.Remove(appId);
            });
        }
    }

    private sealed class Place(Action giveBack) : IDisposable
    {
        private Action? _giveBack = giveBack;
        public void Dispose() => Interlocked.Exchange(ref _giveBack, null)?.Invoke();
    }

    private int Unfinished(string appId) => _jobs.Count(j => j.App.Id == appId);

    private static ExternalAppRefused Full() =>
        new(StatusCodes.Status409Conflict, "external.limit", "Other builds of this app are waiting. Try again when one has ended.");

    /// <summary>Why the Docker host of a token has no room for a build, or null. Also when it cannot be asked.</summary>
    public string? SpaceProblem(ExternalToken token, CancellationToken stop) =>
        _targets(token.TargetId) is { } target ? ExternalAppDisk.Problem(_docker, target, _prefix, stop) : "The Docker host of this token does not exist.";

    /// <summary>
    /// The build of a revision: the one that is there, unless it failed, or a new one at the end of the queue.
    /// Null when the app is gone, and refused when too many wait. The folder belongs to the build from here on and is removed with it.
    /// </summary>
    public ExternalBuild? Enqueue(ExternalApp app, ExternalToken token, string revision, string directory)
    {
        lock (_gate)
        {
            try { _store.RequireValid(token); }
            catch (ExternalAppRefused) { Discard(directory); throw; }
            if (_store.GetBuild(app.Id, revision) is { State: not "failed" } there) { Discard(directory); return there; }
            if (Unfinished(app.Id) >= MaxUnfinished) { Discard(directory); throw Full(); }
            var build = new ExternalBuild(app.Id, revision, "queued", "", null, null, Now(), null);
            if (!_store.SaveBuild(build)) { Discard(directory); return null; }
            var job = new Job(app, token, directory, build);
            _jobs.Add(job);
            Next(() => { if (NextJob() is { } next) Work(next); });
            return build;
        }
    }

    /// <summary>
    /// Fails what was waiting or running when the server stopped: the uploads are gone with it. To be called
    /// once at the start. What such a build left on a Docker host is removed before the first new one.
    /// </summary>
    public void Recover()
    {
        foreach (var app in _store.ListAllApps())
        {
            var cut = _store.ListBuilds(app.Id).Where(b => b.State is "queued" or "running").ToList();
            foreach (var build in cut.Select(b => _store.GetBuild(b.AppId, b.Revision)!)) _store.SaveBuild(build with { State = "failed", Error = Restarted, FinishedAt = Now() });
            if (cut.Count > 0 && _targets(_store.FindToken(app.TokenId)?.TargetId) is { } target)
                lock (_gate) Next(() =>
                {
                    var names = new Names(app.Id, _prefix);
                    StopBuilder(target, names);
                    // Nobody measured what the build that ran left in its cache.
                    if (cut.Any(b => b.State == "running")) Clean(target, names, "volume", "rm", "--force", names.Cache);
                });
        }
        Discard(_root);
    }

    /// <summary>
    /// Ends the builds of an app and removes what they left: builder, proxy, network, cache, images and folder.
    /// False when something may still be on the Docker host: the app's records have to stay then, nothing else
    /// names what is left. What is gone already is no failure.
    /// </summary>
    public async Task<bool> Remove(ExternalApp app)
    {
        List<Job> running;
        lock (_gate)
        {
            foreach (var job in _jobs.Where(j => j.App.Id == app.Id)) job.Stop.Cancel();
            running = [.. _jobs.Where(j => j.App.Id == app.Id && j.Started)];
            // The app may stay, when its removal fails: then a revision that only waited can be sent again at once.
            foreach (var job in _jobs.Where(j => j.App.Id == app.Id && !j.Started))
                _store.SaveBuild(job.Build with { State = "failed", Error = Stopped, FinishedAt = Now() });
            _jobs.RemoveAll(j => j.App.Id == app.Id && !j.Started);
        }
        foreach (var job in running) await job.Done.Task;   // it removes its containers itself, and would make new ones behind our back
        return await Task.Run(() => RemoveAll(app));
    }

    private void Next(Action work) =>
        _queue = _queue.ContinueWith(_ =>
        {
            try { work(); }
            catch (Exception e) { _log($"external apps: {e.Message}"); }
        }, CancellationToken.None, TaskContinuationOptions.LongRunning, TaskScheduler.Default);

    // The tokens take turns: the first build of the one that waits longest since its last. Null when what waited was removed.
    private Job? NextJob()
    {
        lock (_gate)
        {
            var next = _jobs.Where(j => !j.Started).MinBy(j => _turns.GetValueOrDefault(j.Token.Id));   // the first of those that are equal
            if (next is null) return null;
            next.Started = true;
            _turns[next.Token.Id] = ++_turn;
            return next;
        }
    }

    private void Work(Job job)
    {
        try
        {
            job.Build = job.Build with { State = "running" };
            if (!_store.SaveBuild(job.Build)) return;

            var log = new BuildLog(text =>
            {
                // On a timer, where nobody would catch it and the server would end.
                try { _store.SaveBuild(job.Build with { Log = text }); }
                catch (Exception e) { _log($"external apps: the log of build {job.App.Id} could not be written: {e.Message}"); }
            });
            string? error;
            var second = TimeSpan.FromSeconds(1);
            using var written = new Timer(_ => log.Save(), null, second, second);
            try { error = Build(job, log); }
            catch (Exception e)
            {
                _log($"external apps: build {job.App.Id}: {e.Message}");
                error = "The build could not be run on this server.";
            }
            var target = _targets(job.Token.TargetId);
            var image = new Names(job.App.Id, _prefix).Image(job.Build.Revision);
            // Also after a build that was stopped: its image may have arrived just before.
            if (error is not null && target is not null) Run(target, CleanTime, default, "image", "rm", "--force", image);
            job.Build = job.Build with
            {
                State = error is null ? "succeeded" : "failed", Error = error, Image = error is null ? image : null,
                Log = log.Close(), FinishedAt = Now(),
            };
            if (!_store.SaveBuild(job.Build)) RemoveAll(job.App);   // deleted while it was built
            else if (target is not null) Prune(target, job.App);
        }
        finally
        {
            Discard(job.Directory);
            lock (_gate) _jobs.Remove(job);
            job.Done.SetResult();
        }
    }

    // ---- a build

    private string? Build(Job job, BuildLog log)
    {
        if (_targets(job.Token.TargetId) is not { } target) return "The Docker host of this token does not exist.";
        var (names, limits, stop) = (new Names(job.App.Id, _prefix), job.Token.Limits, job.Stop.Token);
        var image = names.Image(job.Build.Revision);
        string NotStarted(string what, DeployResult result)
        {
            _log($"external apps: build {names.Base}: {what}: {result.Log}");
            return stop.IsCancellationRequested ? Stopped
                : what == ExternalAppNetworks.NoAddresses ? what : "The builder could not be started on the Docker host.";
        }

        // Without the settings of whoever runs this server: they hold the sign-ins to registries, and a FROM of a
        // stranger would pull with them. The entry for no registry keeps docker from looking for a keychain.
        // The host it would have chosen by those settings is asked for before and given by name.
        var host = Run(target, stop, "context", "inspect", "--format", "{{.Endpoints.docker.Host}}");
        if (!host.Ok) return NotStarted("host", host);
        var settings = Path.Combine(_root, "docker");
        Discard(settings);
        Directory.CreateDirectory(settings);
        var own = Environment.GetEnvironmentVariable("DOCKER_CONFIG") is { Length: > 0 } set
            ? set : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker");
        File.WriteAllText(Path.Combine(settings, "config.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["auths"] = new Dictionary<string, object> { ["none.invalid"] = new { } },
            ["cliPluginsExtraDirs"] = new[] { Path.Combine(own, "cli-plugins") },
        }));
        var env = new Dictionary<string, string>
        {
            ["DOCKER_HOST"] = host.Log.Trim(),
            ["DOCKER_CONFIG"] = settings,
            ["BUILDX_CONFIG"] = Path.Combine(settings, "buildx"),
            // buildx asks git about the folder, and git runs what the settings of a repository in it say.
            ["BUILDX_GIT_INFO"] = "0", ["BUILDX_GIT_LABELS"] = "0",
            // Otherwise buildx fetches the token of a registry from here, from whatever address that registry names.
            ["BUILDKIT_NO_CLIENT_TOKEN"] = "1",
        };

        if (ExternalAppDisk.Problem(_docker, target, _prefix, stop) is { } full) return stop.IsCancellationRequested ? Stopped : full;
        StopBuilder(target, names);
        var small = false;
        try
        {
            if (StartBuilder(target, names, job.App.Id, stop, out var proxy) is { } failed) return NotStarted(failed.What, failed.Result);
            using var time = CancellationTokenSource.CreateLinkedTokenSource(stop);
            time.CancelAfter(limits.BuildMinutes * _minute);
            var created = _docker(target, env, null, time.Token, ["buildx", "create", "--name", names.Base, "--driver", "remote", "docker-container://" + names.Builder]);
            if (!created.Ok) return NotStarted("buildx create", created);

            var other = new Queue<string>();
            var daemon = Uri.TryCreate(env["DOCKER_HOST"], UriKind.Absolute, out var uri) && uri is { Scheme: "tcp" or "ssh", Host.Length: > 0 } ? uri.Host : null;
            using var room = new Watch(this, target, time.Token);
            var built = _docker(target, env, line =>
            {
                if (daemon is not null) line = line.Replace(daemon, "docker-host", StringComparison.OrdinalIgnoreCase);
                // The start of our id is in the name of the image, which the build says too.
                if (IsOfTheBuild(line)) { log.Add(line.Replace(names.Base, "app", StringComparison.Ordinal)); return; }
                lock (other) { other.Enqueue(line); if (other.Count > 20) other.Dequeue(); }
            }, room.Token,
            [
                "buildx", "build", "--builder", names.Base, "--progress", "plain", "--load", "--provenance=false", "--sbom=false",
                "--label", $"{Label}={job.App.Id}", "--build-arg", "HTTP_PROXY=" + proxy, "--build-arg", "HTTPS_PROXY=" + proxy,
                "-t", image, job.Directory,
            ]);
            // Read once: the time goes on while the cache is cleaned up, and that is not the build's.
            var ended = room.End();
            if (built.Ok) ended = null;
            var late = !built.Ok && ended is null && time.IsCancellationRequested;
            if (stop.IsCancellationRequested) return Stopped;
            // BuildKit cleans up a minute after a build, and by then this one is gone.
            small = !late && ended is null
                && Run(target, stop, "exec", names.Builder, "buildctl", "prune", "--keep-storage", "2000").Ok;
            if (ended is not null) return ended;
            if (late) return $"The build took longer than the {limits.BuildMinutes} minutes this token allows.";
            if (!built.Ok)
            {
                lock (other) _log($"external apps: build {names.Base}: {string.Join(" | ", other)} {built.Log}");
                return "The build failed. Its log says why.";
            }
        }
        finally
        {
            StopBuilder(target, names);
            // A cache that was not brought below its limit does not stay.
            if (!small) Clean(target, names, "volume", "rm", "--force", names.Cache);
        }

        return ImageProblem(Run(target, stop, "image", "inspect", "--format", "{{.Size}} {{json .Config.Volumes}}", image), limits.ImageMb);
    }

    /// <summary>Asks for the free space while a build runs, and ends the build when there is too little of it.</summary>
    private sealed class Watch : IDisposable
    {
        private readonly CancellationTokenSource _build, _over = new();
        private readonly Task<string?> _watching;

        public Watch(ExternalAppBuilder builder, DeployTarget target, CancellationToken build)
        {
            _build = CancellationTokenSource.CreateLinkedTokenSource(build);
            _watching = Task.Factory.StartNew(() =>
            {
                for (var unread = 0; !_over.Token.WaitHandle.WaitOne(builder._minute / 6);)
                {
                    long? free;
                    try { free = ExternalAppDisk.FreeMb(builder._docker, target, builder._prefix, _over.Token); }
                    catch (Exception e) when (e is not OutOfMemoryException) { free = null; }
                    if (_over.IsCancellationRequested) break;
                    if (free >= ExternalAppDisk.FloorMb) { unread = 0; continue; }
                    if (free is null && ++unread < UnreadToEnd) continue;
                    _build.Cancel();
                    return free is null ? "The free space of the Docker host could not be read during the build." : "The Docker host ran out of space during the build.";
                }
                return null;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        public CancellationToken Token => _build.Token;

        /// <summary>Why the build was ended, or null.</summary>
        public string? End()
        {
            _over.Cancel();
            return _watching.GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            End();
            _build.Dispose();
            _over.Dispose();
        }
    }

    // buildx speaks for itself too, about the Docker host and this server ("#0" among it); only what BuildKit says
    // is of the build: its steps, and after an error the lines of the Dockerfile it is about (solver/errdefs/source.go).
    private static bool IsOfTheBuild(string line) =>
        Regex.IsMatch(line, @"\A(#[1-9]\d* |Dockerfile:\d+\z|-{20}\z| *\d+ \| )") || line.Contains("failed to solve:");

    // Two containers in an isolated network, made anew for each build: the builder, which is only there, and the
    // proxy, which has a leg in the ordinary network too. Settings travel as values, because a file of this
    // server cannot be mounted on a remote Docker host. What did not work, or null.
    private (string What, DeployResult Result)? StartBuilder(DeployTarget target, Names names, string appId, CancellationToken stop, out string proxy)
    {
        proxy = "";
        var label = $"{Label}={appId}";
        var others = new List<IPNetwork>();
        for (var tries = 1; ; tries++)
        {
            if (_store.Subnets(appId, [BuildNetwork], others, out _) is not [var subnet]) return (ExternalAppNetworks.NoAddresses, new(false, "the range is used up"));
            var network = Run(target, stop, "network", "create", "--internal", "--ipv6=false", "--opt", ExternalAppProbe.IsolatedNetwork, "--subnet", subnet, "--label", label, names.Network);
            if (network.Ok) break;
            if (!ExternalAppNetworks.IsRefusal(network.Log)) return ("network", network);
            if (tries == 4) return (ExternalAppNetworks.NoAddresses, network);
            others = [.. ExternalAppNetworks.InUse(argv => Run(target, CleanTime, stop, argv)), .. others, IPNetwork.Parse(subnet)];
            _store.FreeSubnets(appId, BuildNetwork);
        }

        // In three steps: docker takes no network of our own together with "bridge" in one command.
        var squid = Run(target, stop, "create", "--name", names.Proxy, "--label", label, "--network", names.Network,
            "--user", "proxy", "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--read-only", "--tmpfs", "/tmp:size=16m",
            "--memory", "256m", "--memory-swap", "256m", "--pids-limit", "64", "--ulimit", "nofile=4096:4096",
            "--env", "CONFIG=" + _proxyConfig, "--entrypoint", "sh", ProxyImage,
            "-c", "printf '%s\\n' \"$CONFIG\" > /tmp/squid.conf && exec /usr/sbin/squid-gnutls -N -d 1 -f /tmp/squid.conf");
        if (squid.Ok) squid = Run(target, stop, "network", "connect", "bridge", names.Proxy);
        if (squid.Ok) squid = Run(target, stop, "start", names.Proxy);
        if (!squid.Ok) return ("proxy", squid);
        var found = Run(target, stop, "container", "inspect", "--format", $"{{{{(index .NetworkSettings.Networks \"{names.Network}\").IPAddress}}}}", names.Proxy);
        if (!found.Ok || !IPAddress.TryParse(found.Log.Trim(), out var address)) return ("address of the proxy", found);
        proxy = $"http://{address}:3128";

        // ponytail: 2 GB, 2 CPUs and 2 GB of kept cache for every build, limits of the token when someone needs others.
        // What a step writes to the disk while it runs has no limit but the time and the free space, see Watch: docker has
        // none for a volume.
        var builder = Run(target, stop, ["run", "--detach", "--name", names.Builder, "--label", label, "--network", names.Network, .. Rootless,
            "--memory", "2g", "--memory-swap", "2g", "--cpu-quota", "200000", "--pids-limit", "2048",
            "--volume", names.Cache + ":/home/user/.local/share/buildkit", "--env", "HTTP_PROXY=" + proxy, "--env", "HTTPS_PROXY=" + proxy,
            "--env", "CONFIG=" + BuilderConfig.ReplaceLineEndings("\n"), "--entrypoint", "sh", BuilderImage,
            "-c", "printf '%s\\n' \"$CONFIG\" > /tmp/buildkitd.toml && exec rootlesskit buildkitd --config /tmp/buildkitd.toml"]);
        if (!builder.Ok) return ("builder", builder);

        var ready = Run(target, stop, "exec", names.Builder, "sh", "-c",
            $"for i in $(seq 60); do buildctl debug workers >/dev/null 2>&1 && nc -z {address} 3128 && exit 0; sleep 1; done; exit 1");
        if (ready.Ok) return null;
        return ("start", ready with { Log = Run(target, stop, "logs", "--tail", "20", names.Builder).Log + Run(target, stop, "logs", "--tail", "20", names.Proxy).Log });
    }

    // Nothing of a builder stands around between two builds but its cache. Its network goes back with the addresses.
    private bool StopBuilder(DeployTarget target, Names names)
    {
        var containers = Clean(target, names, "rm", "--force", "--volumes", names.Builder, names.Proxy);
        var network = Clean(target, names, "network", "rm", "--force", names.Network);
        if (network) _store.FreeSubnets(names.App, BuildNetwork);
        return containers && network;
    }

    private bool Clean(DeployTarget target, Names names, params string[] argv)
    {
        var result = Run(target, CleanTime, default, argv);
        if (!result.Ok) _log($"external apps: {names.Base}: {argv[0]} left something behind: {result.Log}");
        return result.Ok;
    }

    private bool RemoveAll(ExternalApp app)
    {
        Discard(Path.Combine(_root, app.Id));
        var names = new Names(app.Id, _prefix);
        if (_targets(_store.FindToken(app.TokenId)?.TargetId) is not { } target)
        {
            _log($"external apps: {names.Base}: its Docker host does not exist any more, nothing was removed there");
            return false;
        }
        // Asked first: a host that does not answer this removes nothing.
        var images = Run(target, CleanTime, default, "image", "ls", "--quiet", "--filter", $"label={Label}={app.Id}");
        if (!images.Ok)
        {
            _log($"external apps: {names.Base}: nothing was removed: {images.Log}");
            return false;
        }
        var ids = images.Log.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
        return StopBuilder(target, names)
            & Clean(target, names, "volume", "rm", "--force", names.Cache)
            & (ids.Length == 0 || Clean(target, names, ["image", "rm", "--force", .. ids]));
    }

    // The images that can still be asked for stay: of an environment, of the revisions to keep, and the newest good ones.
    private void Prune(DeployTarget target, ExternalApp app)
    {
        var builds = _store.ListBuilds(app.Id);
        var keep = _store.ListEnvironments(app.Id).SelectMany(e => new[] { e.Revision, e.Spec.Revision, e.Good?.Spec.Revision ?? "" })
            .Concat(_store.Find(app.TokenId, app.ExternalId)?.Keep ?? app.Keep)
            .Concat(builds.Where(b => b.State == "succeeded").Take(GoodToKeep).Select(b => b.Revision)).ToHashSet();
        foreach (var old in builds.Where(b => b.State == "succeeded" && !keep.Contains(b.Revision)))
        {
            var removed = Run(target, CleanTime, default, "image", "rm", old.Image!);
            if (removed.Ok || removed.Log.Contains("No such image", StringComparison.OrdinalIgnoreCase)) _store.DeleteBuild(app.Id, old.Revision);
            else _log($"external apps: {old.Image} could not be removed: {removed.Log}");
        }
        foreach (var old in builds.Where(b => b.State == "failed").Skip(FailedToKeep)) _store.DeleteBuild(app.Id, old.Revision);
    }

    private DeployResult Run(DeployTarget target, CancellationToken stop, params string[] argv) => Run(target, CommandTime, stop, argv);

    private DeployResult Run(DeployTarget target, TimeSpan limit, CancellationToken stop, params string[] argv)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(stop);
        time.CancelAfter(limit);
        return _docker(target, new Dictionary<string, string>(), null, time.Token, argv);
    }

    /// <summary>The end of a log, written down when there is something new.</summary>
    private sealed class BuildLog(Action<string> save)
    {
        private readonly StringBuilder _text = new();
        private bool _new, _closed;

        public void Add(string line)
        {
            lock (_text)
            {
                if (_closed) return;
                _text.Append(line).Append('\n');
                if (_text.Length > LogLength) _text.Remove(0, _text.Length - LogLength);
                _new = true;
            }
        }

        public void Save()
        {
            lock (_text)
            {
                if (!_new || _closed) return;
                _new = false;
                save(_text.ToString());
            }
        }

        public string Close()
        {
            lock (_text) { _closed = true; return _text.ToString(); }
        }
    }

    private void Discard(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log($"external apps: {directory} could not be removed: {e.Message}"); }
    }

    private static string? ImageProblem(DeployResult inspected, int maxMb)
    {
        var parts = inspected.Log.Trim().Split(' ', 2);
        if (!inspected.Ok || parts.Length < 2 || !long.TryParse(parts[0], out var size)) return "The image of the build could not be read.";
        if (size > (long)maxMb * Megabyte) return $"The image has {size / Megabyte} MB, and this token allows {maxMb} MB.";
        var volumes = JsonSerializer.Deserialize<Dictionary<string, object>?>(parts[1]) ?? [];
        return volumes.Keys.All(v => v.TrimEnd('/') == "/data") ? null
            : "The image declares a volume of its own. The only folder that is kept is /data: remove the other VOLUME, also from the base image.";
    }

    private static string Now() => DateTime.UtcNow.ToString("O");
}
