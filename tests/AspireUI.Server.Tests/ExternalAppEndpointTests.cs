using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AspireUI.Server.Models;
using AspireUI.Server.Services;
using AspireUI.Server.Services.ExternalApps;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>The real sign-in, a Docker host that only answers from a list, and every log line kept.</summary>
public class ExternalAppFactory : NoAuthTestFactory
{
    internal ExternalAppProbeTests.FakeHost Docker { get; } = new();
    internal ExternalAppBuildTests.FakeDocker Builds { get; } = new();
    internal ConcurrentQueue<string> Log { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        // By configuration: SetMinimumLevel does nothing where appsettings.json has a default.
        builder.ConfigureAppConfiguration(c => c.AddInMemoryCollection([new("Logging:LogLevel:Default", "Trace")]));
        builder.ConfigureLogging(l => l.AddProvider(new Lines(Log)));
        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton(_ => Docker.Probe);
            s.AddSingleton(sp => new ExternalAppBuilder(sp.GetRequiredService<ExternalAppStore>(), sp.GetRequiredService<TargetService>().Find,
                Builds.Run, Path.Combine(WorkspaceDir, "_external"), "axtest-"));
            s.AddSingleton(sp => new ExternalAppService(sp.GetRequiredService<ExternalAppStore>(), sp.GetRequiredService<ExternalAppBuilder>(),
                sp.GetRequiredService<TargetService>().Find, Builds.Run, Path.Combine(WorkspaceDir, "_external-run"), _ => [],
                answers: (_, _, _) => Task.FromResult(true), namePrefix: "axtest-"));
            // It would look for the rows of these tests on the real docker. This one knows a store without any.
            s.AddSingleton(_ =>
            {
                var none = Path.Combine(Directory.CreateTempSubdirectory("aspireui-ext-").FullName, "none.db");
                return new ExternalAppSweep(new(none, new SecretStore(none)), null!, _ => null, Builds.Run, _ => throw new InvalidOperationException());
            });
        });
    }

    [ProviderAlias("Console")]   // gets what the console gets
    private sealed class Lines(ConcurrentQueue<string> log) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull { log.Enqueue(state.ToString() ?? ""); return null; }
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            log.Enqueue(formatter(state, exception) + exception);
        public void Dispose() { }
    }
}

// The token is the whole trust boundary of external apps: it opens its own apps and nothing else, and
// nothing else opens them.
[Collection("ServerIntegration")]
public class ExternalAppEndpointTests(ExternalAppFactory f) : IClassFixture<ExternalAppFactory>
{
    private const string Header = "X-AspireUI-Token";
    private static readonly string Revision = new('a', 64);

    private T Get<T>() where T : notnull => f.Services.GetRequiredService<T>();

    private (ExternalToken Token, string Secret, HttpClient Client) Caller(string name = "orders",
        ExternalAppLimits? limits = null, string? target = null)
    {
        var (token, secret) = Get<ExternalAppStore>().CreateToken(name, limits ?? new(), [], target);
        var client = f.CreateClient();
        client.DefaultRequestHeaders.Add(Header, secret);
        return (token, secret, client);
    }

    private static object App(string name = "Orders", string owner = "kim@tenant-a") =>
        new { name, owner, labels = new { tenant = "a" }, keep = new[] { Revision } };

