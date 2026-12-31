using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AspireUI.Server.Models;
using Yarp.ReverseProxy.Forwarder;

namespace AspireUI.Server.Services.ExternalApps;

/// <summary>Whether the app of an environment answers, asked once from this server through its gateway.</summary>
public delegate Task<bool> ExternalAppAnswers(DeployTarget target, ExternalEnvironment environment, CancellationToken stop);

/// <summary>What a start that nobody asked for may do: nothing, start only what does not run, or make all of it anew.</summary>
public enum ExternalStart { None, Missing, Anew }

/// <summary>
/// Runs the environments of external apps: one compose project each, made of <see cref="ExternalAppCompose"/> and
/// nothing else. One thing at a time happens to an environment. A deploy goes on in the background; to stop or
/// remove an environment ends it.
/// </summary>
public partial class ExternalAppService
{
    public const string Restarted = "AspireUI was restarted during the deployment. Deploy again.";
    internal const string CameUp = "AspireUI was restarted during the deployment, but the version came up and answers.";
    public const string NoTarget = "AspireUI does not know the Docker host of this app any more, so nothing can be removed there. "
        + "An administrator of AspireUI can remove its records.";
    public const int MostLogLines = 2000;
    private const string NoImage = "The image is gone from the Docker host. Build it again.";

    private const int MaxVariables = 100;
    private const int MaxValue = 16 * 1024;
    private const int MaxHosts = 50;
    private const int MostTries = 4;   // of a start that Docker refuses for something that can be changed
    private const int LogLength = 200 * 1024;
    private static readonly TimeSpan UpTime = TimeSpan.FromMinutes(10);   // the first one pulls the gateway

    private sealed class Work(bool canBeEnded)
    {
        public bool CanBeEnded => canBeEnded;
        public CancellationTokenSource Stop { get; } = new();
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ExternalAppStore _store;
    private readonly ExternalAppBuilder _builder;
    private readonly Func<string?, DeployTarget?> _targets;
    private readonly ExternalDocker _docker;
    private readonly Func<DeployTarget, IEnumerable<int>> _usedPorts;
    private readonly ExternalAppAnswers _answers;
    private readonly string _root, _prefix;
    private readonly string? _runtime;
    private readonly IReadOnlyList<string> _refused;
    private readonly TimeSpan _patience;
    private readonly Action<string> _log;
    private readonly Lock _gate = new();
    private readonly Lock _ports = new();
    private readonly Dictionary<string, Work> _works = [];
    private readonly HashSet<string> _removing = [];

    /// <param name="targets">The Docker host of a token's target id; null when it is gone.</param>
    /// <param name="root">A folder of its own. The compose files in it hold the values of the apps.</param>
    /// <param name="usedPorts">What is taken on a Docker host already, apart from external apps.</param>
    /// <param name="refused">More ranges a declared host may not lead to, from <see cref="ExternalAppNetworks.Refused"/>.</param>
    public ExternalAppService(ExternalAppStore store, ExternalAppBuilder builder, Func<string?, DeployTarget?> targets, ExternalDocker docker,
        string root, Func<DeployTarget, IEnumerable<int>> usedPorts, string? runtime = null, ExternalAppAnswers? answers = null,
        string namePrefix = ExternalAppBuilder.NamePrefix, TimeSpan? patience = null, Action<string>? log = null, IReadOnlyList<string>? refused = null)
    {
        (_store, _builder, _targets, _docker, _usedPorts) = (store, builder, targets, docker, usedPorts);
        (_root, _prefix, _runtime) = (Path.GetFullPath(root), namePrefix, runtime);
        _answers = answers ?? Answers;
        _patience = patience ?? TimeSpan.FromSeconds(60);
        _log = log ?? Console.Error.WriteLine;
        _refused = refused ?? [];
    }

    // ---- what a caller may ask for

