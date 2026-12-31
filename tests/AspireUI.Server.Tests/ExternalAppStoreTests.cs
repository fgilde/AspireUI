using System.Text;
using AspireUI.Server.Models;
using AspireUI.Server.Services;
using AspireUI.Server.Services.ExternalApps;
using Microsoft.Data.Sqlite;

public class ExternalAppStoreTests
{
    private static readonly string Revision = new('a', 64);

    private static (ExternalAppStore Store, string Db) Fresh()
    {
        var root = Path.Combine(Path.GetTempPath(), "aspireui-ext-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var db = Path.Combine(root, "t.db");
        return (new ExternalAppStore(db, new SecretStore(db)), db);
    }

    // The database and whatever sqlite keeps next to it, as text.
    private static string Raw(string db) => string.Concat(Directory.GetFiles(Path.GetDirectoryName(db)!).Select(f =>
    {
        using var file = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file, Encoding.Latin1);
        return reader.ReadToEnd();
    }));

    private static object? Sql(string db, string sql)
    {
        using var conn = new SqliteConnection($"Data Source={db}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static int Secrets(string db) => Convert.ToInt32(Sql(db, "SELECT count(*) FROM secrets"));

    private static ExternalToken Token(ExternalAppStore store, string name = "orders") =>
        store.CreateToken(name, new ExternalAppLimits(), [], null).Token;

    private static ExternalApp App(string tokenId, string externalId = "app-1") =>
        new(ExternalAppStore.NewAppId(), tokenId, externalId, "Orders", "kim", new Dictionary<string, string> { ["tenant"] = "a" }, [Revision]);

    private static ExternalEnvironment Environment(ExternalAppStore store, string appId, params (string, string)[] env) =>
        new(appId, "live", Revision, "deploying", null, 20001, store.Keep("gateway-key", "test"),
            new ExternalDeploy(Revision, 8080, "/health", ["https://api.example.com"], env.ToDictionary(e => e.Item1, e => e.Item2), 0.25, null, null),
            true, null);

    [Fact]
    public void A_database_of_an_earlier_build_can_be_seeded()
    {
        var (first, db) = Fresh();
        var kept = Token(first, "kept");
        Sql(db, "ALTER TABLE external_tokens DROP COLUMN seeded");

        var store = new ExternalAppStore(db, new SecretStore(db));

        Assert.True(store.SeedToken("external", new string('v', 40), new(), [], null));
        Assert.True(store.SeedToken("external", new string('w', 40), new(), [], null));   // renewed, so the mark is there
        Assert.Equal(["external", "kept"], store.ListTokens().Select(t => t.Name).Order());
        Assert.NotNull(store.FindToken(kept.Id));
    }

    [Fact]
    public void A_token_is_stored_as_a_hash_and_resolves_once_created()
    {
        var (store, db) = Fresh();
        var limits = new ExternalAppLimits(MaxApps: 3, Cpus: 1.5);
        var (token, secret) = store.CreateToken("orders", limits, ["http://192.168.1.5:8080"], "box");

        Assert.StartsWith("aspireui_ext_", secret);
        Assert.DoesNotContain(secret, Raw(db));
        Assert.DoesNotContain(secret[13..], Raw(db));

        var resolved = store.Resolve(secret)!;
        Assert.Equal(token.Id, resolved.Id);
        Assert.Equal(limits, resolved.Limits);
        Assert.Equal(["http://192.168.1.5:8080"], resolved.PrivateOrigins);
        Assert.Equal("box", resolved.TargetId);
        Assert.NotNull(Assert.Single(store.ListTokens()).LastUsed);

        Assert.Null(store.Resolve(secret + "x"));
        Assert.Null(store.Resolve(token.Prefix));
        Assert.Null(store.Resolve(""));
    }

    // A seeded value is somebody else's; the prefix in lists must not give it away.
    [Fact]
    public void A_seeded_token_is_not_shown_by_its_prefix()
    {
        var (store, _) = Fresh();
        var value = "0123456789abcdefghijklmnopqrstuv";
        var (token, secret) = store.CreateToken("seeded", new ExternalAppLimits(), [], null, value);

        Assert.Equal(value, secret);
        Assert.Equal("0123456789", token.Prefix);
        Assert.Equal(token.Id, store.Resolve(value)?.Id);
    }

    [Fact]
    public void A_token_that_could_be_guessed_is_refused()
    {
        var (store, _) = Fresh();
        var value = new string('s', 31);

        var refused = Assert.Throws<ArgumentException>(() => store.CreateToken("seeded", new ExternalAppLimits(), [], null, $" {value} "));

        Assert.DoesNotContain(value, refused.Message);
        Assert.Empty(store.ListTokens());
    }

    [Fact]
    public void A_gateway_key_that_is_no_reference_of_ours_is_refused()
    {
        var (store, db) = Fresh();
        var app = App(Token(store).Id);
        store.SaveApp(app);
        var environment = Environment(store, app.Id);

        foreach (var key in new[] { "plain-gateway-key", "", "env:PATH", "sec:unknown", new SecretStore(db).Put("of somebody else")! })
            Assert.Throws<ArgumentException>(() => store.SaveEnvironment(environment with { GatewayKeyRef = key }));

        Assert.Empty(store.ListEnvironments(app.Id));
        Assert.DoesNotContain("plain-gateway-key", Raw(db));
    }

    // Another application may ask for the list every few seconds.
    [Fact]
    public void A_list_of_builds_reads_no_log()
    {
        var (store, _) = Fresh();
        var app = App(Token(store).Id);
        store.SaveApp(app);
        for (var i = 0; i < 40; i++) store.SaveBuild(new(app.Id, i.ToString("x64"), "succeeded", new string('x', 200 * 1024), "image", null, $"at {i:00}", "now"));
        store.ListBuilds(app.Id);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var builds = store.ListBuilds(app.Id);
        var read = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(40, builds.Count);
        Assert.Equal(("at 39", "image"), (builds[0].CreatedAt, builds[0].Image));
        Assert.InRange(read, 0, 1024 * 1024);
    }

    // Apps could be made under such a token and never be deployed.
    [Theory]
    [InlineData(0.009, 512, 1)]
    [InlineData(0.5, 5, 1)]
    [InlineData(0.5, 512, 0)]
    public void Limits_no_app_could_run_under_are_refused(double cpus, int memoryMb, int dataMb)
    {
        var (store, _) = Fresh();
        var token = Token(store);
        var limits = new ExternalAppLimits(Cpus: cpus, MemoryMb: memoryMb, DataMb: dataMb);

        foreach (var what in new Action[]
        {
            () => store.CreateToken("new", limits, [], null), () => store.SaveToken(token with { Limits = limits }),
            () => store.SeedToken("seeded", new string('v', 40), limits, [], null),
        })
            Assert.Contains("cpus 0.01 or more, memoryMb 6 or more", Assert.Throws<ArgumentException>(what).Message);

        Assert.Equal(new ExternalAppLimits(), Assert.Single(store.ListTokens()).Limits);
    }

    [Fact]
    public void An_environment_needs_its_app()
    {
        var (store, db) = Fresh();
        var environment = Environment(store, ExternalAppStore.NewAppId(), ("API_KEY", "value"));

        Assert.Throws<InvalidOperationException>(() => store.SaveEnvironment(environment));

        Assert.Empty(store.ListEnvironments(environment.AppId));
        Assert.Equal(1, Secrets(db));   // the gateway key the test made; none of the environment
    }

    [Fact]
    public void A_build_of_a_deleted_app_leaves_no_row()
    {
        var (store, _) = Fresh();
        var app = App(Token(store).Id);
        store.SaveApp(app);
        var build = new ExternalBuild(app.Id, Revision, "running", "", null, null, "now", null);
        Assert.True(store.SaveBuild(build));
        store.DeleteApp(app.Id);

        Assert.False(store.SaveBuild(build with { State = "succeeded" }));
        Assert.Empty(store.ListBuilds(app.Id));
    }

    [Fact]
    public void An_app_is_deleted_whole_or_not_at_all()
    {
        var (store, db) = Fresh();
        var app = App(Token(store).Id);
        store.SaveApp(app);
        store.SaveBuild(new(app.Id, Revision, "succeeded", "log", "image", null, "now", "later"));
        var saved = store.SaveEnvironment(Environment(store, app.Id, ("API_KEY", "value")));
        Sql(db, "CREATE TRIGGER no_delete BEFORE DELETE ON external_apps BEGIN SELECT RAISE(ABORT, 'no'); END");

        Assert.Throws<SqliteException>(() => store.DeleteApp(app.Id));
        Assert.Equal("value", store.Reveal(store.GetEnvironment(app.Id, "live")!.Spec.Env["API_KEY"]));
        Assert.Equal("gateway-key", store.Reveal(saved.GatewayKeyRef));
        Assert.Single(store.ListBuilds(app.Id));

        Sql(db, "DROP TRIGGER no_delete");
        store.DeleteApp(app.Id);
        Assert.Equal(0, Secrets(db));
        Assert.Empty(store.ListEnvironments(app.Id));
        Assert.Empty(store.ListBuilds(app.Id));
    }

    [Fact]
    public void A_revoked_token_resolves_to_nothing()
    {
        var (store, _) = Fresh();
        var (token, secret) = store.CreateToken("orders", new ExternalAppLimits(), [], null);
        store.SaveApp(App(token.Id));

        Assert.True(store.DeleteToken(token.Id));

        Assert.Null(store.Resolve(secret));
        Assert.Empty(store.ListTokens());
        Assert.False(store.SaveToken(token));
        Assert.False(store.DeleteToken(token.Id));
        Assert.Single(store.ListAllApps());   // revoking takes the way in, not the apps
    }

    [Theory]
    [InlineData(0, 512)]
    [InlineData(-1, 512)]
    [InlineData(double.NaN, 512)]
    [InlineData(0.5, 0)]
    public void A_limit_that_docker_reads_as_none_is_refused(double cpus, int memoryMb)
    {
        var (store, _) = Fresh();
        var limits = new ExternalAppLimits(Cpus: cpus, MemoryMb: memoryMb);

        Assert.Throws<ArgumentException>(() => store.CreateToken("orders", limits, [], null));
        Assert.Throws<ArgumentException>(() => store.SaveToken(Token(store) with { Limits = limits }));
    }

    // A database of an earlier build.
    [Fact]
    public void A_missing_column_is_added()
    {
        var db = Path.Combine(Directory.CreateTempSubdirectory("aspireui-ext-").FullName, "t.db");
        _ = new ExternalAppStore(db, new SecretStore(db));
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "ALTER TABLE external_environments DROP COLUMN good; ALTER TABLE external_environments DROP COLUMN seen; ALTER TABLE external_tokens DROP COLUMN seeded";
            cmd.ExecuteNonQuery();
        }
        var store = new ExternalAppStore(db, new SecretStore(db));
        var app = new ExternalApp(ExternalAppStore.NewAppId(), Token(store).Id, "app-1", "Orders", "kim", new Dictionary<string, string>(), []);
        store.SaveApp(app);

        store.SaveEnvironment(Environment(store, app.Id) with { Good = new(Environment(store, app.Id).Spec, "then"), Seen = "seen" });

        Assert.Equal(("then", "seen"), store.GetEnvironment(app.Id, "live") is { } row ? (row.Good!.CheckedAt, row.Seen) : default);
    }