    private static async Task<string> Expect(HttpStatusCode status, string code, HttpResponseMessage response)
    {
        Assert.Equal(status, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["code", "message"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(code, body.GetProperty("code").GetString());
        return body.GetProperty("message").GetString()!;
    }

    [Fact]
    public async Task Without_a_token_there_is_no_answer()
    {
        var (token, secret, _) = Caller();
        var user = Get<UserStore>().Create("api-user-" + Guid.NewGuid().ToString("n")[..6], "x", isAdmin: true);
        var (userToken, _) = Get<ApiTokenStore>().Create(user.Id, "ci");
        var (revoked, revokedSecret) = Get<ExternalAppStore>().CreateToken("revoked", new(), [], null);
        Get<ExternalAppStore>().DeleteToken(revoked.Id);

        // The user's token is a good one, only not here; and the other way round.
        var asUser = f.CreateClient();
        asUser.DefaultRequestHeaders.Authorization = new("Bearer", userToken);
        Assert.Equal(HttpStatusCode.OK, (await asUser.GetAsync("/api/stacks")).StatusCode);

        async Task Refused(HttpClient client, string? header)
        {
            foreach (var (method, path) in new[] { ("GET", "info"), ("GET", "apps"), ("GET", "apps/x"), ("PUT", "apps/x"), ("DELETE", "apps/x"), ("GET", "nothing"), ("POST", "apps/x") })
            {
                var request = new HttpRequestMessage(new(method), "/api/external/" + path);
                if (header is not null) request.Headers.Add(Header, header);
                // Not even read: what is wrong with a body is said to a caller with a token only.
                if (method == "PUT") request.Content = new StringContent("{", Encoding.UTF8, "application/json");
                await Expect(HttpStatusCode.Unauthorized, "external.unauthorized", await client.SendAsync(request));
            }
        }

        await Refused(f.CreateClient(), null);
        await Refused(f.CreateClient(), "aspireui_ext_wrong");
        await Refused(f.CreateClient(), token.Prefix);
        await Refused(f.CreateClient(), revokedSecret);
        await Refused(f.CreateClient(), userToken);
        await Refused(asUser, null);
        var bearer = f.CreateClient();
        bearer.DefaultRequestHeaders.Authorization = new("Bearer", secret);
        await Refused(bearer, null);

        var session = f.CreateClient();
        var login = await session.PostAsJsonAsync("/api/auth/login", new { username = SignedUp(), password = "supersecret1" });
        login.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await session.GetAsync("/api/stacks")).StatusCode);
        await Refused(session, null);
    }