    /// <summary>What is wrong with a deploy, or null. The message names the field and not the value.</summary>
    /// <param name="privateOrigins">Those of the token; a deploy may name them among its hosts.</param>
    /// <param name="mostData">The limit of the token for /data, in MB.</param>
    public static string? Problem(ExternalDeploy deploy, IReadOnlyList<string> privateOrigins, int mostData)
    {
        if (!ExternalAppStore.IsRevision(deploy.Revision)) return "The revision has to be 64 hexadecimal digits in lower case.";
        if (deploy.Port is < 1024 or > 65535) return "The port has to be a number from 1024 to 65535.";
        // No "//" at the start, no query and nothing that could end the address it becomes a part of.
        if (deploy.HealthPath is { } path && (path.Length > 200 || !Regex.IsMatch(path, @"\A/(?!/)[A-Za-z0-9._~!$&'()*+,;=:@%/-]*\z")))
            return "The health path has to begin with one slash and be a path of up to 200 characters, without a query.";
        if (deploy.Hosts.Count > MaxHosts || ExternalAppGateway.Reach(deploy.Hosts, privateOrigins) is null)
            return $"The hosts may be {MaxHosts} at most, each like https://api.example.com: lower case, without a port, a path or an address in numbers. "
                + "Anything else has to be a private origin of the token.";
        if (deploy.Env.Count > MaxVariables || !deploy.Env.Keys.All(ExternalAppCompose.IsVariable))
            return $"The environment may have {MaxVariables} variables at most, with names of letters, digits and underscores. PORT and DATA_DIR are set by AspireUI.";
        if (deploy.Env.Values.Any(v => v is null || v.Length > MaxValue || v.Contains('\0')))
            return $"A value of the environment has to be a text of up to {MaxValue} characters.";
        if (deploy.Cpus is { } cpus && !(double.IsFinite(cpus) && cpus >= ExternalAppCompose.LeastCpus))
            return $"The cpus have to be a number of 0.01 or more. Leave them out for the limit of the token.";
        if (deploy.MemoryMb is < ExternalAppCompose.LeastMemoryMb)
            return $"The memory has to be {ExternalAppCompose.LeastMemoryMb} MB or more. Leave it out for the limit of the token.";
        if (deploy.DataMb is <= 0) return "The data has to be 1 MB or more. Leave it out for the limit of the token.";
        return deploy.DataMb > mostData ? $"The data may be {mostData} MB at most, the limit of the token." : null;
    }

    // ---- deploy and start

    /// <summary>
    /// Takes a deploy and brings it up in the background; the answer is what the environment is now. A version that
    /// does not come up gives way to the one before.
    /// </summary>
    public Task<ExternalEnvironment> DeployAsync(ExternalToken token, ExternalApp app, string environment, ExternalDeploy deploy, CancellationToken ct) =>
        Task.Run(() => Deploy(token, app, environment, deploy, ct), ct);

    private ExternalEnvironment Deploy(ExternalToken token, ExternalApp app, string environment, ExternalDeploy deploy, CancellationToken ct)
    {
        if (Problem(deploy, token.PrivateOrigins, token.Limits.DataMb) is { } problem) throw Invalid(problem);
        RequireImage(app, deploy.Revision);
        if (_targets(token.TargetId) is not { } target) throw NotReady("The Docker host of this token does not exist.");
        if (ExternalAppDisk.Problem(_docker, target, _prefix, ct) is { } full) throw NotReady(full);

        var work = Begin(app, environment, canBeEnded: true);
        try
        {
            _store.RequireValid(token);
            var before = _store.GetEnvironment(app.Id, environment);
            // Its data is still there, also when the environment was removed without it.
            var removed = before is null ? _store.Removed(app.Id, environment) : null;
            if ((before?.OverMb ?? removed?.OverMb) is { } over && DataLimit(deploy, token) <= over)
                throw OverLimit(over, (before?.Uncounted ?? removed?.Uncounted) == true);
            // Only a version that answered once is one to go back to. The row keeps it until another one has answered,
            // whatever ends this deploy.
            var previous = before switch
            {
                { CheckedAt: not null } => before with { Good = null },
                { Good: { } good } => before with { Spec = good.Spec, Revision = good.Spec.Revision, CheckedAt = good.CheckedAt, Good = null },
                _ => null,
            };
            if (previous is not null && Values(previous) is null) previous = null;
            var stopped = before is { Wanted: false } && before.Spec.Revision == deploy.Revision;
            var key = before is not null && _store.Reveal(before.GatewayKeyRef) is not null ? before.GatewayKeyRef
                : _store.Keep(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), "external app gateway");
            var used = before is null ? _usedPorts(target).ToHashSet() : [];
            ExternalEnvironment row;
            lock (_ports)
            {
                row = new(app.Id, environment, previous?.Revision ?? deploy.Revision, stopped ? "stopped" : "deploying", null,
                    before?.HostPort ?? FreePort(target, used), key, deploy, !stopped, null,
                    previous is null ? null : new(previous.Spec, previous.CheckedAt!), Note: before?.Note, UsedKb: before?.UsedKb);
                try { row = _store.SaveEnvironment(row); }
                catch (InvalidOperationException) { throw Missing(); }   // deleted a moment ago
            }
            if (stopped) End(app, environment, work);
            else InBackground(target, app, environment, work, () => Bring(target, app, row, previous, work.Stop.Token));
            return row;
        }
        catch { End(app, environment, work); throw; }
    }

