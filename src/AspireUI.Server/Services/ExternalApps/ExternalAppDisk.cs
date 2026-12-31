using System.Collections.Concurrent;
using AspireUI.Server.Models;

namespace AspireUI.Server.Services.ExternalApps;

/// <summary>
/// Whether a Docker host has room for a build or a deploy. A build is watched while it runs.
/// ponytail: between two looks a build or an app can still write what the disk takes in ten seconds, or in a minute for an
/// app; the floor is there for that. A disk quota per builder when builds come from people the operator does not know.
/// </summary>
public static class ExternalAppDisk
{
    public const int FloorMb = 5 * 1024;

    /// <summary>The label of everything here, with a value no app has: the containers of apps must not be found by it.</summary>
    private const string Label = ExternalAppBuilder.Label + "=space";

    // One question at a time per host, so that whoever clears up takes nobody's container away.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Asking = new();

    /// <summary>A sentence for the caller, or null when there is room. A host that cannot be asked has none.</summary>
    public static string? Problem(ExternalDocker docker, DeployTarget target, string namePrefix, CancellationToken stop) =>
        FreeMb(docker, target, namePrefix, stop) is not { } free ? "The free space of the Docker host could not be read."
        : free >= FloorMb ? null : $"The Docker host has {free} MB of free space, and at least {FloorMb} MB are needed.";

    /// <summary>What is free where images and volumes are, the lesser of the two. Null when it could not be read.</summary>
    public static long? FreeMb(ExternalDocker docker, DeployTarget target, string namePrefix, CancellationToken stop)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(stop);
        time.CancelAfter(TimeSpan.FromMinutes(2));
        // With the token: whoever stands behind a question to a hanging host can still be cancelled.
        var turn = Asking.GetOrAdd(target.Id, _ => new(1, 1));
        try { turn.Wait(time.Token); }
        catch (OperationCanceledException) { return null; }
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

    private static long? Ask(ExternalDocker docker, DeployTarget target, string namePrefix, CancellationToken stop)
    {
        // The root of a container is where images are kept, a volume lies in docker's data root: mostly one disk, not always.
        var asked = docker(target, new Dictionary<string, string>(), null, stop,
            ["run", "--rm", "--name", $"{namePrefix}space-{Guid.NewGuid():n}", "--label", Label, "--network", "none", "--cap-drop", "ALL",
                "--volume", "/space", HostCapabilities.ProbeImage, "df", "-Pk", "/", "/space"]);
        var free = asked.Log.Split('\n').Select(TargetService.ParseDfFreeMb).OfType<long>().ToList();
        return asked.Ok && free.Count >= 2 ? free.Min() : null;
    }
}
