using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AspireUI.Server.Models;
using AspireUI.Server.Services;
using AspireUI.Server.Services.ExternalApps;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

// The page of whoever runs AspireUI. It sees everybody's apps, so nobody else may come near it, and it can only stop, start,
// remove and read.
[Collection("ServerIntegration")]
public class ExternalAppAdminTests(ExternalAppFactory f) : IClassFixture<ExternalAppFactory>
{
    private const string Admin = "/api/external-admin/";
    private const string Header = "X-AspireUI-Token";
    private static readonly string Revision = new('a', 64);

    private T Get<T>() where T : notnull => f.Services.GetRequiredService<T>();
    private ExternalAppStore Store => Get<ExternalAppStore>();

    private async Task<(HttpClient Client, string Id)> SignedIn(bool isAdmin, params string[] permissions)
    {
        var name = "u" + Guid.NewGuid().ToString("n")[..10];
        var user = Get<UserStore>().Create(name, new PasswordHasher<User>().HashPassword(new("", "", "", false, ""), "supersecret1"), isAdmin);
        if (!isAdmin) Get<UserStore>().SetPermissions(user.Id, [.. permissions]);
        var client = f.CreateClient();
        (await client.PostAsJsonAsync("/api/auth/login", new { username = name, password = "supersecret1" })).EnsureSuccessStatusCode();
        return (client, user.Id);
    }

    /// <summary>A token with an app that runs, deployed by the application itself.</summary>
    private async Task<(ExternalToken Token, ExternalApp App, HttpClient Caller, string Secret)> Running(ExternalAppLimits? limits = null, string owner = "kim", string? target = null)
    {
        var (token, secret) = Store.CreateToken("orders", limits ?? new(), [], target);
        var caller = f.CreateClient();
        caller.DefaultRequestHeaders.Add(Header, secret);
        (await caller.PutAsJsonAsync("/api/external/apps/app-1", new { name = "Orders", owner })).EnsureSuccessStatusCode();
        var app = Store.Find(token.Id, "app-1")!;
        Store.SaveBuild(new(app.Id, Revision, "succeeded", "", "axtest-image:1", null, "now", "now"));
        await Deploy(caller);
        await Settled(app);
        return (token, app, caller, secret);
    }

    private static async Task Deploy(HttpClient caller) =>
        await Again(() => caller.PutAsJsonAsync("/api/external/apps/app-1/environments/live", new { revision = Revision, port = 8080, env = new { API_KEY = "env-secret" } }));

    // The last thing lets go a moment after its state is written.
    private static async Task<HttpResponseMessage> Again(Func<Task<HttpResponseMessage>> ask)
    {
        for (var i = 0; i < 500; i++, await Task.Delay(20))
            if (await ask() is { StatusCode: not HttpStatusCode.Conflict } answer) return answer.EnsureSuccessStatusCode();
        throw new TimeoutException();
    }

    private async Task<ExternalEnvironment> Settled(ExternalApp app)
    {
        for (var i = 0; i < 500; i++, await Task.Delay(20))
            if (Store.GetEnvironment(app.Id, "live") is { State: not "deploying" } row) return row;
        throw new TimeoutException();
    }

    private static async Task<string> Expect(HttpStatusCode status, string code, HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"{response.StatusCode}: {text}");
        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal(code, body.GetProperty("code").GetString());
        return body.GetProperty("message").GetString()!;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> AppOf(HttpClient admin, ExternalApp app) =>
        (await admin.GetFromJsonAsync<JsonElement>(Admin + "apps")).EnumerateArray().Single(a => a.GetProperty("id").GetString() == app.Id);

    private string ComposeFile(ExternalApp app) => File.ReadAllText(Path.Combine(f.WorkspaceDir, "_external-run", app.Id, "live", "compose.yaml"));

    // ---- who

    public static TheoryData<string, string> Routes => new()
    {
        { "GET", "tokens" },
        { "POST", "tokens" },
        { "PUT", "tokens/{tokenId}" },
        { "DELETE", "tokens/{tokenId}" },
        { "GET", "apps" },
        { "POST", "apps/{appId}/{environment}/stop" },
        { "POST", "apps/{appId}/{environment}/start" },
        { "DELETE", "apps/{appId}" },
        { "GET", "apps/{appId}/{environment}/logs" },
        { "POST", "probe" },
    };