    [Fact]
    public void Limits_of_a_token_can_be_changed()
    {
        var (store, _) = Fresh();
        var (token, secret) = store.CreateToken("orders", new ExternalAppLimits(), [], null);

        Assert.True(store.SaveToken(token with { Limits = new ExternalAppLimits(MemoryMb: 64), PrivateOrigins = ["http://10.0.0.1:80"] }));

        Assert.Equal(64, store.Resolve(secret)!.Limits.MemoryMb);
        Assert.Equal(["http://10.0.0.1:80"], store.Resolve(secret)!.PrivateOrigins);
    }

    [Fact]
    public void An_app_is_found_by_its_own_token_only()
    {
        var (store, _) = Fresh();
        var (mine, other) = (Token(store), Token(store, "other"));
        var app = App(mine.Id);
        store.SaveApp(app);

        var found = store.Find(mine.Id, "app-1")!;
        Assert.Equal(app.Id, found.Id);
        Assert.Equal("a", found.Labels["tenant"]);
        Assert.Equal([Revision], found.Keep);
        Assert.Null(store.Find(other.Id, "app-1"));
        Assert.Empty(store.ListApps(other.Id));

        // The other token may use the same external id for an app of its own, but not take this one.
        store.SaveApp(App(other.Id));
        Assert.NotEqual(app.Id, store.Find(other.Id, "app-1")!.Id);
        Assert.Throws<InvalidOperationException>(() => store.SaveApp(app with { TokenId = other.Id }));

        store.SaveApp(app with { Name = "Renamed" });
        Assert.Equal("Renamed", Assert.Single(store.ListApps(mine.Id)).Name);
    }

