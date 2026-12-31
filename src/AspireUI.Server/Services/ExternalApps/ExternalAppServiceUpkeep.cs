using System.Globalization;
using AspireUI.Server.Models;

namespace AspireUI.Server.Services.ExternalApps;

// What ExternalAppSweep does to environments. None of it ends or waits for what somebody else does with one: it gives up
// then, and comes back at the next look.
public partial class ExternalAppService
{
    private const string WentBack = "A restart of AspireUI cut the deployment off. The version before it was started again. Deploy again for the new one.";

    /// <param name="uncounted">Its files could not be counted. That stands for "too much", or it would be a way around the limit.</param>
    internal static string OverReason(int limitMb, bool uncounted) =>
        uncounted ? "Its /data holds too many files to be measured." : $"The app keeps more than {limitMb} MB in /data.";

    /// <summary>How much /data may hold, in MB. A row stored before a deploy was held to its token may ask for more.</summary>
    internal static int DataLimit(ExternalDeploy deploy, ExternalToken token) => Math.Min(deploy.DataMb ?? token.Limits.DataMb, token.Limits.DataMb);

    internal static bool IsOver(long usedKb, ExternalDeploy deploy, ExternalToken token) => usedKb > DataLimit(deploy, token) * 1024L;

    private static ExternalAppRefused OverLimit(int limitMb, bool uncounted) => new(StatusCodes.Status409Conflict, "external.data_limit", OverReason(limitMb, uncounted));

    /// <summary>The compose project of an environment: the start of the names of its containers, networks and volume.</summary>
    internal string ProjectOf(string appId, string environment) => Project(Only(appId), environment);

    internal long? FreeMb(DeployTarget target, CancellationToken stop) => ExternalAppDisk.FreeMb(_docker, target, _prefix, stop);

    internal Task<bool> Answers(DeployTarget target, ExternalEnvironment row, TimeSpan limit, CancellationToken stop) => _answers(target, row, stop).WaitAsync(limit, stop);

    /// <summary>
    /// Writes down what a look saw, unless something is being done with the environment or was since
    /// <paramref name="before"/> was read: that counts more than an answer from before it.
    /// </summary>
    /// <param name="after">The same row with what a look may change: State, Reason, Seen, CheckedAt, Revision and Good.</param>
    public void Saw(ExternalEnvironment before, ExternalEnvironment after)
    {
        if (before == after) return;
        lock (_gate)   // so that nothing begins in between
        {
            if (_removing.Contains(before.AppId) || _works.ContainsKey(before.AppId + before.Name)) return;
            if (_store.GetEnvironment(before.AppId, before.Name) is not { } now || !Same(now, before)) return;
            // The whole row only when Good goes, and its secrets with it: that needs a key that can be read, which one that answered has.
            if (before.Good == after.Good) _store.SetState(before.AppId, before.Name, after.State, after.Reason, after.CheckedAt, after.Seen, after.Revision);
            else _store.SaveEnvironment(now with { State = after.State, Reason = after.Reason, Seen = after.Seen, CheckedAt = after.CheckedAt, Revision = after.Revision, Good = after.Good });
        }
        static bool Same(ExternalEnvironment a, ExternalEnvironment b) =>
            (a.State, a.Reason, a.Seen, a.CheckedAt, a.Wanted, a.Revision, a.Spec.Revision, a.OverMb) == (b.State, b.Reason, b.Seen, b.CheckedAt, b.Wanted, b.Revision, b.Spec.Revision, b.OverMb);
    }

    /// <summary>
    /// Starts what is still wanted; done when it runs or has failed. Null when it was not started, because it is not
    /// wanted any more, something else is being done with it, or there is nothing to start by now. A deploy that was cut off
    /// and whose version was never seen to answer goes back to the one that did, if there is one.
    /// </summary>
    /// <param name="looked">When the look was that did not see it run. One that answered after it is left alone.</param>
    /// <param name="how">Asks the Docker host once more, right before the start.</param>
    public Task? StartAgain(ExternalApp app, string environment, DateTimeOffset looked, Func<ExternalEnvironment, ExternalStart> how)
    {
        try
        {
            return Start(app, environment, row => row.State == "running"
                && DateTimeOffset.TryParse(row.CheckedAt, CultureInfo.InvariantCulture, out var answered) && answered > looked ? ExternalStart.None : how(row));
        }
        catch (ExternalAppRefused e) when (e.Status is StatusCodes.Status409Conflict or StatusCodes.Status404NotFound) { return null; }
    }

    /// <summary>
    /// Stops an environment that keeps <paramref name="usedKb"/> in /data, if that is over the limit it has now. Null for
    /// one that was found over its limit before and still runs.
    /// </summary>
    /// <param name="uncounted">The version and settings whose data could not be counted, for which it is stopped then.</param>
    internal void StopOver(ExternalApp app, string environment, long? usedKb, ExternalDeploy? uncounted = null)
    {
        if (TargetOf(app) is not { } target) return;
        Work work;
        try { work = Begin(app, environment, canBeEnded: false); }
        catch (ExternalAppRefused) { return; }
        try
        {
            if (_store.GetEnvironment(app.Id, environment) is not { } row || _store.FindToken(app.TokenId) is not { } token) return;
            var limit = DataLimit(row.Spec, token);
            // Not one that was deployed anew since.
            var cannot = uncounted is not null && (row.Spec.Revision, row.Spec.DataMb) == (uncounted.Revision, uncounted.DataMb);
            if (row.OverMb is null && !cannot && !(usedKb is { } used && IsOver(used, row.Spec, token))) return;
            var (over, why) = row.OverMb is { } known ? (known, row.Uncounted) : (limit, cannot);
            row = _store.SaveEnvironment(row with { Wanted = false, OverMb = over, Uncounted = why, Reason = OverReason(over, why) });
            var stopped = Compose(target, Project(app, environment), ExternalAppBuilder.CleanTime, default, "stop", "--timeout", "5");
            if (stopped.Ok) _store.SetState(app.Id, environment, "stopped", row.Reason, row.CheckedAt);
            _log($"external apps: {app.ExternalId} {environment}: {row.Reason}{(usedKb is { } kb ? $" At least {kb / 1024} MB were counted." : "")} " + (stopped.Ok ? "It was stopped." : $"It was not stopped: {stopped.Log}"));
        }
        finally { End(app, environment, work); }
    }

    /// <summary>
    /// Removes the containers and networks of an environment that was removed on purpose before <paramref name="since"/>, and
    /// never its data.
    /// </summary>
    public void RemoveLeftover(DeployTarget target, string appId, string environment, DateTimeOffset since)
    {
        var app = Only(appId);
        Work work;
        try { work = Begin(app, environment, canBeEnded: false); }
        catch (ExternalAppRefused) { return; }
        try
        {
            // Again, now that nobody can bring it back.
            if (_store.GetEnvironment(appId, environment) is not null || _store.Removed(appId, environment) is not { } removed || removed.At > since) return;
            var project = Project(app, environment);
            var done = TakeDown(target, project);
            if (done.Ok) done = TakeHelpers(target, project);
            _log($"external apps: what was left of {removed.ExternalId} {environment} was {(done.Ok ? "removed" : $"not removed: {done.Log}")}");
        }
        finally { End(app, environment, work); }
    }

    // For names and the order of things, which go by the id alone.
    private static ExternalApp Only(string appId) => new(appId, "", "", "", "", new Dictionary<string, string>(), []);
}
