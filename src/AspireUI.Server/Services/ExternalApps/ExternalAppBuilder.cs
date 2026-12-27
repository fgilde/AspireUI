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
/// out is a proxy that knows the internet and no private address. One build at a time, in order.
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
    private const int MaxEntries = 10_000;
    private const int MaxPath = 260;
    private const int MaxUnfinished = 3;
    private const int GoodToKeep = 3;
    private const int FailedToKeep = 10;
    private static readonly TimeSpan CommandTime = TimeSpan.FromMinutes(10);   // the first one pulls an image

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
        public string Image(string revision) => $"{Base}:{revision[..16]}";
    }

    private readonly ExternalAppStore _store;
    private readonly Func<string?, DeployTarget?> _targets;
    private readonly ExternalDocker _docker;
    private readonly string _root, _prefix;
    private readonly TimeSpan _minute;
    private readonly Action<string> _log;
    private readonly Lock _gate = new();
    private readonly List<Job> _jobs = [];
    private Task _queue = Task.CompletedTask;

    /// <param name="targets">The Docker host of a token's target id; null when it is gone.</param>
    /// <param name="root">A folder of its own: it is emptied at the start.</param>
    public ExternalAppBuilder(ExternalAppStore store, Func<string?, DeployTarget?> targets, ExternalDocker docker, string root,
        string namePrefix = NamePrefix, TimeSpan? minute = null, Action<string>? log = null)
    {
        (_store, _targets, _docker, _root, _prefix) = (store, targets, docker, Path.GetFullPath(root), namePrefix);
        _minute = minute ?? TimeSpan.FromMinutes(1);
        _log = log ?? Console.Error.WriteLine;
    }

    public ExternalAppBuilder(ExternalAppStore store, TargetService targets, string root, string namePrefix = NamePrefix)
        : this(store, targets.Find, (target, env, line, stop, argv) =>
        {
            var runner = targets.Runner(target);
            return runner.WithEnvironment(new Dictionary<string, string>([.. runner.Environment, .. env])).RunArgv(line, stop, argv);
        }, root, namePrefix) { }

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
                if (zip.Length + read > (long)maxMb * Megabyte) return (null, TooLarge(maxMb));
                await zip.WriteAsync(buffer.AsMemory(0, read), stop);
            }
            zip.Position = 0;
            var problem = Unpack(zip, directory, maxMb);
            good = problem is null;
            return (good ? directory : null, problem);
        }
        finally { if (!good) Discard(directory); }
    }

    /// <summary>
    /// Unpacks into a folder that holds nothing yet. The problem, or null. Every entry becomes a plain file
    /// made here, so there is no link that a later entry could be written through.
    /// </summary>
    public string? Unpack(Stream zip, string directory, int maxMb)
    {
        var left = (long)maxMb * Megabyte;
        var root = Path.GetFullPath(directory);
        try
        {
            using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
            if (archive.Entries.Count > MaxEntries) return $"The archive holds more than {MaxEntries} entries.";
            if (!archive.Entries.Any(e => e.FullName == "Dockerfile")) return "The archive needs a file named Dockerfile in its root.";
            Directory.CreateDirectory(root);
            var buffer = new byte[81920];
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (NameProblem(name.EndsWith('/') ? name[..^1] : name) is { } problem) return problem;
                var mode = entry.ExternalAttributes >> 16;
                if ((mode & 0xF000) is not (0 or 0x8000 or 0x4000) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                    return "The archive holds a link or a device. Only files and folders are taken.";

                var path = Path.GetFullPath(Path.Combine(root, name));
                if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return Leaves;
                if (name.EndsWith('/')) { Directory.CreateDirectory(path); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (var from = entry.Open())
                using (var to = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                    for (int read; (read = from.Read(buffer)) > 0;)
                    {
                        // Counted here: the size an archive says it has is only a claim.
                        if ((left -= read) < 0) return TooLarge(maxMb);
                        to.Write(buffer, 0, read);
                    }
                if (!OperatingSystem.IsWindows() && (mode & 0x49) != 0)   // a script stays one that can be run
                    File.SetUnixFileMode(path, (UnixFileMode)0b111_101_101);
            }
            return null;
        }
        catch (InvalidDataException) { return "The body is not a ZIP archive that can be read."; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _log($"external apps: an archive could not be unpacked: {e.Message}");
            return "The archive could not be unpacked: a name is there twice, or is none for a file here.";
        }
    }

    private const string Leaves = "The archive holds an entry that leaves its folder.";
    public static string TooLarge(int maxMb) => $"The archive is larger than the {maxMb} MB this token allows, packed or unpacked.";

    // What a name means depends on the system it is written on, so what is special on any of them is refused on all.
    private static string? NameProblem(string name)
    {
        if (name.Length is 0 or > MaxPath) return $"The archive holds an entry whose name is empty or longer than {MaxPath} characters.";
        if (name.StartsWith('/') || name.Contains(':') || name.Split('/').Contains("..")) return Leaves;
        foreach (var part in name.Split('/'))
        {
            if (part is "" or "." || part.EndsWith('.') || part.EndsWith(' ') || part.Any(char.IsControl)
                || Regex.IsMatch(part, @"\A(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(COM|LPT)[0-9¹²³])\s*(\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return "The archive holds an entry whose name is reserved or is no plain name.";
            if (part.Equals(".git", StringComparison.OrdinalIgnoreCase)) return "The archive holds a .git folder. Leave it out.";
        }
        return null;
    }

    // ---- the queue

    /// <summary>So many builds of an app wait or run that another one has to wait for its caller.</summary>
    public bool IsFull(string appId)
    {
        lock (_gate) return _jobs.Count(j => j.App.Id == appId) >= MaxUnfinished;
    }

    /// <summary>
    /// The build of a revision: the one that is there, unless it failed, or a new one at the end of the queue.
    /// Null when the app is gone. The folder belongs to the build from here on and is removed with it.
    /// </summary>
    public ExternalBuild? Enqueue(ExternalApp app, ExternalToken token, string revision, string directory)
    {
        lock (_gate)
        {
            if (_store.GetBuild(app.Id, revision) is { State: not "failed" } there) { Discard(directory); return there; }
            var build = new ExternalBuild(app.Id, revision, "queued", "", null, null, Now(), null);
            if (!_store.SaveBuild(build)) { Discard(directory); return null; }
            var job = new Job(app, token, directory, build);
            _jobs.Add(job);
            Next(() => Work(job));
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
            foreach (var build in cut) _store.SaveBuild(build with { State = "failed", Error = Restarted, FinishedAt = Now() });
            if (cut.Count > 0 && _targets(_store.FindToken(app.TokenId)?.TargetId) is { } target)
                lock (_gate) Next(() => StopBuilder(target, new Names(app.Id, _prefix)));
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

    private void Work(Job job)
    {
        try
        {
            lock (_gate)
            {
                job.Started = !job.Stop.IsCancellationRequested;
            }
            if (!job.Started)
            {
                // The app may still be there, when its removal failed: then this revision can be built again.
                _store.SaveBuild(job.Build with { State = "failed", Error = Stopped, FinishedAt = Now() });
                return;
            }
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
            if (error is not null && target is not null) Run(target, default, "image", "rm", "--force", image);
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
            return stop.IsCancellationRequested ? Stopped : "The builder could not be started on the Docker host.";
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
            var built = _docker(target, env, line =>
            {
                if (daemon is not null) line = line.Replace(daemon, "docker-host", StringComparison.OrdinalIgnoreCase);
                if (IsOfTheBuild(line)) { log.Add(line); return; }
                lock (other) { other.Enqueue(line); if (other.Count > 20) other.Dequeue(); }
            }, time.Token,
            [
                "buildx", "build", "--builder", names.Base, "--progress", "plain", "--load", "--provenance=false", "--sbom=false",
                "--label", $"{Label}={job.App.Id}", "--build-arg", "HTTP_PROXY=" + proxy, "--build-arg", "HTTPS_PROXY=" + proxy,
                "-t", image, job.Directory,
            ]);
            // Read once: the time goes on while the cache is cleaned up, and that is not the build's.
            var late = !built.Ok && time.IsCancellationRequested;
            if (stop.IsCancellationRequested) return Stopped;
            // BuildKit cleans up a minute after a build, and by then this one is gone.
            small = !late
                && Run(target, stop, "exec", names.Builder, "buildctl", "prune", "--keep-storage", "2000").Ok;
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
            if (!small) Run(target, default, "volume", "rm", "--force", names.Cache);
        }

        return ImageProblem(Run(target, stop, "image", "inspect", "--format", "{{.Size}} {{json .Config.Volumes}}", image), limits.ImageMb);
    }

    // buildx speaks for itself too, about the Docker host and this server; only what BuildKit says is of the build.
    private static bool IsOfTheBuild(string line) => Regex.IsMatch(line, @"\A#\d+ ") || line.Contains("failed to solve:");

    // Two containers in an isolated network, made anew for each build: the builder, which is only there, and the
    // proxy, which has a leg in the ordinary network too. Settings travel as values, because a file of this
    // server cannot be mounted on a remote Docker host. What did not work, or null.
    private (string What, DeployResult Result)? StartBuilder(DeployTarget target, Names names, string appId, CancellationToken stop, out string proxy)
    {
        proxy = "";
        var label = $"{Label}={appId}";
        var network = Run(target, stop, "network", "create", "--internal", "--ipv6=false", "--opt", ExternalAppProbe.IsolatedNetwork, "--label", label, names.Network);
        if (!network.Ok) return ("network", network);

        // In three steps: docker takes no network of our own together with "bridge" in one command.
        var squid = Run(target, stop, "create", "--name", names.Proxy, "--label", label, "--network", names.Network,
            "--user", "proxy", "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--read-only", "--tmpfs", "/tmp:size=16m",
            "--memory", "256m", "--memory-swap", "256m", "--pids-limit", "64", "--ulimit", "nofile=4096:4096",
            "--env", "CONFIG=" + ProxyConfig.ReplaceLineEndings("\n"), "--entrypoint", "sh", ProxyImage,
            "-c", "printf '%s\\n' \"$CONFIG\" > /tmp/squid.conf && exec /usr/sbin/squid-gnutls -N -d 1 -f /tmp/squid.conf");
        if (squid.Ok) squid = Run(target, stop, "network", "connect", "bridge", names.Proxy);
        if (squid.Ok) squid = Run(target, stop, "start", names.Proxy);
        if (!squid.Ok) return ("proxy", squid);
        var found = Run(target, stop, "container", "inspect", "--format", $"{{{{(index .NetworkSettings.Networks \"{names.Network}\").IPAddress}}}}", names.Proxy);
        if (!found.Ok || !IPAddress.TryParse(found.Log.Trim(), out var address)) return ("address of the proxy", found);
        proxy = $"http://{address}:3128";

        // ponytail: 2 GB, 2 CPUs and 2 GB of kept cache for every build, limits of the token when someone needs others.
        // What a step writes to the disk while it runs has no limit but the time: docker has none for a volume.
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

    // Nothing of a builder stands around between two builds but its cache. Stopped containers would keep a
    // network each, and docker has addresses for some thirty.
    private bool StopBuilder(DeployTarget target, Names names) =>
        Clean(target, names, "rm", "--force", "--volumes", names.Builder, names.Proxy)
        & Clean(target, names, "network", "rm", "--force", names.Network);

    private bool Clean(DeployTarget target, Names names, params string[] argv)
    {
        var result = Run(target, default, argv);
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
        // Asked first and for a short time only: somebody waits, and a host that does not answer this removes nothing.
        using var brief = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var images = Run(target, brief.Token, "image", "ls", "--quiet", "--filter", $"label={Label}={app.Id}");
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
        var keep = _store.ListEnvironments(app.Id).SelectMany(e => new[] { e.Revision, e.Spec.Revision })
            .Concat(_store.Find(app.TokenId, app.ExternalId)?.Keep ?? app.Keep)
            .Concat(builds.Where(b => b.State == "succeeded").Take(GoodToKeep).Select(b => b.Revision)).ToHashSet();
        foreach (var old in builds.Where(b => b.State == "succeeded" && !keep.Contains(b.Revision)))
        {
            var removed = Run(target, default, "image", "rm", old.Image!);
            if (removed.Ok || removed.Log.Contains("No such image", StringComparison.OrdinalIgnoreCase)) _store.DeleteBuild(app.Id, old.Revision);
            else _log($"external apps: {old.Image} could not be removed: {removed.Log}");
        }
        foreach (var old in builds.Where(b => b.State == "failed").Skip(FailedToKeep)) _store.DeleteBuild(app.Id, old.Revision);
    }

    private DeployResult Run(DeployTarget target, CancellationToken stop, params string[] argv)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(stop);
        time.CancelAfter(CommandTime);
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
