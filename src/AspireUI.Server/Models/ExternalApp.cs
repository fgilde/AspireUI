namespace AspireUI.Server.Models;

// Apps that another application builds and runs through its own token. They are no stacks: they have
// their own tables, their own service and their own routes, and no stack route reaches them.

/// <summary>Upper bounds for every app of a token; a deploy may ask for less, never for more.</summary>
public record ExternalAppLimits(int MaxApps = 20, double Cpus = 0.5, int MemoryMb = 512, int Pids = 128, int DataMb = 1024,
    int ContextMb = 50, int ImageMb = 1024, int BuildMinutes = 10);

/// <summary><c>PrivateOrigins</c>, e.g. http://192.168.1.5:8080, are set by an administrator only; see <c>ExternalAppGateway</c>.</summary>
public record ExternalToken(string Id, string Name, string Prefix, string CreatedAt, string? LastUsed, ExternalAppLimits Limits,
    IReadOnlyList<string> PrivateOrigins, string? TargetId, string? RevokedAt = null);

/// <summary><c>Id</c> is ours and random, <c>ExternalId</c> is the caller's. Docker names are made of <c>Id</c> alone.</summary>
public record ExternalApp(string Id, string TokenId, string ExternalId, string Name, string Owner,
    IReadOnlyDictionary<string, string> Labels, IReadOnlyList<string> Keep);

/// <summary>State: queued | running | succeeded | failed.</summary>
public record ExternalBuild(string AppId, string Revision, string State, string Log, string? Image, string? Error,
    string CreatedAt, string? FinishedAt);

/// <summary>A build in a list: without its log, which can have 200 KB.</summary>
public record ExternalBuildEntry(string AppId, string Revision, string State, string? Image, string? Error, string CreatedAt, string? FinishedAt);

/// <summary>
/// Name: live | preview. State: deploying | running | unhealthy | stopped | failed. <c>CheckedAt</c> is empty until
/// <c>Spec</c> has answered once; until then <c>Good</c> is the last version that did, if there was one. <c>OverMb</c> is the
/// limit its data was over when it was stopped for it; it is not started again under the same one. <c>Uncounted</c>: it was
/// stopped because its files could not be counted, and <c>OverMb</c> is the limit it had. <c>Note</c> is
/// something to know that changes nothing: that its data cannot be measured. <c>UsedKb</c> is what /data held at the last
/// measurement that succeeded. <c>Reason</c> is what the last deploy, start or stop had to say and stays until the next one;
/// <c>Seen</c> is what the last look at the Docker host found, and comes and goes. <c>Revision</c> is the version that runs,
/// empty when nobody can say which.
/// </summary>
public record ExternalEnvironment(string AppId, string Name, string Revision, string State, string? Reason, int HostPort,
    string GatewayKeyRef, ExternalDeploy Spec, bool Wanted, string? CheckedAt, ExternalGood? Good = null, int? OverMb = null, string? Note = null,
    long? UsedKb = null, string? Seen = null, bool Uncounted = false);

/// <summary>
/// An environment that was removed on purpose, and when. <c>OverMb</c>: its data stayed, and is over this limit, or could not
/// be counted.
/// </summary>
public record ExternalRemoved(string ExternalId, DateTimeOffset At, int? OverMb, bool Uncounted = false);

/// <summary>A version that answered, and when.</summary>
public record ExternalGood(ExternalDeploy Spec, string CheckedAt);

/// <summary>
/// What a caller asks for. <c>Env</c> holds values on the way in; read back from the store it holds
/// references, see <c>ExternalAppStore.Reveal</c>.
/// </summary>
public record ExternalDeploy(string Revision, int Port, string? HealthPath, IReadOnlyList<string> Hosts,
    IReadOnlyDictionary<string, string> Env, double? Cpus, int? MemoryMb, int? DataMb);