    public static TheoryData<string> BadIds => ["../x", "a b", "A", "", new string('a', 65), "x;y", "a\n"];

    [Theory]
    [MemberData(nameof(BadIds))]
    public void Ids_that_could_mean_something_to_a_shell_are_refused(string id)
    {
        var (store, _) = Fresh();
        var app = App(Token(store).Id);

        Assert.Throws<ArgumentException>(() => store.SaveApp(app with { ExternalId = id }));
        Assert.Throws<ArgumentException>(() => store.SaveApp(app with { Id = id }));
        Assert.Throws<ArgumentException>(() => store.SaveApp(app with { Keep = [id] }));
        Assert.Throws<ArgumentException>(() => store.SaveBuild(new(app.Id, id, "queued", "", null, null, "now", null)));
        Assert.Throws<ArgumentException>(() => store.SaveEnvironment(Environment(store, app.Id) with { Name = id }));
        Assert.Throws<ArgumentException>(() => ExternalAppStore.DockerName(app.Id, id));
        Assert.Empty(store.ListAllApps());
    }

    [Fact]
    public void Docker_names_are_made_of_our_own_id()
    {
        Assert.Equal("ax0123456789ab-live", ExternalAppStore.DockerName("0123456789abcdef0123456789abcdef", "live"));
        Assert.Equal("ax0123456789ab-preview", ExternalAppStore.DockerName("0123456789abcdef0123456789abcdef", "preview"));
    }

