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

    /// <summary>A sentence for the caller, or null when there is room. A host that cannot be asked has none.</summary>
    public static string? Problem(ExternalDocker docker, DeployTarget target, string namePrefix, CancellationToken stop)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(stop);
        time.CancelAfter(TimeSpan.FromMinutes(2));
        // The root of a container is where images are kept, a volume lies in docker's data root: mostly one disk, not always.
        var asked = docker(target, new Dictionary<string, string>(), null, time.Token,
            ["run", "--rm", "--name", $"{namePrefix}space-{Guid.NewGuid():n}", "--network", "none", "--cap-drop", "ALL",
                "--volume", "/space", HostCapabilities.ProbeImage, "df", "-Pk", "/", "/space"]);
        var free = asked.Log.Split('\n').Select(TargetService.ParseDfFreeMb).OfType<long>().ToList();
        if (!asked.Ok || free.Count < 2) return "The free space of the Docker host could not be read.";
        return free.Min() >= FloorMb ? null
            : $"The Docker host has {free.Min()} MB of free space, and at least {FloorMb} MB are needed.";
    }
}
