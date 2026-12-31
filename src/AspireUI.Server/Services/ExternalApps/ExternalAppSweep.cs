using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AspireUI.Server.Models;

namespace AspireUI.Server.Services.ExternalApps;

/// <summary>
/// Looks after what runs. Every ten seconds one "docker ps" per Docker host tells the state of all environments there. Every
/// five minutes the size of each /data is measured, and what removed environments left behind goes. After a start of
/// the server it starts again what is wanted and does not run.
/// <para>
/// It works while nobody looks, so in doubt it does nothing: a host that does not answer, or not as expected, is never
/// one without containers, and nothing is stopped, removed or started before a look at its host has succeeded.
/// </para>
/// </summary>
/// <param name="ready">Whether a Docker host can hold external apps, see <see cref="ExternalAppProbe"/>.</param>
/// <param name="every">The time between two looks, ten seconds when left out.</param>
public class ExternalAppSweep(ExternalAppStore store, ExternalAppService service, Func<string?, DeployTarget?> targets, ExternalDocker docker,
    Func<DeployTarget, Task<ExternalProbeResult>> ready, string probePrefix = ExternalAppProbe.NamePrefix, TimeProvider? time = null,
    Action<string>? log = null, TimeSpan? every = null) : BackgroundService
{
    private const string PsFormat = """[{{json .Names}},{{json (.Label "com.docker.compose.project")}},{{json (.Label "com.docker.compose.service")}},{{json .State}},{{json .Status}},{{json .CreatedAt}},{{json (.Label "aspireui.external")}},{{json .Image}}]""";
    private const string NotAsked = "Not asked since ";
    private const string NotRunning = "It does not run on the Docker host.";

    private readonly TimeSpan _every = every ?? TimeSpan.FromSeconds(10);
    private const int WideEvery = 30;   // looks: five minutes
    private const int SpaceEvery = 6;   // looks: a minute
    private static readonly TimeSpan LookTime = TimeSpan.FromSeconds(20);
    /// <summary>What an app can make the others wait, and what one that needs more gets beside them. In seconds.</summary>
    private const int QuickSize = 10, SlowSize = 120;
    /// <summary>How many measurements in a row have to fail before somebody is told, or before an app is stopped that nobody can measure.</summary>
    private const int UnmeasuredToTell = 3;

    /// <summary>
    /// The total, and a word on a line of its own when du did not end well: "unfinished" when what is in /data was too much
    /// for it, in time, memory, or the length and depth of a path, and "partial" for anything else, mostly files that
    /// vanished. The limits are inside the container, so that an end by them is an answer. du is the first to go when the
    /// memory is used up, and not the shell that tells of it. The number of its end comes last, whatever names of files say before it.
    /// </summary>
    private static string SizeScript(int seconds) => $$"""
        exec 3>&1 2>/dev/null
        { ( echo 1000 >/proc/self/oom_score_adj; exec timeout -s KILL {{seconds}} du -sk /data ) 2>&1 >&3 3>&-; printf '\n=%s\n' $?; } | {
          while IFS= read -r line; do case $line in
            =*) end=${line#=};;
            *"name too long"*|*"oo many open files"*|*"ut of memory"*) much=1;;
          esac; done
          if [ "$much" ] || [ "$end" = 124 ] || [ "$end" = 137 ] || [ "$end" = 143 ]; then echo unfinished; elif [ "$end" != 0 ]; then echo partial; fi
        }
        """.ReplaceLineEndings("\n");
    private static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(15);
    /// <summary>How often an app that is well is asked for its health.</summary>
    private static readonly TimeSpan AskAgain = TimeSpan.FromMinutes(1);
    /// <summary>A removal that is still going on is nobody's leftover.</summary>
    private static readonly TimeSpan LeftoverAge = TimeSpan.FromMinutes(10);
    /// <summary>A probe can take up to twelve times two minutes.</summary>
    private static readonly TimeSpan ProbeAge = TimeSpan.FromHours(1);

    private sealed record Container(string Name, string Project, string Service, string State, string Status, string CreatedAt, string AppId, string Image)
    {
        // "Paused" is not running and not ended either.
        public bool Alive => State is not ("exited" or "created" or "dead" or "removing");
    }

    /// <summary>A Docker host with the apps on it. Without a host when a token's is gone.</summary>
    private sealed record Place(string Id, DeployTarget? Target, List<ExternalApp> Apps);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Action<string> _log = log ?? Console.Error.WriteLine;
    private readonly DateTimeOffset _began = (time ?? TimeProvider.System).GetUtcNow();
    // When a host was last asked that answered, and what it said; nothing seen when it did not answer since. One value, so
    // that nobody takes the time of one look with the list of another.
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, List<Container>? Seen)> _looks = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _asked = new();
    private readonly ConcurrentDictionary<string, byte> _told = new();
    private readonly ConcurrentDictionary<string, byte> _wide = new();
    // Of one container: after a deploy it counts from the start. But "Unfinished", those in a row that Docker did and that did
    // not end because of what is in /data, stay until one comes to its end or the data is removed: until then it is the same
    // data ("Data" is what the store calls Emptied), and the same who deploys.
    private readonly ConcurrentDictionary<string, (int Times, int Unfinished, DateTimeOffset Since, string Container, int Data)> _unmeasured = new();
    // The environments whose data took longer than the quick measurement, until one of the slow ones comes to an end.
    private readonly ConcurrentDictionary<string, byte> _slow = new();
    // What was wanted when the server started and has not been seen running since. An error of the database is not kept: the
    // next look asks again.
    private readonly Lazy<ConcurrentDictionary<string, (int Failed, DateTimeOffset Next)>> _toStart = new(() => new(
        store.ListAllApps().SelectMany(a => store.ListEnvironments(a.Id)).Where(e => e.Wanted && e.OverMb is null)
            .Select(e => KeyValuePair.Create(Key(e.AppId, e.Name), (0, DateTimeOffset.MinValue)))), LazyThreadSafetyMode.PublicationOnly);
    private CancellationToken _stop;

    // ---- the clock

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await Task.Yield();   // the server does not wait for the first look
        _stop = stop;
        var running = new ConcurrentDictionary<string, Task>();
        // One thing of a kind at a time per host: one that hangs keeps no other waiting.
        void Go(string what, Place place, Func<Task> how)
        {
            var key = what + place.Id;
            if (stop.IsCancellationRequested || running.TryGetValue(key, out var before) && !before.IsCompleted) return;
            running[key] = Task.Run(async () =>
            {
                try { await how(); _told.TryRemove("failed " + key, out _); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch (Exception e) { Tell("failed " + key, $"external apps: the {what} on target {place.Id} failed: {e.Message}"); }
            }, CancellationToken.None);
        }
        using var timer = new PeriodicTimer(_every);
        try
        {
            for (var turn = 0; ; turn++)
            {
                try
                {
                    var wide = turn % WideEvery == 0;
                    foreach (var place in Places(wide))
                    {
                        if (wide) _wide[place.Id] = 1;
                        // With little space left nobody waits five minutes for the app that takes it.
                        if (turn % SpaceEvery == SpaceEvery - 1 && place.Target is { } host && Seen(place) is { Count: > 0 }) Go("question for space", place, () =>
                        {
                            if (service.FreeMb(host, stop) < ExternalAppDisk.FloorMb) _wide[place.Id] = 1;
                            return Task.CompletedTask;
                        });
                        Go("look", place, async () =>
                        {
                            await Look(place);
                            Go("start", place, () => StartAgain(place));
                            // Not begun when it is not due: that would look like one that went well.
                            if (Seen(place) is not null && _wide.ContainsKey(place.Id)) Go("upkeep", place, async () =>
                            {
                                _wide.TryRemove(place.Id, out _);
                                Measure(place, slowly: false);
                                // One after the other, and nobody waits for them.
                                // ponytail: with n of them on a host each has its turn every 2 n minutes at the latest; several at once if that is ever too rare
                                if (!_slow.IsEmpty) Go("slow measurement", place, () => { Measure(place, slowly: true); return Task.CompletedTask; });
                                await TidyUp(place);
                            });
                        });
                    }
                    _told.TryRemove("failed", out _);
                }
                catch (Exception e) when (e is not OperationCanceledException) { Tell("failed", $"external apps: a look failed: {e.Message}"); }
                await timer.WaitForNextTickAsync(stop);
            }
        }
        catch (OperationCanceledException) { }
        await Task.WhenAll(running.Values);
    }

    /// <summary>Asks each Docker host once and writes down the state of its environments.</summary>
    /// <param name="everywhere">Also hosts without an app any more, which may have leftovers.</param>
    public Task Look(bool everywhere = false) => Task.WhenAll(Places(everywhere).Select(Look));

    /// <summary>Starts what was wanted when the server started and does not run, one after the other on each host.</summary>
    public Task StartAgain() => Task.WhenAll(Places(false).Select(StartAgain));

    /// <summary>Measures every /data and stops what is over its limit.</summary>
    public Task Measure()
    {
        foreach (var place in Places(false))
        {
            Measure(place, slowly: false);
            Measure(place, slowly: true);
        }
        return Task.CompletedTask;
    }

    /// <summary>Removes what environments that were removed, and probes that were cut off, left behind.</summary>
    public Task TidyUp() => Task.WhenAll(Places(true).Select(TidyUp));

    private List<Place> Places(bool everywhere)
    {
        var apps = store.ListAllApps();
        // Also of a token that was revoked: its apps go on.
        var tokens = apps.Select(a => a.TokenId).Distinct().Select(store.FindToken).OfType<ExternalToken>();
        if (everywhere) tokens = tokens.Concat(store.ListTokens());
        return [.. tokens.DistinctBy(t => t.Id).Select(t => (Token: t.Id, Target: targets(t.TargetId))).ToList().GroupBy(t => t.Target?.Id ?? "")
            .Select(g => new Place(g.Key, g.First().Target, [.. apps.Where(a => g.Any(t => t.Token == a.TokenId))]))];
    }

    // ---- the state

    private async Task Look(Place place)
    {
        _ = _toStart.Value;
        // Read before the question: what changes after it is not written over.
        var rows = place.Apps.SelectMany(a => store.ListEnvironments(a.Id)).ToList();
        var at = _time.GetUtcNow();   // before the question too: rather too old than too new
        var (seen, problem) = place.Target is { } asked ? Containers(asked, "label=" + ExternalAppBuilder.Label) : (null, "there is no such Docker host");
        if (place.Target is not { } target || seen is null)
        {
            if (_stop.IsCancellationRequested) return;   // this server ends, and with it the question: the host is not silent
            var last = _looks.TryGetValue(place.Id, out var before) ? before.At : _began;
            _looks[place.Id] = (last, null);
            Tell("look " + place.Id, $"external apps: target {place.Id} does not say what runs there: {problem}");
            var since = Stamp(last);
            // The last state stays, and so does what the last deploy said.
            foreach (var row in rows.Where(r => r.State != "deploying"))
                service.Saw(row, row with { Seen = $"{NotAsked}{since} UTC: {(place.Target is null ? "AspireUI does not know its Docker host any more" : "the Docker host does not answer")}." });
            return;
        }
        _told.TryRemove("look " + place.Id, out _);
        _looks[place.Id] = (at, seen);
        await Task.WhenAll(rows.Select(row => WriteDown(target, row, Of(seen, row))));
    }

    // Null when docker did not say, and why.
    private (List<Container>? Seen, string? Problem) Containers(DeployTarget target, params string[] filters)
    {
        var said = Ask(target, LookTime, ["ps", "--all", "--no-trunc", .. filters.SelectMany(f => new[] { "--filter", f }), "--format", PsFormat]);
        if (!said.Ok) return (null, said.Log);
        return Lines(said.Log, 8) is { } lines ? ([.. lines.Select(l => new Container(l[0], l[1], l[2], l[3], l[4], l[5], l[6], l[7]))], null) : (null, "its answer cannot be read");
    }

    /// <param name="row">As it was before docker was asked.</param>
    private async Task WriteDown(DeployTarget target, ExternalEnvironment row, List<Container> parts)
    {
        // A deploy says itself what becomes of it.
        if (row.State == "deploying") return;
        var (state, seen, answered) = await Judge(target, row, parts);
        var now = _time.GetUtcNow().UtcDateTime.ToString("O");
        // What failed stays failed until the app is well: the version before a failed deploy, or one that came up after all.
        // What the deploy said stays also then, for its author, until the next deploy, start or stop. Good for the first time
        // is for a deploy or a start to say, which know the version.
        var after = row.State == "failed" && state != "running" ? row with { Seen = seen }
            : row with { State = state, Seen = seen, CheckedAt = answered && row.CheckedAt is not null ? now : row.CheckedAt };
        // Why it was stopped is not true any more of one that somebody started past this server.
        if (row is { State: "stopped", Wanted: false } && state != "stopped") after = after with { Reason = null };
        if (row.OverMb is { } over) after = after with { Reason = ExternalAppService.OverReason(over, row.Uncounted) };
        service.Saw(row, CutOff(row) ? WhichRuns(row, after, parts, answered, now) : after);
    }

    // A deploy or a start that did not come to its end: the containers may be of the version the row wants or of the one before.
    private static bool CutOff(ExternalEnvironment row) => row.Reason == ExternalAppService.Restarted || row is { CheckedAt: null, Good: not null };

    // By the tag of the image, which has the id of the app and the whole revision in it, on the container that was found by
    // the id and the project. Docker names an image by its id once the tag is of another one, and that is neither version.
    private ExternalEnvironment WhichRuns(ExternalEnvironment row, ExternalEnvironment after, List<Container> parts, bool answered, string now)
    {
        if (parts.FirstOrDefault(p => p is { Service: "app", Alive: true }) is not { } app) return after;
        bool Runs(string revision) => store.GetBuild(row.AppId, revision)?.Image == app.Image;
        // First: a deploy of the same version with other settings has the same image, and which settings run it does not say.
        if (row.Good is { } good && Runs(good.Spec.Revision)) return after with { Revision = good.Spec.Revision };
        if (!Runs(row.Spec.Revision)) return after with { Revision = "" };
        after = after with { Revision = row.Spec.Revision };
        return answered && row.CheckedAt is null
            ? after with { CheckedAt = now, Good = null, Reason = row.Reason == ExternalAppService.Restarted ? ExternalAppService.CameUp : after.Reason } : after;
    }

    private async Task<(string State, string? Seen, bool Answered)> Judge(DeployTarget target, ExternalEnvironment row, List<Container> parts)
    {
        var kept = row.Seen?.StartsWith(NotAsked, StringComparison.Ordinal) == true ? null : row.Seen;
        if (!parts.Any(p => p.Alive)) return ("stopped", row.Wanted ? NotRunning : null, false);
        if (parts.FirstOrDefault(p => p.State == "paused") is { } paused) return ("unhealthy", $"{paused.Service} is paused on the Docker host.", false);
        var (health, detail) = HostingService.HealthOf(parts.Select(p => new ServiceStatus(p.Name, p.Service, "", p.State, p.Status, "")));
        if (health == "starting") return (row.State, kept, false);
        // Without what docker says behind the dash, which changes from look to look.
        if (health != "ok") return ("unhealthy", (detail ?? "It is not well").Split(" — ")[0] + ".", false);
        if (!Runs(parts)) return ("unhealthy", "A part of it does not run.", false);

        // Docker knows that the containers run. Whether the app works only the app can say.
        var (key, now) = (Key(row.AppId, row.Name), _time.GetUtcNow());
        if (row.State == "running" && _asked.TryGetValue(key, out var last) && now - last < AskAgain) return ("running", null, false);
        _asked[key] = now;
        bool answers;
        try { answers = await service.Answers(target, row, AnswerTime, _stop); }
        catch (TimeoutException) { answers = false; }
        if (!answers) _stop.ThrowIfCancellationRequested();   // nobody waited for the answer
        return answers ? ("running", null, true) : ("unhealthy", "It does not answer.", false);
    }

    // ---- after a start of the server

    private async Task StartAgain(Place place)
    {
        var first = true;
        foreach (var app in place.Apps)
            foreach (var row in store.ListEnvironments(app.Id))
            {
                var key = Key(app.Id, row.Name);
                void Leave(List<Container> parts)
                {
                    _toStart.Value.TryRemove(key, out _);
                    if (parts.FirstOrDefault(p => p.State is "paused" or "restarting") is { } other) _log($"external apps: {app.ExternalId} {row.Name} is left as it is: its {other.Service} is {other.State}.");
                }
                if (place.Target is not { } target || !_looks.TryGetValue(place.Id, out var look) || look.Seen is not { } seen || _stop.IsCancellationRequested) return;
                if (!_toStart.Value.TryGetValue(key, out var tried)) continue;
                if (!row.Wanted || row.OverMb is not null) { _toStart.Value.TryRemove(key, out _); continue; }
                if (How(row, Of(seen, row)) == ExternalStart.None) { Leave(Of(seen, row)); continue; }
                if (row.State == "deploying" || _time.GetUtcNow() < tried.Next) continue;
                if (first && !(await ready(target).WaitAsync(_stop)).Ok) return;   // the probe says why
                first = false;

                // The look is old by now: the probe and the starts before this one take minutes, and others start apps too.
                // So docker is asked again for this one, by the service when nobody else can do anything with it.
                (ExternalEnvironment Row, List<Container>? Parts)? now = null;
                ExternalStart Now(ExternalEnvironment current)
                {
                    now = (current, Containers(target, $"label={ExternalAppBuilder.Label}={app.Id}",
                        "label=com.docker.compose.project=" + service.ProjectOf(app.Id, current.Name)).Seen is { } all ? Of(all, current) : null);
                    return now.Value.Parts is { } parts ? How(current, parts) : ExternalStart.None;
                }
                try
                {
                    if (service.StartAgain(app, row.Name, look.At, Now) is { } started)
                    {
                        _told.TryRemove("start " + key, out _);   // whatever refused it before has ended
                        await started.WaitAsync(_stop);
                        if (store.GetEnvironment(app.Id, row.Name) is { State: "running" }) { _toStart.Value.TryRemove(key, out _); continue; }
                    }
                    else if (now is not { } asked) continue;   // the next look says more
                    else if (asked.Parts is { } parts)
                    {
                        Leave(parts);
                        await WriteDown(target, asked.Row, parts);
                        continue;
                    }
                }
                catch (ExternalAppRefused e) { Tell("start " + key, $"external apps: {app.ExternalId} {row.Name} was not started again: {e.Message}"); }
                var pause = TimeSpan.FromMinutes(Math.Min(60, 1 << Math.Min(tried.Failed, 6)));
                _toStart.Value[key] = (tried.Failed + 1, _time.GetUtcNow() + pause);
            }
    }

    // ---- the data limit

    private static string SizeKey(ExternalEnvironment row) => "size " + Key(row.AppId, row.Name);

    // ponytail: a fast writer can pass the limit between two looks, which are a minute apart when space is short; project
    // quotas of XFS when that happens
    /// <param name="slowly">Those the quick measurement was too short for, and no others.</param>
    private void Measure(Place place, bool slowly)
    {
        if (slowly)
            foreach (var gone in _slow.Keys.Except(store.ListAllApps().SelectMany(a => store.ListEnvironments(a.Id)).Select(SizeKey))) _slow.TryRemove(gone, out _);
        foreach (var app in place.Apps)
            foreach (var row in store.ListEnvironments(app.Id))
            {
                if (place.Target is not { } target || Seen(place) is not { } seen || _stop.IsCancellationRequested) return;
                var parts = Of(seen, row);
                if (row.State == "deploying" || !parts.Any(p => p.Alive)) continue;
                if (row.OverMb is not null) { if (!slowly) service.StopOver(app, row.Name, null); continue; }   // it could not be stopped before
                if (parts.FirstOrDefault(p => p.Service == "app") is not { } container) continue;
                var key = SizeKey(row);
                var data = store.Emptied(app.Id, row.Name);
                if (_unmeasured.TryGetValue(key, out var known) && known.Container != container.CreatedAt)
                {
                    _told.TryRemove(key, out _);
                    _unmeasured[key] = (0, known.Data == data ? known.Unfinished : 0, _time.GetUtcNow(), container.CreatedAt, data);
                }
                if (_slow.ContainsKey(key) != slowly) continue;
                void Forget()
                {
                    _told.TryRemove(key, out _);
                    _unmeasured.TryRemove(key, out _);
                }
                var (kb, unfinished, partial) = SizeKb(target, app, row, container.Name, slowly ? SlowSize : QuickSize);
                if (kb is { } used)
                {
                    Forget();
                    _slow.TryRemove(key, out _);
                    if (row.Note is not null) store.SetNote(app.Id, row.Name, null);
                    store.SetUsed(app.Id, row.Name, used);
                    service.StopOver(app, row.Name, used);
                    continue;
                }
                if (_stop.IsCancellationRequested) return;   // it was not the measurement that failed
                if (unfinished && !slowly) { _slow[key] = 1; continue; }
                (int Times, int Unfinished, DateTimeOffset Since, string Container, int Data) none = (0, 0, _time.GetUtcNow(), container.CreatedAt, data);
                var (times, inARow, since, _, _) = _unmeasured.AddOrUpdate(key, _ => Next(none), (_, before) => Next(before));
                (int, int, DateTimeOffset, string, int) Next((int Times, int Unfinished, DateTimeOffset Since, string Container, int Data) before) =>
                    before with { Times = before.Times + 1, Unfinished = unfinished ? before.Unfinished + 1 : partial ? 0 : before.Unfinished };
                if (inARow >= UnmeasuredToTell && unfinished)
                {
                    service.StopOver(app, row.Name, null, uncounted: row.Spec);
                    if (store.GetEnvironment(app.Id, row.Name) is { OverMb: not null }) Forget();   // that was the last word on this count
                    continue;
                }
                if (times < UnmeasuredToTell) continue;
                // One from before a restart of the server knows the earlier time.
                if (row.Note is null) store.SetNote(app.Id, row.Name, $"Its data could not be measured since {Stamp(since)} UTC.");
                Tell(key, $"external apps: the size of /data of {app.ExternalId} {row.Name} could not be measured {times} times in a row. Nothing is stopped for it.");
            }
    }

    // With the volumes of the app's container and not with the volume by its name: docker would make one that is not there.
    // As root without its rights but the one to read everything: the app decides what its files allow.
    // No number when it could not be measured. Files that vanish while du counts make it fail, and an app can see to that. The
    // total it prints then is still a lower bound: over the limit it counts, below it says nothing. All three empty: the host
    // did not answer, which says nothing about the app.
    private (long? Kb, bool Unfinished, bool Partial) SizeKb(DeployTarget target, ExternalApp app, ExternalEnvironment row, string container, int seconds)
    {
        var name = service.ProjectOf(app.Id, row.Name) + "-size";
        if (!Ask(target, LookTime, "rm", "--force", name).Ok) return default;
        var said = Ask(target, LookTime + TimeSpan.FromSeconds(seconds), "run", "--rm", "--name", name, "--label", $"{ExternalAppBuilder.Label}={app.Id}", "--network", "none", "--read-only",
            "--cap-drop", "ALL", "--cap-add", "DAC_READ_SEARCH", "--security-opt", "no-new-privileges", "--memory", "64m",
            "--volumes-from", container + ":ro", HostCapabilities.ProbeImage, "sh", "-c", SizeScript(seconds));
        if (!said.Ok) Ask(target, LookTime, "rm", "--force", name);   // the end of the client does not end the container
        if (!said.Ok || Regex.Match(said.Log, @"\A\s*(?:([0-9]+)[ \t]+/data[ \t]*(?:\r?\n\s*|\z))?(partial|unfinished)?\s*\z") is not { Success: true } size) return default;
        var word = size.Groups[2].Value;
        if (long.TryParse(size.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var kb)
            && (word == "" || store.FindToken(app.TokenId) is { } token && ExternalAppService.IsOver(kb, row.Spec, token))) return (kb, false, false);
        return (null, word == "unfinished", word == "partial");
    }

    // ---- leftovers

    private Task TidyUp(Place place)
    {
        if (place.Target is not { } target || Seen(place) is not { } seen) return Task.CompletedTask;
        var latest = _time.GetUtcNow() - LeftoverAge;
        foreach (var (appId, environment) in seen.Select(c => c.AppId).Distinct().Where(ExternalAppStore.IsAppId).SelectMany(id => new[] { (id, "live"), (id, "preview") }))
        {
            if (_stop.IsCancellationRequested) return Task.CompletedTask;
            var project = service.ProjectOf(appId, environment);
            var parts = seen.Where(c => c.Project == project || c.Name == project + "-owner" || c.Name == project + "-size").ToList();
            if (parts.Count == 0 || store.GetEnvironment(appId, environment) is not null) continue;
            if (store.Removed(appId, environment) is not { } removed)
            {
                Tell("unknown " + project, $"external apps: {project} on target {place.Id} belongs to no app this server knows of. It is left alone.");
                continue;
            }
            // Made after the removal, or by somebody else under the same name: not what was removed.
            if (removed.At > latest || !parts.All(p => p.AppId == appId && StorageService.When(p.CreatedAt) < removed.At)) continue;
            service.RemoveLeftover(target, appId, environment, latest);
        }

        var networks = Ask(target, LookTime, "network", "ls", "--no-trunc", "--filter", "label=" + ExternalAppProbe.Label, "--format", "[{{json .Name}},{{json .CreatedAt}}]");
        if (!networks.Ok || Lines(networks.Log, 2) is not { } lines) return Task.CompletedTask;
        // Docker refuses one that is in use.
        foreach (var line in lines)
            if (Regex.IsMatch(line[0], $@"\A{Regex.Escape(probePrefix)}[0-9a-f]{{12}}\z") && StorageService.When(line[1]) < _time.GetUtcNow() - ProbeAge)
                Ask(target, LookTime, "network", "rm", line[0]);
        return Task.CompletedTask;
    }

    // ---- small things

    private static string Key(string appId, string environment) => $"{appId} {environment}";
    private static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private List<Container> Of(List<Container> seen, ExternalEnvironment row)
    {
        var project = service.ProjectOf(row.AppId, row.Name);
        return [.. seen.Where(c => c.AppId == row.AppId && c.Project == project && c.Service is "app" or "gateway")];
    }

    private List<Container>? Seen(Place place) => _looks.TryGetValue(place.Id, out var look) ? look.Seen : null;

    private static bool Runs(List<Container> parts) =>
        new[] { "app", "gateway" }.All(s => parts.Any(p => p.Service == s && p.State == "running"));

    // Paused is what somebody chose, and one that docker restarts is docker's to start: neither is made anew. An app that runs
    // stays as it is when only its gateway does not, unless a deploy was cut off or nobody knows its version: then it may be
    // another one than that of the row.
    private static ExternalStart How(ExternalEnvironment row, List<Container> parts) =>
        Runs(parts) || parts.Any(p => p.State is "paused" or "restarting") ? ExternalStart.None
        : row is { CheckedAt: not null, Revision: not "" } && parts.Any(p => p is { Service: "app", State: "running" }) ? ExternalStart.Missing : ExternalStart.Anew;

    private DeployResult Ask(DeployTarget target, TimeSpan limit, params string[] argv)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(_stop);
        end.CancelAfter(limit);
        try { return docker(target, new Dictionary<string, string>(), null, end.Token, argv); }
        catch (Exception e) { return new(false, e.Message); }   // whatever it was, the host did not answer
    }

    // Each line a list of texts, or the whole answer counts for nothing.
    private static List<string[]>? Lines(string log, int width)
    {
        try
        {
            var lines = log.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => JsonSerializer.Deserialize<string[]>(l) ?? []).ToList();
            return lines.All(l => l.Length == width && !l.Contains(null)) ? lines : null;
        }
        catch (JsonException) { return null; }
    }

    // Once, until it is well again.
    private void Tell(string about, string what)
    {
        if (_told.TryAdd(about, 1)) _log(what);
    }
}