    public void Start(ExternalApp app, string environment) => Start(app, environment, how: null);

    // Done when it has come up or failed; null when it was not started. With "how" only what is wanted, and only as that
    // says of the row, asked when nobody else can do anything with the environment any more.
    private Task? Start(ExternalApp app, string environment, Func<ExternalEnvironment, ExternalStart>? how)
    {
        var target = TargetOf(app) ?? throw NotReady("The Docker host of this token does not exist.");
        var work = Begin(app, environment, canBeEnded: true);
        try
        {
            var row = _store.GetEnvironment(app.Id, environment) ?? throw Missing();
            if (how is not null && row is { Wanted: false } or { OverMb: not null }) { End(app, environment, work); return null; }
            if (row.OverMb is { } over) throw OverLimit(over, row.Uncounted);
            var found = row;
            var wentBack = how is not null && row.Reason?.EndsWith(WentBack, StringComparison.Ordinal) == true;
            if (how is not null && row is { CheckedAt: null, Good: { } good, Revision: not "" })   // not when a version ran that nobody knows: it may be the new one
                (row, wentBack) = (row with { Spec = good.Spec, Revision = good.Spec.Revision, CheckedAt = good.CheckedAt, Good = null }, true);
            RequireImage(app, row.Spec.Revision);
            var start = how?.Invoke(found) ?? ExternalStart.Anew;
            if (start == ExternalStart.None) { End(app, environment, work); return null; }
            if (wentBack) start = ExternalStart.Anew;   // what runs may still be of the deploy that was cut off
            row = _store.SaveEnvironment(row with { Wanted = true, State = "deploying", Reason = wentBack ? WentBack : null, Seen = null });
            InBackground(target, app, environment, work, () => Bring(target, app, row, null, work.Stop.Token, start));
            return work.Done.Task;
        }
        catch { End(app, environment, work); throw; }
    }

    private void Bring(DeployTarget target, ExternalApp app, ExternalEnvironment row, ExternalEnvironment? previous, CancellationToken stop, ExternalStart how = ExternalStart.Anew)
    {
        var project = Project(app, row.Name);
        var problem = Up(target, app, ref row, stop, how) ?? Wait(target, app, row, stop);
        if (stop.IsCancellationRequested) return;   // whoever ended it says what the environment is now
        if (problem is null)
        {
            _store.SaveEnvironment(row with { Revision = row.Spec.Revision, State = "running", CheckedAt = Now(), Good = null });
            return;
        }
        if (previous is null)
        {
            // It would be restarted for ever. What ran before and was left as it is goes on.
            if (how == ExternalStart.Anew) Compose(target, project, UpTime, stop, "stop");
            if (!stop.IsCancellationRequested) _store.SetState(app.Id, row.Name, "failed", row.Reason is { } said ? $"{problem}\n{said}" : problem, row.CheckedAt);
            return;
        }
        var back = _store.SaveEnvironment(previous with { State = "deploying", Revision = previous.Spec.Revision, Seen = null, HostPort = row.HostPort });
        if (!back.Wanted) Compose(target, project, UpTime, stop, "stop");
        else if (Up(target, app, ref back, stop) is not null) problem += "\nThe version before could not be started again.";
        if (!stop.IsCancellationRequested) _store.SetState(app.Id, back.Name, "failed", problem, back.CheckedAt);
    }

