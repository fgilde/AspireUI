using AspireUI.Server.Models;
using AspireUI.Server.Services;
using AspireUI.Server.Services.ExternalApps;

namespace AspireUI.Server.Tests;

public class SeederTests
{
    private static (UserStore, StackStore, SettingsStore) Stores()
    {
        var db = Path.Combine(Path.GetTempPath(), "aspireui-seedtest-" + Guid.NewGuid().ToString("n") + ".db");
        return (new UserStore(db), new StackStore(db), new SettingsStore(db));
    }

    [Fact]
    public void SeedsAdminAndStack_FromEnv()
    {
        var (users, stacks, settings) = Stores();
        Seeder.Seed(users, stacks, settings, new Dictionary<string, string?>
        {
            ["ASPIREUI_ADMIN_USERNAME"] = "admin",
            ["ASPIREUI_ADMIN_PASSWORD"] = "hunter2hunter",
            ["ASPIREUI_SEED_STACK_NAME"] = "My Stack",
            ["ASPIREUI_SEED_STACK_PROJECTS"] = @"C:\src\Api\Api.csproj; C:\src\Worker\Worker.csproj",
        });

        var admin = users.FindByUsername("admin");
        Assert.NotNull(admin);
        Assert.True(admin!.IsAdmin);
        Assert.NotEqual("hunter2hunter", admin.PasswordHash);

        var stack = Assert.Single(stacks.List());
        Assert.Equal("My Stack", stack.Name);
        Assert.Equal(2, stack.Nodes.Count);
        Assert.All(stack.Nodes, n => Assert.Equal("AddProject", n.AddMethod));
        Assert.Contains(stack.Nodes, n => n.AddArgs.Single().Contains("Api.csproj"));
    }

    [Fact]
    public void SeedSettings_fills_generic_keys_and_respects_force()
    {
        var (_, _, settings) = Stores();
        Seeder.SeedSettings(settings, new Dictionary<string, string?>
        {
            ["ASPIREUI_SET_NpmBaseUrl"] = "http://npm:81",
            ["ASPIREUI_SET_NpmEnabled"] = "true",
        });
        Assert.Equal("http://npm:81", settings.GetValue("NpmBaseUrl"));
        Assert.Equal("true", settings.GetValue("NpmEnabled"));

        Seeder.SeedSettings(settings, new Dictionary<string, string?> { ["ASPIREUI_SET_NpmBaseUrl"] = "http://other:81" });
        Assert.Equal("http://npm:81", settings.GetValue("NpmBaseUrl"));
        Seeder.SeedSettings(settings, new Dictionary<string, string?> { ["ASPIREUI_SET_NpmBaseUrl"] = "http://other:81", ["ASPIREUI_SET_FORCE"] = "true" });
        Assert.Equal("http://other:81", settings.GetValue("NpmBaseUrl"));
    }

    [Fact]
    public void NoEnv_SeedsNothing()
    {
        var (users, stacks, settings) = Stores();
        Seeder.Seed(users, stacks, settings, new Dictionary<string, string?>());
        Assert.Equal(0, users.Count());
        Assert.Empty(stacks.List());
    }

    [Fact]
    public void SeedsAi_FromEnv_OnlyWhenUnset()
    {
        var (users, stacks, settings) = Stores();
        var env = new Dictionary<string, string?>
        {
            ["ASPIREUI_AI_BASE_URL"] = "http://ollama:11434/v1",
            ["ASPIREUI_AI_MODEL"] = "llama3.2",
        };
        Seeder.Seed(users, stacks, settings, env);
        Assert.Equal("http://ollama:11434/v1", settings.Get().AiBaseUrl);
        Assert.Equal("llama3.2", settings.Get().AiModel);

        Seeder.Seed(users, stacks, settings, new Dictionary<string, string?>
        { ["ASPIREUI_AI_BASE_URL"] = "http://other/v1", ["ASPIREUI_AI_MODEL"] = "x" });
        Assert.Equal("http://ollama:11434/v1", settings.Get().AiBaseUrl);
    }

    [Fact]
    public void Idempotent_SkipsWhenUserOrStackExists()
    {
        var (users, stacks, settings) = Stores();
        var env = new Dictionary<string, string?>
        {
            ["ASPIREUI_ADMIN_USERNAME"] = "admin",
            ["ASPIREUI_ADMIN_PASSWORD"] = "hunter2hunter",
            ["ASPIREUI_SEED_STACK_NAME"] = "My Stack",
            ["ASPIREUI_SEED_STACK_PROJECTS"] = @"C:\src\Api\Api.csproj",
        };
        Seeder.Seed(users, stacks, settings, env);
        Seeder.Seed(users, stacks, settings, env); // second run must not duplicate

        Assert.Equal(1, users.Count());
        Assert.Single(stacks.List());
    }

