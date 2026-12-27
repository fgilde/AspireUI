using System.Text.Json;
using AspireUI.Server.Models;
using AspireUI.Server.Services;
using AspireUI.Server.Services.ExternalApps;
using Microsoft.AspNetCore.Http.Features;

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
    private const int MaxLabels = 32;
    private const int MaxKeep = 100;

    /// <summary>
    /// Lets nobody without a token near the routes. In the pipeline and not a filter of the group: a filter
    /// runs after a handler's parameters are bound, and with them the body of a stranger.
    /// </summary>
    public static void UseExternalAppToken(this WebApplication app)
    {
        var store = app.Services.GetRequiredService<ExternalAppStore>();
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
            }
            await next(ctx);
        });
    }

    public static void MapExternalAppEndpoints(this WebApplication app)
    {
        var store = app.Services.GetRequiredService<ExternalAppStore>();
        var probe = app.Services.GetRequiredService<ExternalAppProbe>();
        var targets = app.Services.GetRequiredService<TargetService>();

        // Anonymous for the schemes of the users only: UseExternalAppToken lets nobody in without a token.
        // A body has a limit of its own on each route, so no handler binds it.
        var api = app.MapGroup(Prefix).AllowAnonymous();

        // An unknown target is a no: TargetService would fall back to this machine.
        async Task<ExternalProbeResult> Host(HttpContext ctx)
        {
            var id = Token(ctx).TargetId;
            var target = targets.Resolve(id);
            return id is null || target.Id == id
                ? await probe.Check(target).WaitAsync(ctx.RequestAborted)
                : new(false, "The Docker host of this token does not exist.");
        }

        object View(ExternalApp a) => new
        {
            a.ExternalId, a.Name, a.Owner, a.Labels, a.Keep,
            environments = store.ListEnvironments(a.Id)
                .Select(e => new { e.Name, e.Revision, e.State, e.Reason, e.Wanted, e.CheckedAt }),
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
                return Error(StatusCodes.Status422UnprocessableEntity, "external.invalid", problem);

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

        api.MapDelete("/apps/{externalId}", (string externalId, HttpContext ctx) =>
        {
            if (store.Find(Token(ctx).Id, externalId) is { } found)
            {
                NameInAudit(ctx, found);
                Remove(store, found);
            }
            return Results.NoContent();
        });

        api.Map("/{**rest}", (HttpContext _) => NotFound());
    }

    /// <summary>Everything an app has on this server. What it gets on the Docker host goes here too, before its records.</summary>
    private static void Remove(ExternalAppStore store, ExternalApp app) => store.DeleteApp(app.Id);

    private static ExternalToken Token(HttpContext ctx) => (ExternalToken)ctx.Items[typeof(ExternalToken)]!;

    private static void NameInAudit(HttpContext ctx, ExternalApp app) =>
        AuditMiddleware.Names(ctx, app.Id, $"{app.Name} ({app.Owner})");

    private static IResult Error(int status, string code, string message) => Results.Json(new { code, message }, statusCode: status);

    // The same words for an unknown app and for one of another token.
    private static IResult NotFound() => Error(StatusCodes.Status404NotFound, "external.not_found", "There is nothing here for this token.");

    /// <summary>The body, or null when it is too large or not what was asked for.</summary>
    private static async Task<T?> ReadBody<T>(HttpContext ctx) where T : class
    {
        if (ctx.Request.ContentLength > MaxBodyBytes) return null;
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = MaxBodyBytes;
        try { return await JsonSerializer.DeserializeAsync<T>(ctx.Request.Body, JsonSerializerOptions.Web, ctx.RequestAborted); }
        catch (Exception e) when (e is JsonException or BadHttpRequestException) { return null; }
    }

    // The message names the field and not the value.
    private static string? Problem(string externalId, AppRequest? app)
    {
        if (!ExternalAppStore.IsExternalId(externalId)) return "The id of an app has 1 to 64 lower-case letters, digits and hyphens.";
        if (app is null) return $"The body has to be a JSON object with name, owner, labels and keep, of {MaxBodyBytes / 1024} KB at most.";
        if (!IsText(app.Name)) return $"The name has to be a text of 1 to {MaxText} characters without control characters.";
        if (!IsText(app.Owner)) return $"The owner has to be a text of 1 to {MaxText} characters without control characters.";
        if (app.Labels is { } labels && (labels.Count > MaxLabels || !labels.All(l => IsText(l.Key) && (l.Value == "" || IsText(l.Value)))))
            return $"The labels may be {MaxLabels} at most, each a name and a text of up to {MaxText} characters without control characters.";
        if (app.Keep is { } keep && (keep.Count > MaxKeep || !keep.All(ExternalAppStore.IsRevision)))
            return $"The revisions to keep may be {MaxKeep} at most, each of 64 hexadecimal digits in lower case.";
        return null;
    }

    private static bool IsText(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaxText && !value.Any(char.IsControl);

    private record AppRequest(string? Name, string? Owner, Dictionary<string, string?>? Labels, List<string?>? Keep);
}
