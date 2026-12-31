using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using AspireUI.Server.Models;
using AspireUI.Server.Services;
using AspireUI.Server.Services.ExternalApps;
using Microsoft.AspNetCore.Http.Features;
using Yarp.ReverseProxy.Forwarder;

namespace AspireUI.Server.Endpoints;

/// <summary>
/// The routes of another application, which builds and runs its apps here. Its token is no user: it opens
/// this group and nothing else, and no session or API token of a user opens this group.
/// </summary>
public static class ExternalAppEndpoints
{
    public const string TokenHeader = "X-AspireUI-Token";

    private const string Prefix = "/api/external";
    private const int MaxBodyBytes = 64 * 1024;
    private const int MaxText = 200;
    private const int MostAtOnce = 8;
    private const int MaxLabels = 32;
    private const int MaxKeep = 10;   // each with an image of its own on the Docker host

    private const string ProxyPath = "external.proxy-path";

    /// <summary>
    /// Keeps what follows ".../proxy" as it was sent, for the app alone. The server has resolved "/.." and "/%2e%2e" by
    /// now, and with them a path meant for an app would arrive at another route of this server. To be used before
    /// the routing.
    /// </summary>
    public static void UseExternalAppProxyPath(this WebApplication app) => app.Use((ctx, next) =>
    {
        var sent = ctx.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
        // "GET http://host/path" is a way to write a request too.
        if (!sent.StartsWith('/') && sent.IndexOf("://", StringComparison.Ordinal) is > 0 and var scheme)
            sent = sent.IndexOf('/', scheme + 3) is > 0 and var slash ? sent[slash..] : "/";
        var proxied = Regex.Match(sent, @"\A((?i:/api/external/apps)/[a-z0-9-]{1,64}/(?i:environments)/(?:live|preview)/(?i:proxy))(/[^?]*)?(\?.*)?\z", RegexOptions.Singleline);
        if (proxied.Success)
        {
            ctx.Request.Path = proxied.Groups[1].Value + "/";
            ctx.Items[ProxyPath] = (proxied.Groups[2].Success ? proxied.Groups[2].Value : "/") + proxied.Groups[3].Value;
        }
        // Written in any other way nothing of this group has such a part in its path, and nothing leaves it by one.
        else if ((sent.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || ctx.Request.Path.StartsWithSegments(Prefix))
                 && Regex.IsMatch(sent.Split('?')[0], @"/(\.|%2e){1,2}(/|\z)", RegexOptions.IgnoreCase))
            ctx.Request.Path = Prefix + "/-";
        return next(ctx);
    });