    /// <summary>A body that notices when it is read.</summary>
    private sealed class Watched() : MemoryStream(Encoding.UTF8.GetBytes("{}"))
    {
        public bool WasRead { get; private set; }
        public override int Read(byte[] buffer, int offset, int count) { WasRead = true; return base.Read(buffer, offset, count); }
        public override int Read(Span<byte> buffer) { WasRead = true; return base.Read(buffer); }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken stop) { WasRead = true; return base.ReadAsync(buffer, offset, count, stop); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken stop = default) { WasRead = true; return base.ReadAsync(buffer, stop); }
    }

    // Every route of the group, also one that is added later and binds its body.
    [Fact]
    public async Task No_body_is_read_before_the_token_is_known()
    {
        var routes = Get<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => ("/" + e.RoutePattern.RawText!.TrimStart('/')).StartsWith("/api/external/", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.True(routes.Count >= 6, $"only {routes.Count} routes were found");

        foreach (var route in routes)
            foreach (var method in route.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["POST"])
            {
                var body = new Watched();
                var path = "/" + Regex.Replace(route.RoutePattern.RawText!.TrimStart('/'), @"\{[^}]*\}", "1");
                var answer = await f.Server.SendAsync(ctx =>
                {
                    ctx.Request.Method = method;
                    ctx.Request.Path = path;
                    ctx.Request.ContentType = "application/json";
                    ctx.Request.ContentLength = body.Length;
                    ctx.Request.Body = body;
                });
                Assert.True(answer.Response.StatusCode == 401 && !body.WasRead, $"{method} {path}: {answer.Response.StatusCode}, body read: {body.WasRead}");
            }
    }

    private string SignedUp()
    {
        var name = "session-" + Guid.NewGuid().ToString("n")[..6];
        var hash = new Microsoft.AspNetCore.Identity.PasswordHasher<User>().HashPassword(new("", "", "", false, ""), "supersecret1");
        Get<UserStore>().Create(name, hash, isAdmin: true);
        return name;
    }

    // What anyone reaches, with or without a token. A route that joins this list by accident fails the test.
    private static readonly string[] OpenToAnyone =
    [
        "/api/auth/login",
        "/api/auth/login/2fa",
        "/api/auth/logout",
        "/api/auth/setup",
        "/api/auth/sso",
        "/api/auth/sso/callback",
        "/api/auth/sso/start",
        "/api/auth/status",
        "/api/clone-hook/{token}",
        "/api/env/health",
        "/api/git/hook/{token}",
        "/api/hook/{token}",
        "/api/image-hook/{token}",
        "/api/retrieve/apps",
        "/api/{**rest}",
        "/openapi/{documentName}.json",
        "/scalar/favicon.svg",
        "/scalar/scalar.aspnetcore.js",
        "/scalar/scalar.js",
        "/scalar/{documentName?}",
        "/{*path:nonfile}",
    ];

    [Fact]
    public async Task The_token_is_nobody_on_every_other_route()
    {
        var (_, secret, _) = Caller();
        var header = f.CreateClient();
        header.DefaultRequestHeaders.Add(Header, secret);
        var bearer = f.CreateClient();
        bearer.DefaultRequestHeaders.Authorization = new("Bearer", secret);

        var routes = Get<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(e => (Endpoint: e, Route: "/" + e.RoutePattern.RawText!.TrimStart('/')))
            .Where(r => r.Route != "/api/external" && !r.Route.StartsWith("/api/external/")).ToList();
        var guarded = routes.Where(r => r.Endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null
            && r.Endpoint.Metadata.GetMetadata<IAuthorizeData>() is not null).ToList();

        var open = routes.Except(guarded).Select(r => r.Route).Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.True(open.SequenceEqual(OpenToAnyone), "open to anyone: " + string.Join(" ", open));
        Assert.True(guarded.Count > 150, $"only {guarded.Count} routes were found");
        Assert.Contains(guarded, r => r.Route.StartsWith("/api/mcp"));

        var wrong = new List<string>();
        foreach (var (endpoint, route) in guarded)
        {
            var path = Regex.Replace(route, @"\{[^}]*\}", "1");
            foreach (var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"])
                foreach (var client in new[] { header, bearer })
                {
                    var request = new HttpRequestMessage(new(method), path);
                    if (method is not ("GET" or "HEAD")) request.Content = JsonContent.Create(new { });
                    var status = (await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead)).StatusCode;
                    if (status != HttpStatusCode.Unauthorized) wrong.Add($"{method} {path}: {status}");
                }
        }
        Assert.Empty(wrong);
    }

    [Fact]
    public async Task An_app_of_another_token_does_not_exist()
    {
        var (mine, _, me) = Caller("mine");
        var (theirs, _, other) = Caller("theirs");
        (await me.PutAsJsonAsync("/api/external/apps/app-1", App())).EnsureSuccessStatusCode();
        var before = Get<ExternalAppStore>().Find(mine.Id, "app-1")!;

        var foreign = await other.GetAsync("/api/external/apps/app-1");
        var unknown = await other.GetAsync("/api/external/apps/never-made");
        await Expect(HttpStatusCode.NotFound, "external.not_found", foreign);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await foreign.Content.ReadAsStringAsync());
        Assert.Equal("[]", await other.GetStringAsync("/api/external/apps"));
        Assert.Equal(HttpStatusCode.NoContent, (await other.DeleteAsync("/api/external/apps/app-1")).StatusCode);

        (await other.PutAsJsonAsync("/api/external/apps/app-1", App("Theirs"))).EnsureSuccessStatusCode();
        Assert.NotEqual(before.Id, Get<ExternalAppStore>().Find(theirs.Id, "app-1")!.Id);
        Assert.Equal(HttpStatusCode.NoContent, (await other.DeleteAsync("/api/external/apps/app-1")).StatusCode);

        var after = Get<ExternalAppStore>().Find(mine.Id, "app-1")!;
        Assert.Equal((before.Id, "Orders"), (after.Id, after.Name));
        Assert.Equal(HttpStatusCode.OK, (await me.GetAsync("/api/external/apps/app-1")).StatusCode);
    }

    [Fact]
    public async Task An_app_is_created_changed_read_and_deleted()
    {
        var (token, _, client) = Caller();
        (await client.PutAsJsonAsync("/api/external/apps/app-1", App())).EnsureSuccessStatusCode();
        var store = Get<ExternalAppStore>();
        var app = store.Find(token.Id, "app-1")!;
        store.SaveBuild(new(app.Id, Revision, "failed", "the build log", "image:1", "no Dockerfile", "now", "later"));
        store.SaveEnvironment(new(app.Id, "live", Revision, "running", null, 20001, store.Keep("gateway-key", "test"),
            new(Revision, 8080, null, [], new Dictionary<string, string> { ["API_KEY"] = "env-value" }, null, null, null), true, null));

        var text = await client.GetStringAsync("/api/external/apps/app-1");
        var read = JsonDocument.Parse(text).RootElement;
        Assert.Equal(("app-1", "Orders", "kim@tenant-a", "a", Revision), (read.GetProperty("externalId").GetString(), read.GetProperty("name").GetString(),
            read.GetProperty("owner").GetString(), read.GetProperty("labels").GetProperty("tenant").GetString(), read.GetProperty("keep")[0].GetString()));
        Assert.Equal(("live", "running"), (read.GetProperty("environments")[0].GetProperty("name").GetString(), read.GetProperty("environments")[0].GetProperty("state").GetString()));
        Assert.Equal(("failed", "no Dockerfile"), (read.GetProperty("builds")[0].GetProperty("state").GetString(), read.GetProperty("builds")[0].GetProperty("error").GetString()));
        Assert.Equal($"[{text}]", await client.GetStringAsync("/api/external/apps"));
        foreach (var hidden in new[] { "the build log", "sec:", "API_KEY", "20001", app.Id }) Assert.DoesNotContain(hidden, text);

        // What a PUT leaves out is empty afterwards.
        (await client.PutAsJsonAsync("/api/external/apps/app-1", new { name = "Renamed", owner = "kim" })).EnsureSuccessStatusCode();
        var changed = store.Find(token.Id, "app-1")!;
        Assert.Equal((app.Id, "Renamed", 0, 0), (changed.Id, changed.Name, changed.Labels.Count, changed.Keep.Count));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/external/apps/app-1")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/external/apps/app-1")).StatusCode);
        await Expect(HttpStatusCode.NotFound, "external.not_found", await client.GetAsync("/api/external/apps/app-1"));
        Assert.Empty(store.ListEnvironments(app.Id));
        await Expect(HttpStatusCode.NotFound, "external.not_found", await client.GetAsync("/api/external/nothing"));
        await Expect(HttpStatusCode.NotFound, "external.not_found", await client.PostAsync("/api/external/apps/app-1", null));
    }

    public static TheoryData<string, string> Invalid => new()
    {
        { "App", """{"name":"a","owner":"b"}""" },
        { "a_b", """{"name":"a","owner":"b"}""" },
        { "a%0A", """{"name":"a","owner":"b"}""" },
        { new string('a', 65), """{"name":"a","owner":"b"}""" },
        { "app", "" },
        { "app", "null" },
        { "app", "{" },
        { "app", """{"name":1,"owner":"b"}""" },
        { "app", """{"owner":"b"}""" },
        { "app", """{"name":" ","owner":"b"}""" },
        { "app", """{"name":"a"}""" },
        { "app", """{"name":"a\nb","owner":"b"}""" },
        { "app", """{"name":"a","owner":"b\u0000"}""" },
        { "app", $$"""{"name":"{{new string('n', 201)}}","owner":"b"}""" },
        { "app", """{"name":"a","owner":"b","labels":{"x":null}}""" },
        { "app", """{"name":"a","owner":"b","labels":{"x":"\u001b[2J"}}""" },
        { "app", """{"name":"a","owner":"b","keep":["latest"]}""" },
        { "app", """{"name":"a","owner":"b","keep":[null]}""" },
        { "app", $$"""{"name":"a","owner":"b","keep":[{{string.Join(',', Enumerable.Range(0, 11).Select(i => $"\"{i:x64}\""))}}]}""" },
        // Seen by nobody, and what stands behind them is read the other way round.
        { "app", """{"name":"a\u202egpj.exe","owner":"b"}""" },
        { "app", """{"name":"a","owner":"b\u200b"}""" },
        { "app", """{"name":"a","owner":"\udb40\udc41b"}""" },
        { "app", """{"name":"a","owner":"b","labels":{"x":"\u2066y"}}""" },
        { "app", $$"""{"name":"a","owner":"b","more":"{{new string('n', 70_000)}}"}""" },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public async Task What_is_not_valid_is_refused(string id, string body)
    {
        var (token, _, client) = Caller();

        await Expect(HttpStatusCode.UnprocessableEntity, "external.invalid",
            await client.PutAsync("/api/external/apps/" + id, new StringContent(body, Encoding.UTF8, "application/json")));

        Assert.Empty(Get<ExternalAppStore>().ListApps(token.Id));
    }

    [Fact]
    public async Task More_apps_than_the_token_allows_are_refused()
    {
        var (token, _, client) = Caller(limits: new(MaxApps: 2));
        (await client.PutAsJsonAsync("/api/external/apps/one", App())).EnsureSuccessStatusCode();

        // At once, because a count that is read before the row is written lets both through.
        var both = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => client.PutAsJsonAsync($"/api/external/apps/more-{i}", App())));
        Assert.Single(both, r => r.StatusCode == HttpStatusCode.OK);
        foreach (var refused in both.Where(r => r.StatusCode != HttpStatusCode.OK))
            Assert.Contains("2", await Expect(HttpStatusCode.Conflict, "external.limit", refused));

        (await client.PutAsJsonAsync("/api/external/apps/one", App("Changed"))).EnsureSuccessStatusCode();
        Assert.Equal("Changed", Get<ExternalAppStore>().Find(token.Id, "one")!.Name);
        Assert.Equal(2, Get<ExternalAppStore>().ListApps(token.Id).Count);

        await client.DeleteAsync("/api/external/apps/one");
        (await client.PutAsJsonAsync("/api/external/apps/three", App())).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task The_same_app_created_twice_at_once_is_one_app()
    {
        var (token, _, client) = Caller();
        for (var i = 0; i < 10; i++)
        {
            var both = await Task.WhenAll(client.PutAsJsonAsync($"/api/external/apps/app-{i}", App("A")),
                client.PutAsJsonAsync($"/api/external/apps/app-{i}", App("B")));
            Assert.All(both, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        }
        Assert.Equal(10, Get<ExternalAppStore>().ListApps(token.Id).Count);
    }

    [Fact]
    public async Task Nothing_is_created_on_a_host_that_failed_the_probe()
    {
        var (token, _, client) = Caller();
        (await client.PutAsJsonAsync("/api/external/apps/before", App())).EnsureSuccessStatusCode();
        var info = await client.GetFromJsonAsync<JsonElement>("/api/external/info");
        Assert.True(info.GetProperty("ready").GetBoolean());
        Assert.Equal(20, info.GetProperty("limits").GetProperty("maxApps").GetInt32());
        Assert.Equal(["limits", "ready", "reason"], info.EnumerateObject().Select(p => p.Name));

        var local = Get<TargetService>().Resolve(null);
        var good = f.Docker.Answers["version"];
        f.Docker.Answers["version"] = new(false, "Cannot connect to the Docker daemon at tcp://10.1.2.3:2376");
        try
        {
            await Get<ExternalAppProbe>().Check(local, refresh: true);

            var reason = await Expect(HttpStatusCode.ServiceUnavailable, "external.not_ready",
                await client.PutAsJsonAsync("/api/external/apps/app-1", App()));
            Assert.Contains("Docker does not answer", reason);
            Assert.DoesNotContain("10.1.2.3", reason);
            Assert.Null(Get<ExternalAppStore>().Find(token.Id, "app-1"));

            // What is there can be read, changed and removed, and the caller learns why nothing is created.
            info = await client.GetFromJsonAsync<JsonElement>("/api/external/info");
            Assert.False(info.GetProperty("ready").GetBoolean());
            Assert.Equal(reason, info.GetProperty("reason").GetString());
            Assert.Contains("before", await client.GetStringAsync("/api/external/apps"));
            (await client.PutAsJsonAsync("/api/external/apps/before", App("Changed"))).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/external/apps/before")).StatusCode);
        }
        finally
        {
            f.Docker.Answers["version"] = good;
            await Get<ExternalAppProbe>().Check(local, refresh: true);
        }
    }

    // A change that comes after a delete makes a new app, and that needs a host that passed.
    [Fact]
    public void An_app_that_is_gone_is_not_made_again_by_a_change()
    {
        var store = Get<ExternalAppStore>();
        var (token, _, _) = Caller();
        var app = new ExternalApp(ExternalAppStore.NewAppId(), token.Id, "app-1", "Orders", "kim", new Dictionary<string, string>(), []);

        Assert.Null(store.PutApp(app, maxApps: null));
        Assert.Empty(store.ListApps(token.Id));
        Assert.NotNull(store.PutApp(app, maxApps: 1));
        Assert.Equal("Changed", store.PutApp(app with { Name = "Changed" }, maxApps: null)!.Name);
        store.DeleteApp(app.Id);
        Assert.Null(store.PutApp(app, maxApps: null));
    }

    // TargetService falls back to this machine for a target it does not know.
    [Fact]
    public async Task A_token_for_a_host_that_is_gone_creates_nothing()
    {
        var (_, _, client) = Caller(target: "removed-box");

        Assert.Contains("does not exist", await Expect(HttpStatusCode.ServiceUnavailable, "external.not_ready",
            await client.PutAsJsonAsync("/api/external/apps/app-1", App())));
    }

    // Trying again would never help, so it is not said; the app goes on counting.
    [Fact]
    public async Task An_app_whose_host_is_gone_is_kept_and_an_operator_has_to_act()
    {
        var (token, _, client) = Caller(limits: new(MaxApps: 1), target: "removed-box");
        var store = Get<ExternalAppStore>();
        store.SaveApp(new(ExternalAppStore.NewAppId(), token.Id, "app-1", "Orders", "kim", new Dictionary<string, string>(), []));

        var reason = await Expect(HttpStatusCode.ServiceUnavailable, "external.not_ready", await client.DeleteAsync("/api/external/apps/app-1"));
        Assert.Contains("An administrator of AspireUI can remove its records.", reason);
        Assert.DoesNotContain("later", reason);
        Assert.Single(store.ListApps(token.Id));

        store.SaveToken(token with { TargetId = null });
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/external/apps/app-1")).StatusCode);
        (await client.PutAsJsonAsync("/api/external/apps/app-2", App())).EnsureSuccessStatusCode();
    }

    // The host fails the probe, so what comes after the delete may not make the app again.
    [Fact]
    public async Task A_change_that_races_a_delete_does_not_bring_the_app_back()
    {
        var (token, _, client) = Caller();
        var local = Get<TargetService>().Resolve(null);
        var good = f.Docker.Answers["version"];
        try
        {
            f.Docker.Answers["version"] = new(false, "no");
            await Get<ExternalAppProbe>().Check(local, refresh: true);
            for (var i = 0; i < 20; i++)
            {
                Get<ExternalAppStore>().SaveApp(new(ExternalAppStore.NewAppId(), token.Id, "app-1", "Orders", "kim", new Dictionary<string, string>(), []));
                var delete = client.DeleteAsync("/api/external/apps/app-1");
                var changes = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.PutAsJsonAsync("/api/external/apps/app-1", App("Changed"))));
                Assert.Equal(HttpStatusCode.NoContent, (await delete).StatusCode);
                Assert.All(changes, c => Assert.Contains(c.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable }));
                Assert.Null(Get<ExternalAppStore>().Find(token.Id, "app-1"));
            }
        }
        finally
        {
            f.Docker.Answers["version"] = good;
            await Get<ExternalAppProbe>().Check(local, refresh: true);
        }
    }

    [Fact]
    public async Task The_audit_names_token_and_owner_and_no_secret()
    {
        var (token, secret, client) = Caller("audited");
        // To the last level, or the silence would prove little.
        Assert.True(Get<ILoggerFactory>().CreateLogger("AspireUI").IsEnabled(LogLevel.Trace));
        f.Log.Clear();
        (await client.PutAsJsonAsync("/api/external/apps/app-1", App("Orders", "kim@tenant-a"))).EnsureSuccessStatusCode();
        await client.GetAsync("/api/external/apps/app-1");
        await client.DeleteAsync("/api/external/apps/app-1");
        var wrong = f.CreateClient();
        wrong.DefaultRequestHeaders.Add(Header, "aspireui_ext_not-a-token");
        await wrong.DeleteAsync("/api/external/apps/app-1");

        var rows = Get<AuditStore>().List(userId: token.Id);
        Assert.Equal([("DELETE", 204), ("PUT", 200)], rows.Select(r => (r.Method, r.Status)));
        Assert.All(rows, r => Assert.Equal(("audited", "Orders (kim@tenant-a)", "/api/external/apps/{externalId}"), (r.User, r.Target, r.Route)));
        var refused = Get<AuditStore>().List(limit: 1).Single();
        Assert.Equal(("unknown token", 401), (refused.User, refused.Status));

        Assert.NotEmpty(f.Log);
        foreach (var value in new[] { secret, secret["aspireui_ext_".Length..], "aspireui_ext_not-a-token" })
        {
            Assert.DoesNotContain(value, JsonSerializer.Serialize(Get<AuditStore>().List(limit: 1000)));
            Assert.DoesNotContain(f.Log, line => line.Contains(value));
        }
    }

    // A visitor's requests to an app are no activity of the application.
    [Theory]
    [InlineData("/api/external/apps/{externalId}/environments/{name}/proxy/{**path}", 0)]
    [InlineData("/api/external/apps/{externalId}/environments/{name}", 1)]
    [InlineData("/api/stacks/{id}/proxy/{**path}", 1)]
    public async Task Requests_that_are_passed_on_to_an_app_leave_no_row(string route, int rows)
    {
        var audit = new AuditStore(":memory:");
        var middleware = new AuditMiddleware(_ => Task.CompletedTask, audit, Get<StackStore>(), Get<DeploymentStore>(), Get<SettingsStore>());
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/api/external/apps/proxy";
        ctx.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(route), 0, null, null));

        await middleware.InvokeAsync(ctx);

        Assert.Equal(rows, audit.Count());
    }
}
