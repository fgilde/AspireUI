using System.Collections.Concurrent;
using AspireUI.Server.Models;

namespace AspireUI.Server.Services.ExternalApps;

/// <summary>
/// Whether a Docker host has room for a build or a deploy.
/// ponytail: the floor bounds the damage to what one build can write in its time limit; it is not watched while
/// it runs. A disk quota per builder when builds come from people the operator does not know.
/// </summary>
public static class ExternalAppDisk
{
    public const int FloorMb = 5 * 1024;

    private const string NotRead = "The free space of the Docker host could not be read.";

    /// <summary>The label of everything here, with a value no app has: the containers of apps must not be found by it.</summary>
    private const string Label = ExternalAppBuilder.Label + "=space";

    // One question at a time per host, so that whoever clears up takes nobody's container away.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Asking = new();

    /// <summary>A sentence for the caller, or null when there is room. A host that cannot be asked has none.</summary>
    public static string? Problem(ExternalDocker docker, DeployTarget target, string namePrefix, CancellationToken stop)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(stop);
        time.CancelAfter(TimeSpan.FromMinutes(2));
        // With the token: whoever stands behind a question to a hanging host can still be cancelled.
        var turn = Asking.GetOrAdd(target.Id, _ => new(1, 1));
        try { turn.Wait(time.Token); }
        catch (OperationCanceledException) { return NotRead; }
        try
        {
            // What a killed docker client left behind.
            var left = docker(target, new Dictionary<string, string>(), null, time.Token,
                ["ps", "--all", "--quiet", "--filter", "label=" + Label, "--filter", $"name={namePrefix}space-"]);
            if (left.Ok && left.Log.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } ids)
                docker(target, new Dictionary<string, string>(), null, time.Token, ["rm", "--force", "--volumes", .. ids]);
            return Ask(docker, target, namePrefix, time.Token);
        }
        finally { turn.Release(); }
    }

    private static string? Ask(ExternalDocker docker, DeployTarget target, string namePrefix, CancellationToken stop)
    {
        // The root of a container is where images are kept, a volume lies in docker's data root: mostly one disk, not always.
        var asked = docker(target, new Dictionary<string, string>(), null, stop,
            ["run", "--rm", "--name", $"{namePrefix}space-{Guid.NewGuid():n}", "--label", Label, "--network", "none", "--cap-drop", "ALL",
                "--volume", "/space", HostCapabilities.ProbeImage, "df", "-Pk", "/", "/space"]);
        var free = asked.Log.Split('\n').Select(TargetService.ParseDfFreeMb).OfType<long>().ToList();
        if (!asked.Ok || free.Count < 2) return NotRead;
        return free.Min() >= FloorMb ? null
            : $"The Docker host has {free.Min()} MB of free space, and at least {FloorMb} MB are needed.";
    }
}