    /// <summary>
    /// Lets nobody without a token near the routes. In the pipeline and not a filter of the group: a filter
    /// runs after a handler's parameters are bound, and with them the body of a stranger.
    /// </summary>
    public static void UseExternalAppToken(this WebApplication app)
    {
        var store = app.Services.GetRequiredService<ExternalAppStore>();
        // An answer can cost a thread, a docker process and the memory of a log, and all tokens share those of this server.
        var turns = PartitionedRateLimiter.Create<string, string>(id =>
            RateLimitPartition.GetConcurrencyLimiter(id, _ => new() { PermitLimit = MostAtOnce, QueueLimit = 0 }));
        app.Lifetime.ApplicationStopped.Register(turns.Dispose);
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments(Prefix))
            {
                if (store.Resolve(ctx.Request.Headers[TokenHeader].ToString()) is not { } token)
                {
                    await Error(StatusCodes.Status401Unauthorized, "external.unauthorized", $"Send a valid token in the header {TokenHeader}.").ExecuteAsync(ctx);
                    return;
                }
                ctx.Items[typeof(ExternalToken)] = token;
                // Not the visitors of its apps, who can be many and stay for long.
                using var turn = ctx.Items.ContainsKey(ProxyPath) ? null : turns.AttemptAcquire(token.Id);
                if (turn is { IsAcquired: false })
                {
                    ctx.Response.Headers.RetryAfter = "1";
                    await Error(StatusCodes.Status429TooManyRequests, "external.busy",
                        $"This token has {MostAtOnce} requests open already. Try again when one of them is answered.").ExecuteAsync(ctx);
                    return;
                }
                await next(ctx);
                return;
            }
            await next(ctx);
        });
    }

    public static void MapExternalAppEndpoints(this WebApplication app)
    {
        var store = app.Services.GetRequiredService<ExternalAppStore>();
        var probe = app.Services.GetRequiredService<ExternalAppProbe>();
        var targets = app.Services.GetRequiredService<TargetService>();
        var builder = app.Services.GetRequiredService<ExternalAppBuilder>();
        var service = app.Services.GetRequiredService<ExternalAppService>();

        // Anonymous for the schemes of the users only: UseExternalAppToken lets nobody in without a token.
        // A body has a limit of its own on each route, so no handler binds it.
        var api = app.MapGroup(Prefix).AllowAnonymous();
        api.AddEndpointFilter(async (ctx, next) =>
        {
            try { return await next(ctx); }
            catch (ExternalAppRefused e) { return Error(e.Status, e.Code, e.Message); }
        });

        // An unknown target is a no: TargetService would fall back to this machine.
        async Task<ExternalProbeResult> Host(HttpContext ctx) =>
            targets.Find(Token(ctx).TargetId) is { } target
                ? await probe.Check(target).WaitAsync(ctx.RequestAborted)
                : new(false, "The Docker host of this token does not exist.");

        object View(ExternalApp a) => new
        {
            a.ExternalId, a.Name, a.Owner, a.Labels, a.Keep,
            environments = store.ListEnvironments(a.Id).Select(EnvironmentView),
            builds = store.ListBuilds(a.Id)
                .Select(b => new { b.Revision, b.State, b.Error, b.CreatedAt, b.FinishedAt }),
        };

        api.MapGet("/info", async (HttpContext ctx) =>
        {
            var host = await Host(ctx);
            return Results.Ok(new { limits = Token(ctx).Limits, ready = host.Ok, reason = host.Reason });
        });

        api.MapGet("/apps", (HttpContext ctx) => Results.Ok(store.ListApps(Token(ctx).Id).Select(View)));

        api.MapGet("/apps/{externalId}", (string externalId, HttpContext ctx) =>
            store.Find(Token(ctx).Id, externalId) is { } found ? Results.Ok(View(found)) : NotFound());

        api.MapPut("/apps/{externalId}", async (string externalId, HttpContext ctx) =>
        {
            var token = Token(ctx);
            var body = await ReadBody<AppRequest>(ctx);
            if (Problem(externalId, body) is { } problem)
                return Invalid(problem);

            var wanted = new ExternalApp(ExternalAppStore.NewAppId(), token.Id, externalId, body!.Name!.Trim(),
                body.Owner!.Trim(), body.Labels?.ToDictionary(l => l.Key, l => l.Value!) ?? [], body.Keep?.Select(k => k!).Distinct().ToList() ?? []);
            NameInAudit(ctx, wanted);
            // The store says whether the app is there, in the step that changes it: only then the host is not asked.
            var saved = store.PutApp(wanted, maxApps: null);
            if (saved is null)
            {
                if (await Host(ctx) is { Ok: false } host)
                    return Error(StatusCodes.Status503ServiceUnavailable, "external.not_ready", host.Reason!);
                saved = store.PutApp(wanted, token.Limits.MaxApps);
            }
            if (saved is null)
                return Error(StatusCodes.Status409Conflict, "external.limit", $"This token may have {token.Limits.MaxApps} apps at most.");
            NameInAudit(ctx, saved);
            return Results.Ok(View(saved));
        });

        api.MapDelete("/apps/{externalId}", async (string externalId, HttpContext ctx) =>
        {
            if (store.Find(Token(ctx).Id, externalId) is { } found)
            {
                NameInAudit(ctx, found);
                await Task.Run(() => service.Remove(found, environment: null, data: true));
            }
            return Results.NoContent();
        });

        api.MapPost("/apps/{externalId}/builds/{revision}", async (string externalId, string revision, HttpContext ctx) =>
        {
            var token = Token(ctx);
            if (store.Find(token.Id, externalId) is not { } found) return NotFound();
            NameInAudit(ctx, found);
            if (!ExternalAppStore.IsRevision(revision)) return Invalid("The revision has to be 64 hexadecimal digits in lower case.");
            if (store.GetBuild(found.Id, revision) is { State: not "failed" } there) return Accepted(there);

            if (ctx.Request.ContentType?.Split(';')[0].Trim().Equals("application/zip", StringComparison.OrdinalIgnoreCase) != true)
                return Invalid("The body has to be a ZIP archive, sent as application/zip.");
            var limit = token.Limits.ContextMb;
            if (ctx.Request.ContentLength > limit * 1024L * 1024) return Invalid(ExternalAppArchive.TooLarge(limit));
            using var place = builder.TakePlace(found.Id);
            if (await Host(ctx) is { Ok: false } host)
                return Error(StatusCodes.Status503ServiceUnavailable, "external.not_ready", host.Reason!);
            if (await Task.Run(() => builder.SpaceProblem(token, ctx.RequestAborted)) is { } full)
                return Error(StatusCodes.Status503ServiceUnavailable, "external.not_ready", full);

            if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = limit * 1024L * 1024;
            var (directory, problem) = (default(string), default(string));
            try { (directory, problem) = await builder.Receive(found, ctx.Request.Body, limit, ctx.RequestAborted); }
            catch (BadHttpRequestException e) when (e.StatusCode != StatusCodes.Status413PayloadTooLarge)
            {
                problem = "The archive did not arrive completely. Send it again.";
            }
            catch (BadHttpRequestException) { problem = ExternalAppArchive.TooLarge(limit); }
            if (directory is null) return Invalid(problem!);
            return builder.Enqueue(found, token, revision, directory) is { } build ? Accepted(build) : NotFound();
        });

        api.MapGet("/apps/{externalId}/builds/{revision}", (string externalId, string revision, string? tail, HttpContext ctx) =>
        {
            if (store.Find(Token(ctx).Id, externalId) is not { } found || store.GetBuild(found.Id, revision) is not { } build) return NotFound();
            var lines = 0;
            if (tail is not null && (!int.TryParse(tail, out lines) || lines < 1)) return Invalid("The tail has to be a number of lines.");
            return Results.Ok(BuildView(tail is null ? build : build with { Log = string.Join('\n', build.Log.TrimEnd('\n').Split('\n').TakeLast(lines)) }));
        });

        const string environments = "/apps/{externalId}/environments/{environment}";

        // The app of a route with an environment, by the caller's id for it.
        ExternalApp Of(string externalId, string environment, HttpContext ctx)
        {
            if (store.Find(Token(ctx).Id, externalId) is not { } found) throw new ExternalAppRefused(StatusCodes.Status404NotFound, "external.not_found", Nothing);
            NameInAudit(ctx, found);
            return ExternalAppStore.IsEnvironment(environment) ? found
                : throw new ExternalAppRefused(StatusCodes.Status422UnprocessableEntity, "external.invalid", "The environment has to be live or preview.");
        }

        async Task Ready(HttpContext ctx)
        {
            if (await Host(ctx) is { Ok: false } host) throw new ExternalAppRefused(StatusCodes.Status503ServiceUnavailable, "external.not_ready", host.Reason!);
            store.RequireValid(Token(ctx));   // the question can take minutes
        }

        IResult Now(ExternalApp found, string environment, int status) =>
            store.GetEnvironment(found.Id, environment) is { } row ? Results.Json(EnvironmentView(row), statusCode: status) : NotFound();

        api.MapPut(environments, async (string externalId, string environment, HttpContext ctx) =>
        {
            var found = Of(externalId, environment, ctx);
            if (await ReadBody<DeployRequest>(ctx, Strict) is not { } body)
                return Invalid("The body has to be a JSON object with revision, port, healthPath, hosts, env, cpus, memoryMb and dataMb and nothing else, "
                    + $"of {MaxBodyBytes / 1024} KB at most.");
            var deploy = new ExternalDeploy(body.Revision ?? "", body.Port ?? 0, body.HealthPath, body.Hosts?.Select(h => h ?? "").ToList() ?? [],
                body.Env?.ToDictionary(e => e.Key, e => e.Value!) ?? [], body.Cpus, body.MemoryMb, body.DataMb);
            if (ExternalAppService.Problem(deploy, Token(ctx).PrivateOrigins, Token(ctx).Limits.DataMb) is { } problem) return Invalid(problem);
            await Ready(ctx);
            return Results.Json(EnvironmentView(await service.DeployAsync(Token(ctx), found, environment, deploy, ctx.RequestAborted)),
                statusCode: StatusCodes.Status202Accepted);
        });

        api.MapPost(environments + "/start", async (string externalId, string environment, HttpContext ctx) =>
        {
            var found = Of(externalId, environment, ctx);
            await Ready(ctx);
            await Task.Run(() => service.Start(found, environment));
            return Now(found, environment, StatusCodes.Status202Accepted);
        });

        api.MapPost(environments + "/stop", async (string externalId, string environment, HttpContext ctx) =>
        {
            var found = Of(externalId, environment, ctx);
            await Task.Run(() => service.Stop(found, environment));
            return Now(found, environment, StatusCodes.Status200OK);
        });

        api.MapDelete(environments, async (string externalId, string environment, string? data, HttpContext ctx) =>
        {
            // Whoever wants the data gone has to have written it right.
            if (data is not (null or "true" or "false")) return Invalid("data has to be true or false.");
            var found = Of(externalId, environment, ctx);
            await Task.Run(() => service.Remove(found, environment, data == "true"));
            return Results.NoContent();
        });

        api.MapGet(environments + "/logs", async (string externalId, string environment, string? tail, HttpContext ctx) =>
        {
            var found = Of(externalId, environment, ctx);
            var lines = 200;
            if (tail is not null && !(int.TryParse(tail, out lines) && lines is >= 1 and <= ExternalAppService.MostLogLines))
                return Invalid($"The tail has to be a number of lines from 1 to {ExternalAppService.MostLogLines}.");
            return Results.Text(await Task.Run(() => service.Logs(found, environment, lines)), "text/plain; charset=utf-8");
        });

        // Any method, WebSockets too. The path is not taken from the route: see UseExternalAppProxyPath.
        api.Map(environments + "/proxy/{**path}", async (string externalId, string environment, HttpContext ctx, IHttpForwarder forwarder) =>
        {
            var found = Of(externalId, environment, ctx);
            if (ctx.Items[ProxyPath] is not string path || store.GetEnvironment(found.Id, environment) is not { } row) return NotFound();
            if (path.Any(c => c is <= ' ' or > '~' or '#')) return Invalid("The path has to be percent-encoded.");
            if (!row.Wanted || row.State == "stopped")
                return Error(StatusCodes.Status409Conflict, "external.stopped", "The app is stopped. Start it first.");
            if (await service.Forward(ctx, forwarder, found, row, path)) return Results.Empty;
            ctx.Response.Clear();
            return Error(StatusCodes.Status502BadGateway, "external.no_answer", "The app did not answer.");
        });

        api.Map("/{**rest}", (HttpContext _) => NotFound());
    }

    // Without our own id and the name of the image, which are nobody's business outside.
    private static object BuildView(ExternalBuild b) => new { b.Revision, b.State, b.Error, b.Log, b.CreatedAt, b.FinishedAt };
    // The reason: first what the last deploy, start or stop said, then what the last look found.
    private static object EnvironmentView(ExternalEnvironment e) => new
    {
        e.Name, Revision = RevisionOf(e), e.State,
        Reason = e.Reason is not null && e.Seen is not null ? $"{e.Reason}\n{e.Seen}" : e.Reason ?? e.Seen, e.Wanted, e.CheckedAt, e.Note,
    };
    internal static string? RevisionOf(ExternalEnvironment e) => e.Revision is "" ? null : e.Revision;
    private static IResult Accepted(ExternalBuild build) => Results.Json(BuildView(build), statusCode: StatusCodes.Status202Accepted);
    private static IResult Invalid(string message) => Error(StatusCodes.Status422UnprocessableEntity, "external.invalid", message);

    private static ExternalToken Token(HttpContext ctx) => (ExternalToken)ctx.Items[typeof(ExternalToken)]!;

    private static void NameInAudit(HttpContext ctx, ExternalApp app) =>
        AuditMiddleware.Names(ctx, app.Id, $"{app.Name} ({app.Owner})");

    internal static IResult Error(int status, string code, string message) => Results.Json(new { code, message }, statusCode: status);

    // The same words for an unknown app and for one of another token.
    private const string Nothing = "There is nothing here for this token.";
    private static IResult NotFound() => Error(StatusCodes.Status404NotFound, "external.not_found", Nothing);

    // What a deploy may not set is refused and not left out in silence.
    internal static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    /// <summary>The body, or null when it is too large or not what was asked for.</summary>
    internal static async Task<T?> ReadBody<T>(HttpContext ctx, JsonSerializerOptions? options = null) where T : class
    {
        if (ctx.Request.ContentLength > MaxBodyBytes) return null;
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = MaxBodyBytes;
        try { return await JsonSerializer.DeserializeAsync<T>(ctx.Request.Body, options ?? JsonSerializerOptions.Web, ctx.RequestAborted); }
        catch (Exception e) when (e is JsonException or BadHttpRequestException) { return null; }
    }

    // The message names the field and not the value.
    private static string? Problem(string externalId, AppRequest? app)
    {
        if (!ExternalAppStore.IsExternalId(externalId)) return "The id of an app has 1 to 64 lower-case letters, digits and hyphens.";
        if (app is null) return $"The body has to be a JSON object with name, owner, labels and keep, of {MaxBodyBytes / 1024} KB at most.";
        if (!IsText(app.Name)) return $"The name has to be a text of 1 to {MaxText} characters without control or invisible characters.";
        if (!IsText(app.Owner)) return $"The owner has to be a text of 1 to {MaxText} characters without control or invisible characters.";
        if (app.Labels is { } labels && (labels.Count > MaxLabels || !labels.All(l => IsText(l.Key) && (l.Value == "" || IsText(l.Value)))))
            return $"The labels may be {MaxLabels} at most, each a name and a text of up to {MaxText} characters without control or invisible characters.";
        if (app.Keep is { } keep && (keep.Count > MaxKeep || !keep.All(ExternalAppStore.IsRevision)))
            return $"The revisions to keep may be {MaxKeep} at most, each of 64 hexadecimal digits in lower case.";
        return null;
    }

    internal static bool IsText(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaxText
        // Format characters are seen by nobody, and some turn around what stands behind them.
        && !value.EnumerateRunes().Any(r => Rune.IsControl(r) || Rune.GetUnicodeCategory(r) == UnicodeCategory.Format);

    private record DeployRequest(string? Revision, int? Port, string? HealthPath, List<string?>? Hosts, Dictionary<string, string?>? Env,
        double? Cpus, int? MemoryMb, int? DataMb);
    private record AppRequest(string? Name, string? Owner, Dictionary<string, string?>? Labels, List<string?>? Keep);
}
