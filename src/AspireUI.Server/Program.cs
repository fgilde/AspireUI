using AspireUI.Server.Endpoints;
using AspireUI.Server.Services;
using AspireUI.Server.Services.ExternalApps;
using Microsoft.AspNetCore.Authentication.Cookies;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 2L * 1024 * 1024 * 1024); // folder/zip imports can be large

var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AspireUI");
var dbPath = Environment.GetEnvironmentVariable("DB_PATH") ?? Path.Combine(dataDir, "aspireui.db");

builder.Services.AddSingleton<ResourceGraphService>();
builder.Services.AddSingleton<RunService>(sp => new RunService(graph: sp.GetRequiredService<ResourceGraphService>()));
builder.Services.AddSingleton(_ => new ApiTokenStore(dbPath));
builder.Services.AddSingleton(_ => new UserStore(dbPath));
builder.Services.AddSingleton(_ => new AuditStore(dbPath));
builder.Services.AddSingleton(_ => new StackStore(dbPath));
builder.Services.AddSingleton(_ => new DeploymentStore(dbPath));
builder.Services.AddSingleton(_ => new SettingsStore(dbPath));
builder.Services.AddSingleton(_ => new CatalogService());
// Apps of other applications. One store per process: its lock holds per instance.
var externalAppNetworks = ExternalAppNetworks.Range(Environment.GetEnvironmentVariable(ExternalAppNetworks.Setting));
var externalAppRefused = ExternalAppNetworks.Refused(Environment.GetEnvironmentVariable(ExternalAppNetworks.RefusedSetting));
builder.Services.AddSingleton(_ => new ExternalAppStore(dbPath, new SecretStore(dbPath, dataDir), externalAppNetworks));
builder.Services.AddSingleton(_ => new TargetService(new TargetStore(dbPath), new SecretStore(dbPath, dataDir),
    Environment.GetEnvironmentVariable("WORKSPACE_DIR") ?? Path.Combine(dataDir, "workspace")));
var externalAppRuntime = Environment.GetEnvironmentVariable("ASPIREUI_EXTERNAL_APPS_RUNTIME")?.Trim() is { Length: > 0 } named ? named : null;
builder.Services.AddHttpForwarder();
builder.Logging.QuietAddresses();
builder.Services.AddSingleton(sp => new ExternalAppProbe(sp.GetRequiredService<TargetService>(), sp.GetRequiredService<ExternalAppStore>(), runtime: externalAppRuntime,
    misconfigured: externalAppNetworks is null ? ExternalAppNetworks.Misconfigured
        : externalAppRefused is null ? ExternalAppNetworks.RefusedMisconfigured : null));
builder.Services.AddSingleton(sp => new ExternalAppBuilder(sp.GetRequiredService<ExternalAppStore>(), sp.GetRequiredService<TargetService>(),
    Path.Combine(Environment.GetEnvironmentVariable("WORKSPACE_DIR") ?? Path.Combine(dataDir, "workspace"), "_external"), refused: externalAppRefused));
builder.Services.AddSingleton(sp =>
{
    var (targets, stacks) = (sp.GetRequiredService<TargetService>(), sp.GetRequiredService<DeploymentStore>());
    return new ExternalAppService(sp.GetRequiredService<ExternalAppStore>(), sp.GetRequiredService<ExternalAppBuilder>(), targets.Find, targets.Docker,
        Path.Combine(Environment.GetEnvironmentVariable("WORKSPACE_DIR") ?? Path.Combine(dataDir, "workspace"), "_external-run"),
        target => ExternalAppService.UsedPorts(target, targets.UsedPortsOn(target), stacks.List()),
        externalAppRuntime, refused: externalAppRefused);
});
builder.Services.AddSingleton(sp =>
{
    var (targets, probe) = (sp.GetRequiredService<TargetService>(), sp.GetRequiredService<ExternalAppProbe>());
    return new ExternalAppSweep(sp.GetRequiredService<ExternalAppStore>(), sp.GetRequiredService<ExternalAppService>(), targets.Find, targets.Docker,
        target => probe.Check(target));
});
builder.Services.AddHostedService(sp => sp.GetRequiredService<ExternalAppSweep>());
// The agent tools check the caller's permissions, which means they need the request.
builder.Services.AddHttpContextAccessor();
// The agent tools are a service in their own right: the MCP transport resolves them, and so does the
// in-app chat. Scoped, because they check the permissions of whoever is asking.
builder.Services.AddSingleton(InstancePaths.FromEnvironment());
builder.Services.AddScoped<McpTools>();
builder.Services.AddMcpServer().WithHttpTransport().WithTools<McpTools>();