    // The containers as the row says, which gets another port or other addresses when its own are taken. A sentence for the caller, or null.
    private string? Up(DeployTarget target, ExternalApp app, ref ExternalEnvironment row, CancellationToken stop, ExternalStart how = ExternalStart.Anew)
    {
        const string failed = "It could not be started on the Docker host.";
        if (Values(row) is not { } values) return "The values of its environment cannot be read any more. Deploy it again with all of them.";
        var project = Project(app, row.Name);
        var (token, key) = (_store.FindToken(app.TokenId)!, _store.Reveal(row.GatewayKeyRef));
        if (key is null) return "The key of its gateway cannot be read any more. Remove the environment and deploy it again; its data stays.";
        // An operator may have taken one back since the deploy.
        if (ExternalAppGateway.Reach(row.Spec.Hosts, token.PrivateOrigins) is not { } reach)
            return "One of its hosts is no private origin of the token any more. Deploy it again without it.";
        var taken = new HashSet<int>();
        var (networks, others) = (row.Name + "-", new List<IPNetwork>());
        for (var tries = 1; ; tries++)
        {
            if (_store.Subnets(app.Id, [networks + "inner", networks + "outer"], others, out var moved) is not { } subnets) return ExternalAppNetworks.NoAddresses;
            try
            {
                WriteFile(app, row, new(_store.GetBuild(app.Id, row.Spec.Revision)?.Image ?? "none", row.Spec with { Env = values }, token.Limits, row.HostPort,
                    ExternalAppGateway.Config(row.Spec.Port, null, key, reach.Names, reach.Private, _refused), _runtime, token.PrivateOrigins, app.Id,
                    UserOf(app), subnets[0], subnets[1]));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _log($"external apps: {project}: its compose file could not be written: {e.Message}");
                if (moved) _store.FreeSubnets(app.Id, networks);
                return failed;
            }
            var made = tries == 1 ? Volume(target, app, project, stop) : new(true, "");
            // Networks that are there have the addresses of before, and docker does not change them. The data stays.
            if (moved)
            {
                if (made.Ok) made = TakeDown(target, project);
                if (!made.Ok) _store.FreeSubnets(app.Id, networks);   // so that the next start takes them down
            }
            // Always anew: compose does not see that only the content of a config changed, and the gateway would go on
            // with the hosts of before. Unless what runs is to go on: then only what is missing is made or started, or
            // what has another port now.
            string[] recreate = how == ExternalStart.Anew ? ["--force-recreate"] : taken.Count == 0 ? ["--no-recreate"] : [];
            if (made.Ok)
                made = Compose(target, project, UpTime, stop, ["--file", ComposeFile(app, row.Name), "up", "--detach", .. recreate, "--no-build", "--quiet-pull"]);
            if (made.Ok) return null;
            _log($"external apps: {project} was not started: {Without(values.Values.Append(key), made.Log)}");
            if (stop.IsCancellationRequested) return failed;
            if (ImageIsGone(target, app, row.Spec.Revision, stop)) return NoImage;
            if (ExternalAppNetworks.IsRefusal(made.Log))
            {
                if (tries == MostTries) return ExternalAppNetworks.NoAddresses;
                others = [.. ExternalAppNetworks.InUse(argv => Run(target, ExternalAppBuilder.CleanTime, stop, argv)), .. others, .. subnets.Select(n => IPNetwork.Parse(n))];
                _store.FreeSubnets(app.Id, networks);
                continue;
            }
            // Something else on that host has it, which began while the app was stopped.
            if (tries == MostTries || !PortIsTaken(made.Log)) return failed;
            taken.Add(row.HostPort);
            try { row = WithAnotherPort(target, row, taken); }
            catch (ExternalAppRefused e) { return e.Message; }
        }
    }

    // Somebody cleaned up on that host. Only its own word counts: then the build has to be made again, and it may be.
    private bool ImageIsGone(DeployTarget target, ExternalApp app, string revision, CancellationToken stop)
    {
        if (_store.GetBuild(app.Id, revision) is not { State: "succeeded", Image: { } image }) return false;
        var asked = Run(target, ExternalAppBuilder.CleanTime, stop, "image", "inspect", "--format", "{{.Id}}", image);
        if (asked.Ok || !asked.Log.Contains("No such image", StringComparison.OrdinalIgnoreCase)) return false;
        _store.FailBuild(app.Id, revision, NoImage);
        return true;
    }

    private static bool PortIsTaken(string log) => new[] { "port is already allocated", "address already in use", "Ports are not available" }
        .Any(said => log.Contains(said, StringComparison.OrdinalIgnoreCase));

    private ExternalEnvironment WithAnotherPort(DeployTarget target, ExternalEnvironment row, HashSet<int> taken)
    {
        HashSet<int> used = [.. _usedPorts(target), .. taken];
        lock (_ports) return _store.SaveEnvironment(row with { HostPort = FreePort(target, used) });
    }

    private string UserOf(ExternalApp app)
    {
        var id = _store.Uid(app.Id);
        return $"{id}:{id}";
    }