    // A route that joins the group has to join the list above, and with it the test below.
    [Fact]
    public void Every_route_for_administrators_is_in_the_list()
    {
        var there = Get<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(e => (Route: "/" + e.RoutePattern.RawText!.TrimStart('/'), Methods: e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["any"]))
            .Where(e => e.Route.StartsWith("/api/external-admin", StringComparison.OrdinalIgnoreCase)).SelectMany(e => e.Methods.Select(m => $"{m} {e.Route}"));
        Assert.Equal(Routes.Select(r => $"{r[0]} {Admin}{r[1]}").Order(StringComparer.Ordinal), there.Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Only_an_admin_gets_in(string method, string route)
    {
        var (token, app, _, secret) = await Running();
        var path = Admin + route.Replace("{tokenId}", token.Id).Replace("{appId}", app.Id).Replace("{environment}", "live");
        async Task<HttpStatusCode> Ask(HttpClient client, Action<HttpRequestMessage>? with = null)
        {
            var request = new HttpRequestMessage(new(method), path);
            if (method is "POST" or "PUT") request.Content = Body("{}");
            with?.Invoke(request);
            return (await client.SendAsync(request)).StatusCode;
        }

        var (user, _) = await SignedIn(false, [.. Perm.All]);
        Assert.Equal(HttpStatusCode.OK, (await user.GetAsync("/api/docker/images")).StatusCode);   // it has them all
        Assert.Equal(HttpStatusCode.Forbidden, await Ask(user));
        Assert.Equal(HttpStatusCode.Unauthorized, await Ask(f.CreateClient()));
        Assert.Equal(HttpStatusCode.Unauthorized, await Ask(f.CreateClient(), r => r.Headers.Add(Header, secret)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Ask(f.CreateClient(), r => r.Headers.Authorization = new("Bearer", secret)));
        // The token of an application gives a user nothing either.
        Assert.Equal(HttpStatusCode.Forbidden, await Ask(user, r => r.Headers.Add(Header, secret)));

        // Somebody who was an administrator when they signed in, and is none any more.
        var (former, id) = await SignedIn(true);
        Get<UserStore>().SetAdmin(id, false);
        Assert.Equal(HttpStatusCode.Forbidden, await Ask(former));
        var (disabled, other) = await SignedIn(true);
        Get<UserStore>().SetDisabled(other, true);
        Assert.Equal(HttpStatusCode.Forbidden, await Ask(disabled));

        Assert.Equal(("running", true), await Settled(app) is var row ? (row.State, row.Wanted) : default);
        Assert.Null(Store.FindToken(token.Id)!.RevokedAt);

        // And an administrator does get in, whatever the answer to an empty body is.
        var (admin, _) = await SignedIn(true);
        Assert.DoesNotContain(await Ask(admin), new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
    }

    [Fact]
    public async Task An_admin_does_not_open_the_routes_of_an_application()
    {
        var (admin, _) = await SignedIn(true);
        foreach (var path in new[] { "info", "apps", "apps/app-1", "apps/app-1/environments/live/proxy/" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("/api/external/" + path)).StatusCode);
    }

    // ---- tokens

    [Fact]
    public async Task The_secret_is_shown_once()
    {
        var (admin, _) = await SignedIn(true);
        f.Log.Clear();
        var made = await admin.PostAsJsonAsync(Admin + "tokens", new { name = "orders", limits = new { maxApps = 3 }, privateOrigins = new[] { "http://192.168.1.5:8080" } });
        Assert.Equal((HttpStatusCode.Created, true), (made.StatusCode, made.Headers.CacheControl?.NoStore));
        var answer = await made.Content.ReadFromJsonAsync<JsonElement>();
        var secret = answer.GetProperty("secret").GetString()!;
        var id = answer.GetProperty("token").GetProperty("id").GetString()!;
        Assert.Matches("\\Aaspireui_ext_[0-9a-f]{64}\\z", secret);
        // It is the one that works, with the limits that were asked for and the usual ones for the rest.
        var caller = f.CreateClient();
        caller.DefaultRequestHeaders.Add(Header, secret);
        var limits = (await caller.GetFromJsonAsync<JsonElement>("/api/external/info")).GetProperty("limits");
        Assert.Equal((3, 512, 1024), (limits.GetProperty("maxApps").GetInt32(), limits.GetProperty("memoryMb").GetInt32(), limits.GetProperty("dataMb").GetInt32()));

        var later = new List<string>
        {
            await admin.GetStringAsync(Admin + "tokens"),
            await admin.GetStringAsync(Admin + "apps"),
            await (await admin.PutAsJsonAsync(Admin + "tokens/" + id, new { limits = new { maxApps = 4 } })).Content.ReadAsStringAsync(),
            await (await admin.PutAsJsonAsync(Admin + "tokens/" + id, new { secret })).Content.ReadAsStringAsync(),
            await (await admin.DeleteAsync(Admin + "tokens/" + id)).Content.ReadAsStringAsync(),
            JsonSerializer.Serialize(Get<AuditStore>().List(limit: 1000)),
        };
        Assert.Contains(id, later[0]);
        Assert.Contains("orders", later[^1]);   // what was done is in the log, under the token's name
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
        Assert.NotEmpty(f.Log);
        foreach (var value in new[] { secret, secret["aspireui_ext_".Length..], hash })
        {
            Assert.All(later, text => Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(f.Log, line => line.Contains(value, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Theory]
    [InlineData("""{"name":"new"}""")]
    [InlineData("""{"secret":"aspireui_ext_0123456789012345678901234567890123456789"}""")]
    [InlineData("""{"id":"other","limits":{"maxApps":1}}""")]
    [InlineData("""{"targetId":"nas","limits":{"maxApps":1}}""")]
    [InlineData("""{"owner":"me","limits":{"maxApps":1}}""")]
    [InlineData("""{"limits":{"maxApps":1,"gpus":1}}""")]
    [InlineData("""{"limits":{"cpus":0}}""")]
    [InlineData("""{"limits":{"cpus":0.001}}""")]
    [InlineData("""{"limits":{"memoryMb":5}}""")]
    [InlineData("""{"limits":{"maxApps":-1}}""")]
    [InlineData("""{"limits":{"dataMb":0,"maxApps":1}}""")]
    [InlineData("""{"limits":{"maxApps":1},"privateOrigins":["http://192.168.1.5"]}""")]
    [InlineData("""{"limits":{"maxApps":1},"privateOrigins":[null]}""")]
    [InlineData("null")]
    [InlineData("{")]
    public async Task Only_limits_and_private_origins_of_a_token_can_be_changed(string body)
    {
        var (admin, _) = await SignedIn(true);
        var (token, secret) = Store.CreateToken("orders", new(), ["https://nas.example.com"], null);
        await Expect(HttpStatusCode.UnprocessableEntity, "external.invalid", await admin.PutAsync(Admin + "tokens/" + token.Id, Body(body)));
        var now = Store.FindToken(token.Id)!;
        Assert.Equal((token.Name, token.Prefix, token.Limits, token.TargetId, "https://nas.example.com"), (now.Name, now.Prefix, now.Limits, now.TargetId, now.PrivateOrigins.Single()));
        Assert.Equal(token.Id, Store.Resolve(secret)?.Id);
    }

    [Fact]
    public async Task A_token_gets_other_limits_and_origins_and_what_is_left_out_stays()
    {
        var (admin, _) = await SignedIn(true);
        var (token, _) = Store.CreateToken("orders", new(DataMb: 7), ["https://nas.example.com"], null);
        (await admin.PutAsJsonAsync(Admin + "tokens/" + token.Id, new { limits = new { cpus = 0.25 } })).EnsureSuccessStatusCode();
        Assert.Equal((new ExternalAppLimits(Cpus: 0.25, DataMb: 7), 1), Store.FindToken(token.Id) is { } one ? (one.Limits, one.PrivateOrigins.Count) : default);
        (await admin.PutAsJsonAsync(Admin + "tokens/" + token.Id, new { privateOrigins = Array.Empty<string>() })).EnsureSuccessStatusCode();
        Assert.Equal((new ExternalAppLimits(Cpus: 0.25, DataMb: 7), 0), Store.FindToken(token.Id) is { } two ? (two.Limits, two.PrivateOrigins.Count) : default);

        // In the very words of the seed.
        const string bad = "http://192.168.1.5";
        Assert.Equal(ExternalAppGateway.Problem([bad]), await Expect(HttpStatusCode.UnprocessableEntity, "external.invalid",
            await admin.PutAsJsonAsync(Admin + "tokens/" + token.Id, new { privateOrigins = new[] { bad } })));
        Assert.Equal(ExternalAppGateway.Problem([bad]), await Expect(HttpStatusCode.UnprocessableEntity, "external.invalid",
            await admin.PostAsJsonAsync(Admin + "tokens", new { name = "x", privateOrigins = new[] { bad } })));
        await Expect(HttpStatusCode.UnprocessableEntity, "external.invalid", await admin.PostAsJsonAsync(Admin + "tokens", new { name = " " }));
        await Expect(HttpStatusCode.UnprocessableEntity, "external.invalid", await admin.PostAsJsonAsync(Admin + "tokens", new { name = "x", targetId = "gone" }));
        await Expect(HttpStatusCode.UnprocessableEntity, "external.invalid", await admin.PostAsJsonAsync(Admin + "tokens", new { name = "x", secret = "mine" }));
        await Expect(HttpStatusCode.NotFound, "external.not_found", await admin.PutAsJsonAsync(Admin + "tokens/none", new { }));
        await Expect(HttpStatusCode.NotFound, "external.not_found", await admin.DeleteAsync(Admin + "tokens/none"));
    }

    [Fact]
    public async Task Lower_limits_count_from_the_next_deploy()
    {
        var (token, app, caller, _) = await Running(new(Cpus: 0.5, MemoryMb: 512, Pids: 100));
        var (admin, _) = await SignedIn(true);
        Assert.Contains("mem_limit: 512m", ComposeFile(app));
        var before = f.Builds.Runs.Count;

        (await admin.PutAsJsonAsync(Admin + "tokens/" + token.Id, new { limits = new { cpus = 0.25, memoryMb = 128, pids = 50 } })).EnsureSuccessStatusCode();

        // Nothing is done to the app that runs.
        Assert.Equal(before, f.Builds.Runs.Count);
        Assert.Contains("mem_limit: 512m", ComposeFile(app));
        Assert.Equal("running", Store.GetEnvironment(app.Id, "live")!.State);

        await Deploy(caller);
        Assert.Equal("running", (await Settled(app)).State);
        foreach (var line in new[] { "mem_limit: 128m", "cpus: 0.25", "pids_limit: 50" }) Assert.Contains(line, ComposeFile(app));
    }

    [Fact]
    public async Task A_revoked_token_leaves_its_apps_running()
    {
        var (token, app, caller, _) = await Running();
        var (admin, _) = await SignedIn(true);
        var before = f.Builds.Runs.Count;

        var revoked = await (await admin.DeleteAsync(Admin + "tokens/" + token.Id)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal((JsonValueKind.String, 1), (revoked.GetProperty("revokedAt").ValueKind, revoked.GetProperty("apps").GetInt32()));
        Assert.Equal(before, f.Builds.Runs.Count);
        Assert.Equal(("running", true), Store.GetEnvironment(app.Id, "live") is { } row ? (row.State, row.Wanted) : default);
        // Nobody reaches the app through AspireUI any more.
        Assert.Equal(HttpStatusCode.Unauthorized, (await caller.GetAsync("/api/external/apps/app-1/environments/live/proxy/")).StatusCode);

        // It stays here with its token, and can be stopped and removed, and only that.
        Assert.True((await AppOf(admin, app)).GetProperty("tokenRevoked").GetBoolean());
        Assert.Contains(token.Id, await admin.GetStringAsync(Admin + "tokens"));
        await Expect(HttpStatusCode.Conflict, "external.revoked", await admin.PutAsJsonAsync(Admin + "tokens/" + token.Id, new { limits = new { maxApps = 1 } }));
        await Again(() => admin.PostAsync($"{Admin}apps/{app.Id}/live/stop", null));
        Assert.Equal(("stopped", false), Store.GetEnvironment(app.Id, "live") is { } stopped ? (stopped.State, stopped.Wanted) : default);
        await Expect(HttpStatusCode.Conflict, "external.revoked", await admin.PostAsync($"{Admin}apps/{app.Id}/live/start", null));
        Assert.Equal(HttpStatusCode.NoContent, (await Again(() => admin.DeleteAsync($"{Admin}apps/{app.Id}"))).StatusCode);
        Assert.Null(Store.FindApp(app.Id));
        Assert.DoesNotContain(token.Id, await admin.GetStringAsync(Admin + "tokens"));   // nothing is left of it to act on
    }

    // ---- apps

    [Fact]
    public async Task An_app_is_seen_stopped_and_started()
    {
        var (token, app, caller, _) = await Running(new(DataMb: 100), owner: "<b>kim</b>");
        var (admin, _) = await SignedIn(true);
        Store.SetUsed(app.Id, "live", 2048);
        Store.SetNote(app.Id, "live", "The note.");
        var before = f.Builds.Runs.Count;
        var seen = await AppOf(admin, app);
        Assert.Equal(before, f.Builds.Runs.Count);   // a list asks no docker
        Assert.Equal(("app-1", "Orders", "<b>kim</b>", "orders", false), (seen.GetProperty("externalId").GetString(), seen.GetProperty("name").GetString(),
            seen.GetProperty("owner").GetString(), seen.GetProperty("token").GetString(), seen.GetProperty("tokenRevoked").GetBoolean()));
        var live = seen.GetProperty("environments")[0];
        Assert.Equal(("live", "running", "The note.", 2048, 100, Revision, $"localhost:{Store.GetEnvironment(app.Id, "live")!.HostPort}"),
            (live.GetProperty("name").GetString(), live.GetProperty("state").GetString(), live.GetProperty("note").GetString(), live.GetProperty("usedKb").GetInt32(),
                live.GetProperty("dataLimitMb").GetInt32(), live.GetProperty("revision").GetString(), live.GetProperty("address").GetString()));
        foreach (var hidden in new[] { "sec:", "API_KEY", "env-secret", Store.Reveal(Store.GetEnvironment(app.Id, "live")!.GatewayKeyRef)! }) Assert.DoesNotContain(hidden, seen.GetRawText());

        await Again(() => admin.PostAsync($"{Admin}apps/{app.Id}/live/stop", null));
        Assert.Equal(("stopped", "An administrator of AspireUI stopped it.", false), Store.GetEnvironment(app.Id, "live") is { } row ? (row.State, row.Reason, row.Wanted) : default);
        Assert.EndsWith("stop --timeout 5", f.Builds.Lines.Last());
        // The application may start it again.
        await Again(() => caller.PostAsync("/api/external/apps/app-1/environments/live/start", null));
        Assert.Equal(("running", null, true), await Settled(app) is var again ? (again.State, again.Reason, again.Wanted) : default);
        await Again(() => admin.PostAsync($"{Admin}apps/{app.Id}/live/stop", null));
        await Again(() => admin.PostAsync($"{Admin}apps/{app.Id}/live/start", null));
        Assert.Equal("running", (await Settled(app)).State);
        Assert.Contains(Get<AuditStore>().List(limit: 1000), a => a.Route == Admin + "apps/{appId}/{environment}/stop" && a.Target == "Orders (<b>kim</b>)");

        await Expect(HttpStatusCode.NotFound, "external.not_found", await admin.PostAsync($"{Admin}apps/{app.Id}/preview/stop", null));
        await Expect(HttpStatusCode.NotFound, "external.not_found", await admin.PostAsync($"{Admin}apps/{app.Id}/staging/stop", null));
        await Expect(HttpStatusCode.NotFound, "external.not_found", await admin.PostAsync($"{Admin}apps/app-1/live/stop", null));
    }

    // The deploy first, and then what a look found; and no version when nobody can say which one runs.
    [Fact]
    public async Task What_the_deploy_said_and_what_a_look_found_are_both_shown()
    {
        var (_, app, caller, _) = await Running();
        var (admin, _) = await SignedIn(true);
        Store.SaveEnvironment(Store.GetEnvironment(app.Id, "live")! with { State = "unhealthy", Reason = "It did not come up.", Seen = "It does not answer.", Revision = "" });

        var seen = (await AppOf(admin, app)).GetProperty("environments")[0];
        Assert.Equal(("It did not come up.", "It does not answer.", JsonValueKind.Null),
            (seen.GetProperty("reason").GetString(), seen.GetProperty("seen").GetString(), seen.GetProperty("revision").ValueKind));
        async Task<JsonElement> Asked() => (await caller.GetFromJsonAsync<JsonElement>("/api/external/apps/app-1")).GetProperty("environments")[0];
        Assert.Equal(("It did not come up.\nIt does not answer.", JsonValueKind.Null),
            await Asked() is var both ? (both.GetProperty("reason").GetString(), both.GetProperty("revision").ValueKind) : default);
        foreach (var (reason, look) in new[] { ("why", null), (null, "why"), ((string?)null, (string?)null) })
        {
            Store.SetState(app.Id, "live", "running", reason, "then", look);
            Assert.Equal(reason ?? look, (await Asked()).GetProperty("reason").GetString());
        }
    }

    // Ended past AspireUI, for example with "docker stop": the next start of AspireUI would start it again.
    [Fact]
    public async Task An_app_that_does_not_run_and_is_still_wanted_can_be_stopped_for_good()
    {
        var (token, app, _, _) = await Running();
        var (admin, _) = await SignedIn(true);
        Store.SetState(app.Id, "live", "stopped", "It does not run on the Docker host.", "then");
        Store.DeleteToken(token.Id);
        Assert.True((await AppOf(admin, app)).GetProperty("environments")[0].GetProperty("wanted").GetBoolean());
        var before = f.Builds.Runs.Count;

        var answer = await Again(() => admin.PostAsync($"{Admin}apps/{app.Id}/live/stop", null));

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.False((await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("environments")[0].GetProperty("wanted").GetBoolean());
        Assert.Equal(("stopped", false, "then"), Store.GetEnvironment(app.Id, "live") is { } row ? (row.State, row.Wanted, row.CheckedAt) : default);
        Assert.EndsWith("stop --timeout 5", Assert.Single(f.Builds.Lines.Skip(before)));   // compose says yes also when there is nothing to stop
    }

    [Fact]
    public async Task An_app_over_its_data_limit_is_not_started_here_either()
    {
        var (_, app, _, _) = await Running();
        var (admin, _) = await SignedIn(true);
        await Again(() => admin.PostAsync($"{Admin}apps/{app.Id}/live/stop", null));
        Store.SaveEnvironment(Store.GetEnvironment(app.Id, "live")! with { OverMb = 5 });
        Assert.Equal("The app keeps more than 5 MB in /data.", await Expect(HttpStatusCode.Conflict, "external.data_limit",
            await admin.PostAsync($"{Admin}apps/{app.Id}/live/start", null)));
        Assert.Equal("stopped", Store.GetEnvironment(app.Id, "live")!.State);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("?data=false", false)]
    [InlineData("?data=true", true)]
    public async Task An_app_is_removed_and_its_data_only_when_that_was_asked_for(string query, bool data)
    {
        var (_, app, _, _) = await Running();
        var (admin, _) = await SignedIn(true);
        await Expect(HttpStatusCode.UnprocessableEntity, "external.invalid", await admin.DeleteAsync($"{Admin}apps/{app.Id}?data=yes"));
        Assert.NotNull(Store.FindApp(app.Id));
        Assert.Equal(HttpStatusCode.NoContent, (await Again(() => admin.DeleteAsync($"{Admin}apps/{app.Id}{query}"))).StatusCode);
        Assert.Null(Store.FindApp(app.Id));
        var volumes = f.Builds.Lines.Where(l => l.StartsWith("volume rm") && l.Contains(app.Id[..12]) && l.EndsWith("_data")).ToList();
        Assert.Equal(data ? 2 : 0, volumes.Count);
    }

    [Fact]
    public async Task The_log_of_an_app_is_text_and_holds_no_key()
    {
        var (_, app, _, secret) = await Running();
        var (admin, _) = await SignedIn(true);
        f.Builds.Compose = (argv, line) =>
        {
            // What the gateway writes could name its key; only the app is asked.
            if (argv.Contains("logs")) { line!("<script>alert(1)</script>"); line("two"); if (argv[^1] != "app") line(Store.Reveal(Store.GetEnvironment(app.Id, "live")!.GatewayKeyRef)!); }
            return new(true, "");
        };
        try
        {
            var answer = await admin.GetAsync($"{Admin}apps/{app.Id}/live/logs?tail=2");
            Assert.Equal(("text/plain", "nosniff"), (answer.Content.Headers.ContentType!.MediaType, answer.Headers.GetValues("X-Content-Type-Options").Single()));
            var text = await answer.Content.ReadAsStringAsync();
            Assert.Equal("<script>alert(1)</script>\ntwo", text);
            foreach (var hidden in new[] { Store.Reveal(Store.GetEnvironment(app.Id, "live")!.GatewayKeyRef)!, secret }) Assert.DoesNotContain(hidden, text);
            Assert.Contains(f.Builds.Lines, l => l.EndsWith("logs --no-color --no-log-prefix --tail 2 app"));
            await admin.GetAsync($"{Admin}apps/{app.Id}/live/logs");
            Assert.EndsWith("--tail 200 app", f.Builds.Lines.Last());
            foreach (var tail in new[] { "0", "2001", "x" })
                await Expect(HttpStatusCode.UnprocessableEntity, "external.invalid", await admin.GetAsync($"{Admin}apps/{app.Id}/live/logs?tail={tail}"));
        }
        finally { f.Builds.Compose = (_, _) => new(true, ""); }
    }

    // One token must not take all of this server's threads, processes and memory.
    [Fact]
    public async Task A_token_gets_eight_answers_at_a_time_and_its_visitors_are_not_counted()
    {
        var (_, _, caller, secret) = await Running();
        var (_, _, other, _) = await Running();
        var reading = 0;
        using var go = new ManualResetEventSlim();
        f.Builds.Compose = (argv, _) => { if (argv.Contains("logs")) { Interlocked.Increment(ref reading); go.Wait(TimeSpan.FromSeconds(60)); } return new(true, ""); };
        try
        {
            const string live = "/api/external/apps/app-1/environments/live/";
            var eight = Enumerable.Range(0, 8).Select(_ => caller.GetAsync(live + "logs")).ToList();
            for (var i = 0; i < 2000 && reading < 8; i++) await Task.Delay(20);
            Assert.Equal(8, reading);

            var ninth = await caller.GetAsync("/api/external/apps");
            Assert.Equal("This token has 8 requests open already. Try again when one of them is answered.", await Expect(HttpStatusCode.TooManyRequests, "external.busy", ninth));
            Assert.Equal(TimeSpan.FromSeconds(1), ninth.Headers.RetryAfter!.Delta);
            Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("/api/external/apps")).StatusCode);
            // Only a real server says by itself how the path was sent.
            var visitor = await f.Server.SendAsync(ctx =>
            {
                ctx.Request.Path = live + "proxy/";
                ctx.Request.Headers[Header] = secret;
                ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.RawTarget = live + "proxy/";
            });
            Assert.Equal(502, visitor.Response.StatusCode);   // on its way to the app, which is none here

            go.Set();
            Assert.All(await Task.WhenAll(eight), a => Assert.Equal(HttpStatusCode.OK, a.StatusCode));
            Assert.Equal(HttpStatusCode.OK, (await caller.GetAsync("/api/external/apps")).StatusCode);
        }
        finally { go.Set(); f.Builds.Compose = (_, _) => new(true, ""); }
    }

    // ---- a Docker host that goes

    /// <summary>A Docker host of its own; nothing asks it, docker is a fake here.</summary>
    private string Box()
    {
        var id = "box-" + Guid.NewGuid().ToString("n")[..8];
        Hosts.Upsert(new(id, "Box", TargetKind.DockerTcp, DockerHost: "tcp://127.0.0.1:9"));
        return id;
    }
    private TargetStore Hosts => new(f.DbPath);

    [Fact]
    public async Task A_docker_host_with_external_apps_on_it_is_not_removed()
    {
        var (admin, _) = await SignedIn(true);
        var box = Box();
        var (token, app, _, _) = await Running(target: box);
        var other = Store.CreateToken("billing", new(), [], box).Token;
        foreach (var i in new[] { 1, 2 }) Store.SaveApp(new(ExternalAppStore.NewAppId(), other.Id, $"app-{i}", "Bills", "kim", new Dictionary<string, string>(), []));   // never deployed
        Store.CreateToken("idle", new(), [], box);
        Store.DeleteToken(token.Id);   // its app runs on
        var before = Store.GetEnvironment(app.Id, "live");

        async Task<string> Refused(Func<Task<HttpResponseMessage>>? what = null)
        {
            var answer = await (what ?? (() => admin.DeleteAsync("/api/targets/" + box)))();
            Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
            return (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString()!;
        }
        // To destroy its machine or to put another one in its place takes the host away too; a new name does not.
        Task<HttpResponseMessage> Put(object body) => admin.PutAsJsonAsync("/api/targets/" + box, body);
        Assert.StartsWith("3 external app(s) are on this target: ", await Refused(() => admin.PostAsync($"/api/targets/{box}/destroy-machine", null)));
        Assert.StartsWith("3 external app(s) are on this target: ", await Refused(() => Put(new { dockerHost = "tcp://127.0.0.2:9" })));
        Assert.Equal("tcp://127.0.0.1:9", Hosts.Get(box)!.DockerHost);
        Assert.Equal(HttpStatusCode.OK, (await Put(new { name = "Box 2", dockerHost = "tcp://127.0.0.1:9" })).StatusCode);
        Assert.Equal("3 external app(s) are on this target: 2 of the token \"billing\", 1 of the token \"orders\" — remove them first on the page External apps", await Refused());
        Assert.NotNull(Hosts.Get(box));
        Assert.Equal(before!.State, Store.GetEnvironment(app.Id, "live")!.State);

        // A token that chose no host has its apps on this machine, also when another one is the default.
        await Running();
        Hosts.SetDefault(box);
        try { Assert.StartsWith("3 external app(s)", await Refused()); }
        finally { Hosts.SetDefault(DeployTarget.LocalId); }

        // Tokens without an app keep no host.
        foreach (var one in Store.ListApps(token.Id).Concat(Store.ListApps(other.Id)).ToList()) Store.DeleteApp(one.Id);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/targets/" + box)).StatusCode);
        Assert.Null(Hosts.Get(box));
        Assert.Equal(JsonValueKind.Null, (await admin.GetFromJsonAsync<JsonElement>(Admin + "tokens")).EnumerateArray()
            .Single(t => t.GetProperty("name").GetString() == "idle").GetProperty("target").ValueKind);
    }

    [Fact]
    public async Task Of_an_app_whose_docker_host_is_gone_only_the_records_can_be_removed()
    {
        var (admin, _) = await SignedIn(true);
        var box = Box();
        var (token, app, caller, _) = await Running(target: box);
        Assert.False((await AppOf(admin, app)).GetProperty("hostGone").GetBoolean());
        var (folder, key) = (Path.Combine(f.WorkspaceDir, "_external-run", app.Id), Store.GetEnvironment(app.Id, "live")!.GatewayKeyRef);
        Assert.True(Directory.Exists(folder));   // its compose file holds the values of the app
        Hosts.Delete(box);   // as before AspireUI refused that
        var runs = f.Builds.Runs.Count;

        var seen = await AppOf(admin, app);
        Assert.True(seen.GetProperty("hostGone").GetBoolean());
        Assert.Equal([$"axtest-{app.Id[..12]}-live", $"axtest-{app.Id[..12]}-preview"], seen.GetProperty("projects").EnumerateArray().Select(p => p.GetString()));
        foreach (var what in new[] { "stop", "start" })
            Assert.Equal("The Docker host of this token does not exist.",
                await Expect(HttpStatusCode.ServiceUnavailable, "external.not_ready", await admin.PostAsync($"{Admin}apps/{app.Id}/live/{what}", null)));
        // The application is told who can do something, and nothing is forgotten on its word.
        Assert.Contains("An administrator of AspireUI can remove its records.",
            await Expect(HttpStatusCode.ServiceUnavailable, "external.not_ready", await caller.DeleteAsync("/api/external/apps/app-1")));
        // Nobody is told that data is gone which is still there.
        Assert.Contains("data", await Expect(HttpStatusCode.ServiceUnavailable, "external.not_ready", await admin.DeleteAsync($"{Admin}apps/{app.Id}?data=true")));
        Assert.Equal("running", Store.GetEnvironment(app.Id, "live")!.State);
        Assert.Single(Store.ListApps(token.Id));

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"{Admin}apps/{app.Id}")).StatusCode);

        Assert.Equal((null, null, null), (Store.FindApp(app.Id), Store.GetEnvironment(app.Id, "live"), Store.Reveal(key)));
        Assert.Empty(Store.ListApps(token.Id));
        Assert.False(Directory.Exists(folder));
        Assert.Equal(runs, f.Builds.Runs.Count);   // no other host is asked in its place
        Assert.Contains(Get<AuditStore>().List(limit: 1000), a => a.Route == Admin + "apps/{appId}" && a.Status == 204 && a.TargetId == app.Id && a.Target == "Orders (kim), records only");
    }

    // A fault of the network never makes AspireUI forget what it runs.
    [Fact]
    public async Task An_app_whose_docker_host_does_not_answer_keeps_its_records()
    {
        var (admin, _) = await SignedIn(true);
        var (token, app, _, _) = await Running(target: Box());
        await Again(() => admin.PostAsync($"{Admin}apps/{app.Id}/live/stop", null));
        f.Builds.Unreachable = true;
        try
        {
            Assert.False((await AppOf(admin, app)).GetProperty("hostGone").GetBoolean());
            await Expect(HttpStatusCode.ServiceUnavailable, "external.not_ready", await admin.DeleteAsync($"{Admin}apps/{app.Id}"));
        }
        finally { f.Builds.Unreachable = false; }
        Assert.NotNull(Store.GetEnvironment(app.Id, "live"));
        Assert.Single(Store.ListApps(token.Id));
        Assert.DoesNotContain(Get<AuditStore>().List(limit: 1000), a => a.TargetId == app.Id && a.Target!.Contains("records only"));
    }

    // ---- the probe

    [Fact]
    public async Task The_probe_says_whether_a_host_qualifies_and_why_not()
    {
        var (admin, _) = await SignedIn(true);
        async Task<(string?, string?, string?)> Probe(object body) =>
            await (await admin.PostAsJsonAsync(Admin + "probe", body)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>() is var said
                ? (said.GetProperty("target").GetString(), said.GetProperty("result").GetString(), said.GetProperty("reason").GetString()) : default;
        var name = Get<TargetService>().Resolve(null).Name;
        var (version, compose) = (f.Docker.Answers["version"], f.Docker.Answers["compose"]);
        try
        {
            Assert.Equal((name, "ok", null), await Probe(new { }));
            f.Docker.Answers["compose"] = new(true, "2.20.0");
            Assert.Equal((name, "no", "Docker Compose 2.20.0 is too old. Update the compose plugin to 2.23.1 or newer."), await Probe(new { targetId = "local" }));
            f.Docker.Answers["version"] = new(false, "Cannot connect to the Docker daemon at tcp://10.1.2.3:2376");
            Assert.Equal((name, "unknown", "Docker does not answer. Start Docker Engine on this host."), await Probe(new { }));
        }
        finally
        {
            (f.Docker.Answers["version"], f.Docker.Answers["compose"]) = (version, compose);
            await Probe(new { });
        }
        await Expect(HttpStatusCode.UnprocessableEntity, "external.invalid", await admin.PostAsJsonAsync(Admin + "probe", new { targetId = "gone" }));
        await Expect(HttpStatusCode.UnprocessableEntity, "external.invalid", await admin.PostAsJsonAsync(Admin + "probe", new { image = "alpine" }));
    }
}
