using System.Security.Claims;
using AspireUI.Server.Models;
using AspireUI.Server.Services;
using AspireUI.Server.Services.ExternalApps;

namespace AspireUI.Server.Endpoints;

/// <summary>
/// What an administrator sees of external apps and may do to them: make, limit and revoke the tokens, and stop, start, remove
/// and read the log of any app. An app cannot be changed or entered here.
/// </summary>
public static class ExternalAppAdminEndpoints
{
    private const string LimitsAre = "maxApps, cpus, memoryMb, pids, dataMb, contextMb, imageMb and buildMinutes";
    private const string StoppedHere = "An administrator of AspireUI stopped it.";

    public static void MapExternalAppAdminEndpoints(this WebApplication app)
    {
        var store = app.Services.GetRequiredService<ExternalAppStore>();
        var probe = app.Services.GetRequiredService<ExternalAppProbe>();
        var targets = app.Services.GetRequiredService<TargetService>();
        var service = app.Services.GetRequiredService<ExternalAppService>();

        // On the group, so that a route added later has it too. The role is of the sign-in, which can be days old, so the
        // account is read as well: who is no administrator any more is out at once.
        var api = app.MapGroup("/api/external-admin").RequireAuthorization(policy => policy.RequireRole("Admin").RequireAssertion(context =>
            context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value is { } id && context.Resource is HttpContext http
            && http.RequestServices.GetRequiredService<UserStore>().Get(id) is { IsAdmin: true, Disabled: false }));
        api.AddEndpointFilter(async (ctx, next) =>
        {
            try { return await next(ctx); }
            catch (ExternalAppRefused e) { return ExternalAppEndpoints.Error(e.Status, e.Code, e.Message); }
        });

        // ---- tokens

        // Never the secret: it is not kept, only its hash, and that stays in the store.
        object TokenView(ExternalToken t, int apps) => new
        {
            t.Id, t.Name, t.Prefix, t.CreatedAt, t.LastUsed, t.RevokedAt, t.Limits, t.PrivateOrigins, t.TargetId,
            target = targets.Find(t.TargetId)?.Name, apps,
        };
        object OneToken(string id) => TokenView(store.FindToken(id)!, store.ListApps(id).Count);

        ExternalToken TokenOf(string id) => store.FindToken(id) ?? throw Refused(StatusCodes.Status404NotFound, "external.not_found", "There is no such token.");

        api.MapGet("/tokens", () =>
        {
            var apps = store.ListAllApps().ToLookup(a => a.TokenId);
            // A revoked one as long as it has apps, which still are here to be stopped and removed.
            return Results.Ok(store.ListTokens(revoked: true).Where(t => t.RevokedAt is null || apps.Contains(t.Id)).Select(t => TokenView(t, apps[t.Id].Count())));
        });

        api.MapPost("/tokens", async (HttpContext ctx) =>
        {
            if (await ExternalAppEndpoints.ReadBody<NewToken>(ctx, ExternalAppEndpoints.Strict) is not { } body)
                return Invalid($"The body has to be a JSON object with name, limits, privateOrigins and targetId and nothing else. The limits are {LimitsAre}, each a number.");
            if (!ExternalAppEndpoints.IsText(body.Name)) return Invalid("The name has to be a text of 1 to 200 characters without control characters.");
            var (limits, origins) = (With(new(), body.Limits), Origins(body.PrivateOrigins) ?? []);
            if ((Problem(limits) ?? ExternalAppGateway.Problem(origins)) is { } problem) return Invalid(problem);
            if (targets.Find(body.TargetId) is null) return Invalid("There is no such Docker host.");
            var (token, secret) = store.CreateToken(body.Name!, limits, origins, body.TargetId);
            AuditMiddleware.Names(ctx, token.Id, token.Name);
            ctx.Response.Headers.CacheControl = "no-store";   // the only answer that ever holds it
            return Results.Json(new { token = TokenView(token, 0), secret }, statusCode: StatusCodes.Status201Created);
        });

        api.MapPut("/tokens/{tokenId}", async (string tokenId, HttpContext ctx) =>
        {
            var token = TokenOf(tokenId);
            AuditMiddleware.Names(ctx, token.Id, token.Name);
            if (await ExternalAppEndpoints.ReadBody<ChangedToken>(ctx, ExternalAppEndpoints.Strict) is not { } body)
                return Invalid($"Only limits and privateOrigins of a token can be changed. The limits are {LimitsAre}, each a number.");
            // What is left out stays: nobody is to lose a limit by not writing it.
            var changed = token with { Limits = With(token.Limits, body.Limits), PrivateOrigins = Origins(body.PrivateOrigins) ?? token.PrivateOrigins };
            if ((Problem(changed.Limits) ?? ExternalAppGateway.Problem(changed.PrivateOrigins)) is { } problem) return Invalid(problem);
            if (!store.SaveToken(changed)) throw Refused(StatusCodes.Status409Conflict, "external.revoked", "The token is revoked and cannot be changed any more.");
            return Results.Ok(OneToken(token.Id));
        });

        api.MapDelete("/tokens/{tokenId}", (string tokenId, HttpContext ctx) =>
        {
            var token = TokenOf(tokenId);
            AuditMiddleware.Names(ctx, token.Id, token.Name);
            store.DeleteToken(token.Id);
            return Results.Ok(OneToken(token.Id));
        });

        // ---- apps

        // Its entry was removed. One that only does not answer is not gone.
        bool HostGone(ExternalToken token) => targets.Find(token.TargetId) is null;

        object AppView(ExternalApp a, ExternalToken token) => new
        {
            a.Id, a.ExternalId, a.Name, a.Owner, a.TokenId, token = token.Name, tokenRevoked = token.RevokedAt is not null, hostGone = HostGone(token),
            projects = new[] { "live", "preview" }.Select(e => service.ProjectOf(a.Id, e)),
            volumes = new[] { "live", "preview" }.Select(e => ExternalAppStore.DockerName(a.Id, e) + "_data"),
            environments = store.ListEnvironments(a.Id).Select(e => new
            {
                e.Name, e.State, e.Reason, e.Seen, e.Note, e.Wanted, e.CheckedAt, Revision = ExternalAppEndpoints.RevisionOf(e), e.UsedKb, overLimit = e.OverMb is not null,
                dataLimitMb = ExternalAppService.DataLimit(e.Spec, token),
                address = targets.Find(token.TargetId) is { } target ? $"{target.HostForUrls()}:{e.HostPort}" : null,
            }),
        };

        ExternalApp AppOf(string appId, string? environment, HttpContext ctx)
        {
            if (!ExternalAppStore.IsAppId(appId) || store.FindApp(appId) is not { } found) throw Missing();
            AuditMiddleware.Names(ctx, found.Id, $"{found.Name} ({found.Owner})");
            return environment is null || ExternalAppStore.IsEnvironment(environment) && store.GetEnvironment(found.Id, environment) is not null ? found : throw Missing();
        }

        IResult Now(ExternalApp found) => store.FindApp(found.Id) is { } there ? Results.Ok(AppView(there, store.FindToken(there.TokenId)!)) : throw Missing();

        api.MapGet("/apps", () =>
        {
            var tokens = store.ListTokens(revoked: true).ToDictionary(t => t.Id);
            return Results.Ok(store.ListAllApps().Select(a => AppView(a, tokens[a.TokenId])));
        });

        api.MapPost("/apps/{appId}/{environment}/stop", async (string appId, string environment, HttpContext ctx) =>
        {
            var found = AppOf(appId, environment, ctx);
            await Task.Run(() => service.Stop(found, environment, StoppedHere));
            return Now(found);
        });

        api.MapPost("/apps/{appId}/{environment}/start", async (string appId, string environment, HttpContext ctx) =>
        {
            var found = AppOf(appId, environment, ctx);
            var token = store.FindToken(found.TokenId)!;
            if (token.RevokedAt is not null)
                throw Refused(StatusCodes.Status409Conflict, "external.revoked", "The token of this app is revoked, so it is not started any more.");
            // As for the application itself.
            var host = targets.Find(token.TargetId) is { } target ? await probe.Check(target).WaitAsync(ctx.RequestAborted)
                : new(false, "The Docker host of this token does not exist.");
            if (!host.Ok) throw Refused(StatusCodes.Status503ServiceUnavailable, "external.not_ready", host.Reason!);
            await Task.Run(() => service.Start(found, environment));
            return Now(found);
        });

        api.MapDelete("/apps/{appId}", async (string appId, string? data, HttpContext ctx) =>
        {
            // Whoever wants the data gone has to have written it right.
            if (data is not (null or "true" or "false")) return Invalid("data has to be true or false.");
            var found = AppOf(appId, null, ctx);
            if (data == "true" && HostGone(store.FindToken(found.TokenId)!))
                throw Refused(StatusCodes.Status503ServiceUnavailable, "external.not_ready",
                    "AspireUI does not know the Docker host of this app any more, so it cannot delete its data there. Remove the app without its data.");
            if (await Task.Run(() => service.DropRecords(found))) AuditMiddleware.Names(ctx, found.Id, $"{found.Name} ({found.Owner}), records only");
            else await Task.Run(() => service.Remove(found, environment: null, data == "true"));
            return Results.NoContent();
        });

        api.MapGet("/apps/{appId}/{environment}/logs", async (string appId, string environment, string? tail, HttpContext ctx) =>
        {
            var found = AppOf(appId, environment, ctx);
            var lines = 200;
            if (tail is not null && !(int.TryParse(tail, out lines) && lines is >= 1 and <= ExternalAppService.MostLogLines))
                return Invalid($"The tail has to be a number of lines from 1 to {ExternalAppService.MostLogLines}.");
            // Whatever the app wrote is text for whoever opens this address in a browser too.
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Text(await Task.Run(() => service.Logs(found, environment, lines)), "text/plain; charset=utf-8");
        });

        // ---- the Docker hosts

        api.MapPost("/probe", async (HttpContext ctx) =>
        {
            if (await ExternalAppEndpoints.ReadBody<ProbeRequest>(ctx, ExternalAppEndpoints.Strict) is not { } body)
                return Invalid("The body has to be a JSON object with targetId and nothing else.");
            if (targets.Find(body.TargetId) is not { } target) return Invalid("There is no such Docker host.");
            AuditMiddleware.Names(ctx, target.Id, target.Name);
            var said = await probe.Check(target, refresh: true).WaitAsync(ctx.RequestAborted);
            // What docker said beside the reason may name hosts and addresses; it is in the server's log.
            return Results.Ok(new { target = target.Name, result = said.Ok ? "ok" : said.Verdict ? "no" : "unknown", said.Reason });
        });
    }