    // Made here and not by compose, which would start the app before the folder is its own. With compose's labels,
    // so that it takes the volume for the one it looks for. Every time: it changes nothing the second time, and a
    // first deploy may have been cut off before it. One that was cut off can also have left its container, which
    // "--rm" takes away only after it has run, and its name would be taken.
    private DeployResult Volume(DeployTarget target, ExternalApp app, string project, CancellationToken stop)
    {
        var label = $"{ExternalAppBuilder.Label}={app.Id}";
        var made = Run(target, UpTime, stop, "volume", "create", "--label", label, "--label", $"com.docker.compose.project={project}",
            "--label", "com.docker.compose.volume=data", project + "_data");
        if (made.Ok) made = Run(target, UpTime, stop, "rm", "--force", project + "-owner");
        if (made.Ok)
            made = Run(target, UpTime, stop, "run", "--rm", "--name", project + "-owner", "--label", label, "--network", "none", "--read-only",
                "--cap-drop", "ALL", "--cap-add", "CHOWN", "--security-opt", "no-new-privileges", "--volume", project + "_data:/data",
                HostCapabilities.ProbeImage, "chown", UserOf(app), "/data");
        return made;
    }

    private string? Wait(DeployTarget target, ExternalApp app, ExternalEnvironment row, CancellationToken stop)
    {
        for (var since = Stopwatch.StartNew(); since.Elapsed < _patience && !stop.IsCancellationRequested; stop.WaitHandle.WaitOne(_patience / 60))
            if (_answers(target, row, stop).GetAwaiter().GetResult()) return null;
        if (stop.IsCancellationRequested) return null;
        var problem = $"It did not answer within {_patience.TotalSeconds:0} seconds.";
        var (ok, log) = Log(target, app, row, 20);
        return ok && log.Length > 0 ? $"{problem} The end of its log:\n{log}" : problem;
    }

    /// <summary>
    /// Fails the deploys that were cut off when the server stopped. To be called once at the start. What is
    /// stopped stays stopped: docker keeps that itself.
    /// </summary>
    public void Recover()
    {
        _store.FreeSubnets(ExternalAppProbe.Holder, "");   // of a check that was cut off
        foreach (var app in _store.ListAllApps())
            foreach (var row in _store.ListEnvironments(app.Id).Where(e => e.State == "deploying"))
                _store.SetState(app.Id, row.Name, "failed", Restarted, row.CheckedAt);
    }

    // ---- stop, remove, logs

    public void Stop(ExternalApp app, string environment, string? reason = null)
    {
        var target = TargetOf(app) ?? throw NotReady("The Docker host of this token does not exist.");
        var work = Begin(app, environment, canBeEnded: false, endOther: true);
        try
        {
            var row = _store.GetEnvironment(app.Id, environment) ?? throw Missing();
            row = _store.SaveEnvironment(row with { Wanted = false });
            var stopped = Compose(target, Project(app, environment), ExternalAppBuilder.CleanTime, default, "stop", "--timeout", "5");
            // Why it may not be started stays there to be read.
            if (stopped.Ok) { _store.SetState(app.Id, environment, "stopped", row.OverMb is { } over ? OverReason(over, row.Uncounted) : reason, row.CheckedAt); return; }
            _log($"external apps: {Project(app, environment)} was not stopped: {stopped.Log}");
            const string problem = "The Docker host did not stop the app. Try again later.";
            if (row.State == "deploying") _store.SetState(app.Id, environment, "failed", problem, row.CheckedAt);   // nobody deploys any more
            throw NotReady(problem);
        }
        finally { End(app, environment, work); }
    }

    /// <summary>
    /// Removes an environment, or without one the whole app: its environments, what its builds left, its records.
    /// <paramref name="data"/> is /data too. A step that fails ends it and leaves the records, so that the next
    /// call goes on. What is gone already is no failure.
    /// </summary>
    public void Remove(ExternalApp app, string? environment, bool data)
    {
        if (environment is not null)
        {
            var work = Begin(app, environment, canBeEnded: false, endOther: true);
            try { RemoveOne(app, environment, data); }
            finally { End(app, environment, work); }
            return;
        }
        RemoveWhole(app, name => RemoveOne(app, name, data), onHost: true, rest: () => { if (!_builder.Remove(app).GetAwaiter().GetResult()) throw Kept(); });
    }