// The chat backend, once: an OpenAI-compatible endpoint or a local CLI. Only the http one can call
// tools, so it is registered under both interfaces and the CLI path answers without them.
builder.Services.AddSingleton(_ => new HttpChatClient(new HttpClient { Timeout = TimeSpan.FromMinutes(5) }));
builder.Services.AddSingleton<CliChatClient>();
builder.Services.AddSingleton<IChatClient>(sp =>
    new RoutingChatClient(sp.GetRequiredService<HttpChatClient>(), sp.GetRequiredService<CliChatClient>()));
builder.Services.AddSingleton<IToolChatClient>(sp => sp.GetRequiredService<HttpChatClient>());
builder.Services.AddHostedService<BackupSchedulerService>();

builder.Services.AddAuthentication("smart")
    .AddPolicyScheme("smart", "smart", o => o.ForwardDefaultSelector = ctx =>
        ctx.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? ApiKeyAuthenticationHandler.Scheme : CookieAuthenticationDefaults.AuthenticationScheme)
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.Scheme, null)
    .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, o =>
    {
        o.Cookie.Name = Environment.GetEnvironmentVariable("ASPIREUI_COOKIE_NAME") ?? "aspireui.auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        o.SlidingExpiration = true;
        o.ExpireTimeSpan = TimeSpan.FromDays(7);
        o.Events.OnRedirectToLogin = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask;
        };
        o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
    });
builder.Services.AddAuthorization();
builder.Services.AddOpenApi();

var app = builder.Build();

Seeder.Run();
app.Services.GetRequiredService<ExternalAppBuilder>().Recover();
app.Services.GetRequiredService<ExternalAppService>().Recover();

// First of all: what is sent to an app through its proxy route keeps its path, whatever it looks like. The routing
// comes after it and before everything else, where it is without being written.
app.UseExternalAppProxyPath();
app.UseRouting();

app.MapOpenApi();
app.MapScalarApiReference(o => o.WithTitle("AspireUI API").WithTheme(ScalarTheme.Purple));
app.MapMcp("/api/mcp").RequireAuthorization();

app.UseDefaultFiles();
Action<Microsoft.AspNetCore.StaticFiles.StaticFileResponseContext> cacheHeaders = ctx =>
{
    if (ctx.File.Name.Equals("index.html", StringComparison.OrdinalIgnoreCase))
        ctx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
    else if (ctx.Context.Request.Path.StartsWithSegments("/assets"))
        ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
};
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = cacheHeaders });
var mediaDir = Path.Combine(AppContext.BaseDirectory, "catalog", "media");
if (Directory.Exists(mediaDir))
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(mediaDir),
        RequestPath = "/media",
        OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "public, max-age=604800",
    });
// The terminal is a WebSocket; everything else on this server is a plain request.
app.UseWebSockets();
app.UseAuthentication();
// Before UseAuthorization on purpose: a request that is refused is exactly the kind of activity the
// log is for, and a refusal never reaches anything downstream of the authorization middleware.
app.UseMiddleware<AuditMiddleware>();
app.UseExternalAppToken();
app.UseAuthorization();
app.UseMiddleware<StackLockMiddleware>();
app.MapAuthEndpoints();
app.MapAuditEndpoints();
app.MapInstanceEndpoints();
app.MapPtyEndpoints();
app.MapOidcEndpoints();
app.MapChatEndpoints();
app.MapStackEndpoints();
app.MapExternalAppEndpoints();
app.MapExternalAppAdminEndpoints();
app.MapMethods("/api/{**rest}", new[] { "GET", "HEAD", "POST", "PUT", "DELETE", "PATCH" }, () => Results.NotFound());
app.MapFallbackToFile("index.html", new StaticFileOptions { OnPrepareResponse = cacheHeaders });

app.Run();

public partial class Program { } // expose for WebApplicationFactory