    // ---- tokens of external apps

    private const string ValueA = "ext-value-a-0123456789-0123456789";
    private const string ValueB = "ext-value-b-0123456789-0123456789";

    private static (ExternalAppStore Store, Action<Dictionary<string, string?>> Seed) External()
    {
        var root = Path.Combine(Path.GetTempPath(), "aspireui-seedtest-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var db = Path.Combine(root, "t.db");
        var store = new ExternalAppStore(db, new SecretStore(db));
        return (store, env => Seeder.Seed(new UserStore(db), new StackStore(db), new SettingsStore(db), env,
            new TargetStore(db), new SecretStore(db), externalApps: store));
    }

    private static Dictionary<string, string?> Env(string value) => new()
    {
        ["ASPIREUI_EXTERNAL_APPS_TOKEN"] = value,
        ["ASPIREUI_EXTERNAL_APPS_PRIVATE_ORIGINS"] = "http://192.168.1.5:8080; http://10.0.0.2:81",
    };

    [Fact]
    public void A_seeded_token_follows_its_new_value()
    {
        var (store, seed) = External();
        seed(Env(ValueA));
        var token = store.Resolve(ValueA)!;
        Assert.Equal("external", token.Name);
        Assert.Equal(["http://192.168.1.5:8080", "http://10.0.0.2:81"], token.PrivateOrigins);
        Assert.Equal(new ExternalAppLimits(), token.Limits);
        Assert.Null(token.TargetId);

        // What an administrator set stays, and a restart with the same value changes nothing.
        store.SaveToken(token with { Limits = new ExternalAppLimits(MaxApps: 3) });
        seed(Env(ValueA));
        Assert.Equal(3, Assert.Single(store.ListTokens()).Limits.MaxApps);

        seed(Env(ValueB));
        Assert.Null(store.Resolve(ValueA));
        var renewed = store.Resolve(ValueB)!;
        Assert.Equal((token.Id, 3), (renewed.Id, renewed.Limits.MaxApps));   // the same token, so its apps are still its own
        Assert.Single(store.ListTokens());
    }

    [Fact]
    public void A_revoked_seeded_token_stays_revoked()
    {
        var (store, seed) = External();
        seed(Env(ValueA));
        var id = store.Resolve(ValueA)!.Id;
        store.DeleteToken(id);

        seed(Env(ValueA));
        Assert.Null(store.Resolve(ValueA));
        Assert.Empty(store.ListTokens());

        // Also next to a newer one of the same name that an administrator made.
        var (_, made) = store.CreateToken("external", new ExternalAppLimits(), [], null);
        seed(Env(ValueA));
        Assert.Null(store.Resolve(ValueA));
        Assert.NotNull(store.Resolve(made));
        store.DeleteToken(store.Resolve(made)!.Id);

        seed(Env(ValueB));
        Assert.NotNull(store.Resolve(ValueB));
        Assert.Null(store.Resolve(ValueA));
    }

    // The name is not ownership: a token an administrator made is not the seed's to change.
    [Fact]
    public void The_seed_renews_only_a_token_it_made()
    {
        var (store, seed) = External();
        var (_, made) = store.CreateToken("External", new ExternalAppLimits(), [], null);
        seed(Env(ValueA));
        Assert.Null(store.Resolve(ValueA));
        Assert.NotNull(store.Resolve(made));
        Assert.Single(store.ListTokens());

        store.DeleteToken(store.Resolve(made)!.Id);
        seed(Env(ValueA));
        var seeded = store.Resolve(ValueA)!;
        store.DeleteToken(seeded.Id);
        var (_, second) = store.CreateToken("external", new ExternalAppLimits(), [], null);

        seed(Env(ValueB));
        Assert.Equal(seeded.Id, store.Resolve(ValueB)!.Id);
        Assert.NotNull(store.Resolve(second));
    }

    // Not only when it would make the token: an operator has to hear of it, and nothing of the entry counts.
    [Theory]
    [InlineData("http://10.0.0.7/admin", "http://10.0.0.7/admin")]
    [InlineData("http://10.0.0.7:81; https://10.0.0.8:81", "https://10.0.0.8:81")]   // each good, but two for one port
    public void A_bad_origin_for_a_token_that_is_there_is_said_and_changes_nothing(string origins, string named)
    {
        var (store, seed) = External();
        seed(Env(ValueA));
        var before = store.Resolve(ValueA)!;
        var (error, said) = (Console.Error, new StringWriter());
        Console.SetError(TextWriter.Synchronized(said));
        try
        {
            foreach (var value in new[] { ValueA, ValueB })   // the value it has, and a new one
            {
                said.GetStringBuilder().Clear();
                var env = Env(value);
                env["ASPIREUI_EXTERNAL_APPS_PRIVATE_ORIGINS"] = origins;
                seed(env);

                Assert.Contains("external apps token 'external'", said.ToString());
                Assert.Contains(named, said.ToString());
                Assert.DoesNotContain(value, said.ToString());
                Assert.Equal((before.Id, before.PrivateOrigins.Count), store.Resolve(ValueA) is { } now ? (now.Id, now.PrivateOrigins.Count) : default);
                Assert.Null(store.Resolve(ValueB));
            }
        }
        finally { Console.SetError(error); }
    }

    // The application only sees that its token does not work; the reason has to be somewhere.
    [Theory]
    [InlineData("""{ "name": "one", "token": "0123456789-0123456789-012345678" }""", "'one'", "at least 32 characters")]
    [InlineData("""{ "name": "one" }""", "'one'", "has no value")]
    [InlineData("""{ "token": "VALUE" }""", "''", "has no name")]
    [InlineData("""{ "name": "one", "token": "VALUE", "limits": { "cpus": 0.001 } }""", "'one'", "cpus 0.01 or more")]
    [InlineData("""{ "name": "one", "token": "VALUE", "limits": { "memoryMb": 5 } }""", "'one'", "memoryMb 6 or more")]
    [InlineData("""{ "name": "one", "token": "OTHER" }, { "name": "One", "token": "VALUE" }""", "'One'", "only the last one counts")]
    [InlineData("""{ "name": "one", "token": "VALUE" }, { "name": "two", "token": "VALUE" }""", "'two'", "already the one of the token 'one'")]
    public void A_seeded_token_that_is_dropped_is_named_with_the_rule_it_broke(string entries, string name, string rule)
    {
        var (_, seed) = External();
        var (error, said) = (Console.Error, new StringWriter());
        Console.SetError(TextWriter.Synchronized(said));
        try { seed(new() { ["ASPIREUI_SEED"] = $$"""{ "externalTokens": [{{entries.Replace("VALUE", ValueA).Replace("OTHER", ValueB)}}] }""" }); }
        finally { Console.SetError(error); }

        Assert.Contains(said.ToString().Split('\n'), l => l.Contains("external apps token " + name) && l.Contains(rule));
        foreach (var secret in new[] { ValueA, ValueB, "0123456789-0123456789" }) Assert.DoesNotContain(secret, said.ToString());
    }

    [Fact]
    public void Two_values_for_one_name_do_not_undo_a_revocation()
    {
        var (store, seed) = External();
        var env = Env(ValueB);
        env["ASPIREUI_SEED"] = $$"""{ "externalTokens": [{ "name": "External", "token": "{{ValueA}}" }] }""";
        seed(env);
        store.DeleteToken(store.Resolve(ValueB)!.Id);

        seed(env);

        Assert.Null(store.Resolve(ValueA));
        Assert.Null(store.Resolve(ValueB));
    }

    [Fact]
    public void A_token_from_the_document_has_its_limits_and_target_and_a_bad_one_stops_nothing()
    {
        var (store, seed) = External();
        seed(new()
        {
            ["ASPIREUI_TARGETS"] = "Big Box=ssh://deploy@box.example.com",
            ["ASPIREUI_SEED"] = $$"""
                { "externalTokens": [
                    null,
                    { "name": "short", "token": "too-short" },
                    { "name": "origin", "token": "{{ValueB}}", "privateOrigins": ["http://10.0.0.7/admin"] },
                    { "name": "nothing", "token": "{{ValueB}}", "privateOrigins": [null] },
                    { "name": "none", "token": "{{ValueB}}", "limits": { "memoryMb": 0 } },
                    { "token": "{{ValueB}}" },
                    { "name": "empty" },
                    { "name": "orders", "token": "{{ValueA}}", "limits": { "maxApps": 2 }, "target": "big box" },
                    { "name": "lost", "token": "{{ValueB}}", "target": "no such box" } ] }
                """,
        });

        Assert.Equal(["lost", "orders"], store.ListTokens().Select(t => t.Name).Order());
        var orders = store.Resolve(ValueA)!;
        Assert.Equal(new ExternalAppLimits(MaxApps: 2), orders.Limits);
        Assert.Equal("big-box", orders.TargetId);
        Assert.Equal("no such box", store.Resolve(ValueB)!.TargetId);
    }
}