    /// <summary>
    /// Forgets an app whose Docker host is not in AspireUI any more. Nothing is removed on that host. False, and nothing is
    /// done, when the host is there, whether it answers or not.
    /// </summary>
    public bool DropRecords(ExternalApp app)
    {
        if (TargetOf(app) is not null) return false;
        RemoveWhole(app, _ => { }, onHost: false, rest: () =>
        {
            _builder.Remove(app).GetAwaiter().GetResult();   // ends its builds; it cannot reach the host either, and says so in the log
            // It holds secrets.
            try { if (Directory.Exists(Path.Combine(_root, app.Id))) Directory.Delete(Path.Combine(_root, app.Id), recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log($"external apps: the files of {app.Id} were not removed: {e.Message}");
                throw NotReady("The files of the app could not be removed on this server. Try again later.");
            }
        });
        return true;
    }

    private void RemoveWhole(ExternalApp app, Action<string> each, bool onHost, Action rest)
    {
        lock (_gate) if (!_removing.Add(app.Id)) throw Busy();
        try
        {
            foreach (var name in new[] { "preview", "live" })
            {
                var work = Begin(app, name, canBeEnded: false, endOther: true, removesApp: true);
                try { each(name); }
                finally { End(app, name, work); }
            }
            rest();
            _store.DeleteApp(app.Id, onHost);
        }
        finally { lock (_gate) _removing.Remove(app.Id); }
    }

    private void RemoveOne(ExternalApp app, string environment, bool data)
    {
        var row = _store.GetEnvironment(app.Id, environment);
        if (row is null && !data) return;
        var target = TargetOf(app) ?? throw NotReady(NoTarget);
        var project = Project(app, environment);
        void Step(DeployResult result)
        {
            if (result.Ok) return;
            _log($"external apps: {project} was not removed: {result.Log}");
            throw Kept();
        }
        if (row is not null)
        {
            // Before anything goes: what is half removed is not to be started again.
            var cut = row.State == "deploying";
            _store.SaveEnvironment(row with { Wanted = false, State = cut ? "failed" : row.State, Reason = cut ? Kept().Message : row.Reason });
            Step(TakeDown(target, project));
        }
        Step(TakeHelpers(target, project));
        // Also without a row: an environment removed before has kept its data.
        if (data) Step(Run(target, ExternalAppBuilder.CleanTime, default, "volume", "rm", "--force", project + "_data"));
        try { if (Directory.Exists(Folder(app, environment))) Directory.Delete(Folder(app, environment), recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Step(new(false, e.Message)); }   // it holds secrets
        _store.DeleteEnvironment(app.Id, environment, data);
    }

    private DeployResult TakeDown(DeployTarget target, string project)
    {
        var down = Compose(target, project, ExternalAppBuilder.CleanTime, default, "down", "--timeout", "5", "--remove-orphans");
        // Compose is content when a network is still in use, and then nobody would know of it any more.
        return down.Ok ? Run(target, ExternalAppBuilder.CleanTime, default, "network", "rm", "--force", project + "_inner", project + "_outer") : down;
    }

    // Of a deploy or a measurement that was cut off: compose does not know them, and they hold the volume. After the app:
    // without its container no new measurement can begin.
    private DeployResult TakeHelpers(DeployTarget target, string project) =>
        Run(target, ExternalAppBuilder.CleanTime, default, "rm", "--force", project + "-owner", project + "-size");

    /// <summary>The last lines the app wrote, of the version that is there now. Empty before there is one.</summary>
    public string Logs(ExternalApp app, string environment, int tail)
    {
        var row = _store.GetEnvironment(app.Id, environment) ?? throw Missing();
        var target = TargetOf(app) ?? throw NotReady("The Docker host of this token does not exist.");
        var (ok, log) = Log(target, app, row, Math.Clamp(tail, 1, MostLogLines));
        return ok ? log : throw NotReady("The Docker host did not give the log. Try again later.");
    }

    private (bool Ok, string Log) Log(DeployTarget target, ExternalApp app, ExternalEnvironment row, int tail)
    {
        if (!File.Exists(ComposeFile(app, row.Name))) return (true, "");
        // Line by line: an app writes to both outputs, and only this way neither is left out.
        var lines = new List<string>();
        using var time = new CancellationTokenSource(ExternalAppBuilder.CleanTime);
        DeployResult result;
        try
        {
            result = _docker(target, new Dictionary<string, string>(), line => { lock (lines) lines.Add(line); }, time.Token,
                ["compose", "--project-name", Project(app, row.Name), "logs", "--no-color", "--no-log-prefix", "--tail", tail.ToString(), "app"]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { result = new(false, e.Message); }
        lock (lines)
        {
            // Not the lines: they are the app's own and may hold its secrets.
            if (!result.Ok) _log($"external apps: no log of {Project(app, row.Name)}: {(result.Log.Length > 0 ? result.Log : "the command failed")}");
            var log = string.Join('\n', lines.TakeLast(tail));
            return (result.Ok, log.Length > LogLength ? log[^LogLength..] : log);
        }
    }

    // ---- one thing at a time

    // Whoever stops or removes ends a deploy, and waits for anything else.
    private Work Begin(ExternalApp app, string environment, bool canBeEnded, bool endOther = false, bool removesApp = false)
    {
        while (true)
        {
            Work? there;
            lock (_gate)
            {
                if (!removesApp && _removing.Contains(app.Id)) throw Busy();
                if (!_works.TryGetValue(app.Id + environment, out there)) return _works[app.Id + environment] = new(canBeEnded);
                if (!endOther) throw Busy();
                if (there.CanBeEnded) there.Stop.Cancel();
            }
            there.Done.Task.Wait();
        }
    }

    private void End(ExternalApp app, string environment, Work work)
    {
        lock (_gate) _works.Remove(app.Id + environment);
        work.Done.TrySetResult();
    }

    private void InBackground(DeployTarget target, ExternalApp app, string environment, Work work, Action what) => Task.Factory.StartNew(() =>
    {
        try { what(); }
        catch (Exception e)
        {
            _log($"external apps: {Project(app, environment)}: {e.Message}");
            DeployResult stopped;
            try { stopped = Compose(target, Project(app, environment), ExternalAppBuilder.CleanTime, default, "stop", "--timeout", "5"); }
            catch (Exception again) { stopped = new(false, again.Message); }
            try
            {
                if (!stopped.Ok) _log($"external apps: {Project(app, environment)} was not stopped: {stopped.Log}");
                _store.SetState(app.Id, environment, "failed", "It could not be started on this server."
                    + (stopped.Ok ? "" : " It could not be stopped either and may still run."), _store.GetEnvironment(app.Id, environment)?.CheckedAt);
            }
            catch (Exception again) { _log($"external apps: {Project(app, environment)}: {again.Message}"); }
        }
        finally { End(app, environment, work); }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // ---- names, files and commands

    private string Project(ExternalApp app, string environment) =>
        _prefix + ExternalAppStore.DockerName(app.Id, environment)[ExternalAppBuilder.NamePrefix.Length..];

    private string Folder(ExternalApp app, string environment) => Path.Combine(_root, app.Id, environment);

    private string ComposeFile(ExternalApp app, string environment) => Path.Combine(Folder(app, environment), "compose.yaml");

    // Only "up" writes the file.
    private void WriteFile(ExternalApp app, ExternalEnvironment row, ExternalComposeInput input)
    {
        var text = ExternalAppCompose.Write(input);
        var folder = Directory.CreateDirectory(Folder(app, row.Name)).FullName;
        var next = Path.Combine(folder, "next.yaml");
        // Guarded while it is empty, and put in place whole.
        File.WriteAllText(next, "");
        FileGuard.OwnerOnly(next);
        File.WriteAllText(next, text);
        File.Move(next, ComposeFile(app, row.Name), overwrite: true);
    }

    // Everything but "up" goes by the name of the project alone. Compose finds the containers and networks by their
    // labels then, and no file, gone or unreadable, stands in the way of a stop or a removal.
    private DeployResult Compose(DeployTarget target, string project, TimeSpan limit, CancellationToken stop, params string[] argv)
    {
        try { return Run(target, limit, stop, ["compose", "--project-name", project, .. argv]); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return new(false, e.Message); }
    }

    private DeployResult Run(DeployTarget target, TimeSpan limit, CancellationToken stop, params string[] argv)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(stop);
        time.CancelAfter(limit);
        return _docker(target, new Dictionary<string, string>(), null, time.Token, argv);
    }

    private DeployTarget? TargetOf(ExternalApp app) => _store.FindToken(app.TokenId) is { } token ? _targets(token.TargetId) : null;

    // Null when one of them cannot be decrypted any more.
    private Dictionary<string, string>? Values(ExternalEnvironment row)
    {
        var values = row.Spec.Env.ToDictionary(e => e.Key, e => _store.Reveal(e.Value));
        return values.ContainsValue(null) ? null : values.ToDictionary(e => e.Key, e => e.Value!);
    }

    private static string Without(IEnumerable<string> secrets, string text) =>
        secrets.Where(s => s.Length > 3).OrderByDescending(s => s.Length).Aggregate(text, (t, s) => t.Replace(s, "***"));

    /// <summary>What is taken on a Docker host: what it publishes, and the ports of stacks that are stopped there.</summary>
    public static IEnumerable<int> UsedPorts(DeployTarget target, IEnumerable<int> published, IEnumerable<Deployment> stacks) =>
        published.Concat(stacks.Where(d => d.Target == target.Id).SelectMany(d => d.Ports ?? []).Select(p => p.Host));

    private int FreePort(DeployTarget target, HashSet<int> used)
    {
        // Also those of stopped ones, which docker does not list. Of every host: there are ports enough.
        foreach (var other in _store.ListAllApps().SelectMany(a => _store.ListEnvironments(a.Id))) used.Add(other.HostPort);
        try { return HostingService.AllocateHostPort(used, target.PortFrom, target.PortTo, target.IsLocal ? HostingService.PortFree : null); }
        catch (InvalidOperationException) { throw NotReady("The Docker host has no free port for another app."); }
    }

    private void RequireImage(ExternalApp app, string revision)
    {
        var build = _store.GetBuild(app.Id, revision);
        if (build is not { State: "succeeded", Image: not null })
            throw Invalid(build?.Error == NoImage ? NoImage : "This revision has no build that succeeded. Build it first.");
    }

    private static ExternalAppRefused Invalid(string message) => new(StatusCodes.Status422UnprocessableEntity, "external.invalid", message);
    private static ExternalAppRefused NotReady(string message) => new(StatusCodes.Status503ServiceUnavailable, "external.not_ready", message);
    private static ExternalAppRefused Missing() => new(StatusCodes.Status404NotFound, "external.not_found", "There is nothing here for this token.");
    private static ExternalAppRefused Kept() => NotReady("The Docker host did not remove everything. What is left is kept in the records; delete it again later.");
    private static ExternalAppRefused Busy() => new(StatusCodes.Status409Conflict, "external.limit",
        "Something else is being done with this environment. Try again when it has ended.");
    private static string Now() => DateTime.UtcNow.ToString("O");

    // ---- does it answer

    private async Task<bool> Answers(DeployTarget target, ExternalEnvironment environment, CancellationToken stop) =>
        _store.Reveal(environment.GatewayKeyRef) is { } key
        && await ExternalAppClient.Ask(target, environment.HostPort, environment.Spec.HealthPath ?? "/", key, stop) is { } status
        && IsUp(status, environment.Spec.HealthPath);

    /// <summary>
    /// Passes a request on to the app, see <see cref="ExternalAppClient.Forward"/>. False when the app did not answer.
    /// </summary>
    public async Task<bool> Forward(HttpContext ctx, IHttpForwarder forwarder, ExternalApp app, ExternalEnvironment row, string path) =>
        TargetOf(app) is { } target && _store.Reveal(row.GatewayKeyRef) is { } key
        && await ExternalAppClient.Forward(ctx, forwarder, target, row.HostPort, path, key);

    /// <summary>
    /// Without a path any answer of the app will do but one that says that it cannot work yet. What the gateway
    /// answers itself is no answer of the app and does not come this far.
    /// </summary>
    public static bool IsUp(int status, string? healthPath) =>
        healthPath is null ? status is not (502 or 503 or 504) : status is >= 200 and < 400;

    /// <summary>Where the ports of a Docker host are reached from this server; the first that answers.</summary>
    public static IReadOnlyList<string> Addresses(DeployTarget target)
    {
        if (target.Ssh is { } ssh) return [ssh.Host];
        if (target.DockerHost is { Length: > 0 } tcp && Uri.TryCreate(tcp, UriKind.Absolute, out var uri)) return [uri.Host];
        return OwnAddresses();
    }

    /// <summary>Where the ports are that docker publishes on this machine.</summary>
    public static IReadOnlyList<string> OwnAddresses()
    {
        if (!File.Exists("/.dockerenv")) return ["localhost"];
        var networks = NetworkInterface.GetAllNetworkInterfaces();
        return OwnAddresses(true, [.. networks.Select(n => n.Name)], [.. networks.SelectMany(n => n.GetIPProperties().GatewayAddresses)
            .Select(g => g.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any)).Select(a => a.ToString())]);
    }

    /// <summary>
    /// In a container this machine is the gateway of its network, and what listens at localhost there is something else. One
    /// that shares the network of the host sees docker's bridges, and its gateway is the router: no key and no request of a
    /// visitor may go to either.
    /// </summary>
    public static IReadOnlyList<string> OwnAddresses(bool inContainer, IReadOnlyList<string> interfaces, IReadOnlyList<string> gateways) =>
        !inContainer || gateways.Count == 0 || interfaces.Any(n => n == "docker0" || n.StartsWith("br-", StringComparison.Ordinal)) ? ["localhost"] : gateways;
}