    private static ExternalAppLimits With(ExternalAppLimits old, LimitsBody? l) => l is null ? old : new(l.MaxApps ?? old.MaxApps, l.Cpus ?? old.Cpus,
        l.MemoryMb ?? old.MemoryMb, l.Pids ?? old.Pids, l.DataMb ?? old.DataMb, l.ContextMb ?? old.ContextMb, l.ImageMb ?? old.ImageMb, l.BuildMinutes ?? old.BuildMinutes);

    private static List<string>? Origins(List<string?>? origins) => origins?.Select(o => o ?? "").ToList();

    // No app could run under less, and zero is "no limit" to docker.
    private static string? Problem(ExternalAppLimits l) =>
        l.MaxApps >= 0 && double.IsFinite(l.Cpus) && l.Cpus >= ExternalAppCompose.LeastCpus && l.MemoryMb >= ExternalAppCompose.LeastMemoryMb
        && new[] { l.Pids, l.DataMb, l.ContextMb, l.ImageMb, l.BuildMinutes }.All(v => v > 0) ? null
            : $"Each limit has to be 1 or more, cpus {ExternalAppCompose.LeastCpus.ToString(System.Globalization.CultureInfo.InvariantCulture)} or more, memoryMb {ExternalAppCompose.LeastMemoryMb} or more. Only maxApps may be 0.";

    private static IResult Invalid(string message) => ExternalAppEndpoints.Error(StatusCodes.Status422UnprocessableEntity, "external.invalid", message);
    private static ExternalAppRefused Refused(int status, string code, string message) => new(status, code, message);
    private static ExternalAppRefused Missing() => Refused(StatusCodes.Status404NotFound, "external.not_found", "There is no such app or environment.");

    private record LimitsBody(int? MaxApps, double? Cpus, int? MemoryMb, int? Pids, int? DataMb, int? ContextMb, int? ImageMb, int? BuildMinutes);
    private record NewToken(string? Name, LimitsBody? Limits, List<string?>? PrivateOrigins, string? TargetId);
    private record ChangedToken(LimitsBody? Limits, List<string?>? PrivateOrigins);
    private record ProbeRequest(string? TargetId);
}