    [Fact]
    public void Values_of_the_environment_are_kept_as_secrets()
    {
        var (store, db) = Fresh();
        var app = App(Token(store).Id);
        store.SaveApp(app);
        store.SaveEnvironment(Environment(store, app.Id, ("API_KEY", "very-secret-value"), ("EMPTY", "")));

        Assert.DoesNotContain("very-secret-value", Raw(db));
        Assert.DoesNotContain("gateway-key", Raw(db));
        var read = store.GetEnvironment(app.Id, "live")!;
        Assert.StartsWith("sec:", read.Spec.Env["API_KEY"]);
        Assert.Equal("very-secret-value", store.Reveal(read.Spec.Env["API_KEY"]));
        Assert.Equal("", store.Reveal(read.Spec.Env["EMPTY"]));
        Assert.Equal("gateway-key", store.Reveal(read.GatewayKeyRef));
        Assert.Equal(["https://api.example.com"], read.Spec.Hosts);
        Assert.Equal(3, Secrets(db));

        // Saved again as it was read, the references stay; a changed value leaves no old one behind.
        store.SaveEnvironment(read with { State = "running" });
        Assert.Equal(read.Spec.Env, store.GetEnvironment(app.Id, "live")!.Spec.Env);
        store.SaveEnvironment(read with { Spec = read.Spec with { Env = new Dictionary<string, string> { ["API_KEY"] = "new" } } });
        var changed = store.GetEnvironment(app.Id, "live")!;
        Assert.Equal("new", store.Reveal(Assert.Single(changed.Spec.Env).Value));
        Assert.Equal(2, Secrets(db));

        store.SetState(app.Id, "live", "failed", "it ended", "now");
        var failed = store.GetEnvironment(app.Id, "live")!;
        Assert.Equal(("failed", "it ended", "now"), (failed.State, failed.Reason, failed.CheckedAt));

        store.SaveBuild(new(app.Id, Revision, "succeeded", "log", "image", null, "now", "later"));
        Assert.Equal("log", store.GetBuild(app.Id, Revision)!.Log);
        store.DeleteApp(app.Id);
        Assert.Empty(store.ListEnvironments(app.Id));
        Assert.Empty(store.ListBuilds(app.Id));
        Assert.Null(store.Find(app.TokenId, app.ExternalId));
        Assert.Equal(0, Secrets(db));
    }

    // SecretStore reads "env:" and "file:" where they point. From a caller that would be a way to the
    // server's own files and keys.
    [Fact]
    public void A_value_that_looks_like_a_reference_is_only_a_value()
    {
        var (store, db) = Fresh();
        var file = Path.Combine(Path.GetDirectoryName(db)!, "server-secret.txt");
        File.WriteAllText(file, "of the server");
        var foreign = new SecretStore(db).Put("of somebody else")!;
        var app = App(Token(store).Id);
        store.SaveApp(app);
        store.SaveEnvironment(Environment(store, app.Id, ("A", "file:" + file), ("B", "env:PATH"), ("C", foreign)));

        var env = store.GetEnvironment(app.Id, "live")!.Spec.Env;
        Assert.Equal("file:" + file, store.Reveal(env["A"]));
        Assert.Equal("env:PATH", store.Reveal(env["B"]));
        Assert.Equal(foreign, store.Reveal(env["C"]));
        Assert.Null(store.Reveal("file:" + file));
        Assert.Null(store.Reveal("env:PATH"));
        Assert.Null(store.Reveal(foreign));
    }
}
