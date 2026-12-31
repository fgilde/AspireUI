using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AspireUI.Server.Models;
using Microsoft.Data.Sqlite;

namespace AspireUI.Server.Services.ExternalApps;

/// <summary>
/// Tokens of other applications and the apps, builds and environments they own. One instance per process,
/// because its lock holds per instance; the <see cref="SecretStore"/> is the one of the same database.
/// </summary>
public class ExternalAppStore
{
    public const string TokenPrefix = "aspireui_ext_";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _connString;
    private readonly SecretStore _secrets;
    private readonly IPNetwork _networks;
    private readonly Lock _writes = new();

    /// <param name="networks">The range the networks of all apps get their addresses from.</param>
    public ExternalAppStore(string dbPath, SecretStore secrets, IPNetwork? networks = null)
    {
        _connString = $"Data Source={dbPath}";
        _secrets = secrets;
        _networks = networks ?? ExternalAppNetworks.Default;
        Execute("""
            CREATE TABLE IF NOT EXISTS external_tokens (id TEXT PRIMARY KEY, name TEXT NOT NULL, prefix TEXT NOT NULL,
                hash TEXT NOT NULL UNIQUE, created_at TEXT NOT NULL, last_used TEXT, limits TEXT NOT NULL,
                private_origins TEXT NOT NULL, target_id TEXT, revoked_at TEXT, seeded INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS external_apps (id TEXT PRIMARY KEY, token_id TEXT NOT NULL, external_id TEXT NOT NULL,
                name TEXT NOT NULL, owner TEXT NOT NULL, labels TEXT NOT NULL, keep TEXT NOT NULL, UNIQUE (token_id, external_id));
            CREATE TABLE IF NOT EXISTS external_builds (app_id TEXT NOT NULL, revision TEXT NOT NULL, state TEXT NOT NULL,
                log TEXT NOT NULL, image TEXT, error TEXT, created_at TEXT NOT NULL, finished_at TEXT, PRIMARY KEY (app_id, revision));
            CREATE TABLE IF NOT EXISTS external_environments (app_id TEXT NOT NULL, name TEXT NOT NULL, revision TEXT NOT NULL,
                state TEXT NOT NULL, reason TEXT, host_port INTEGER NOT NULL, gateway_key_ref TEXT NOT NULL, spec TEXT NOT NULL,
                wanted INTEGER NOT NULL, checked_at TEXT, good TEXT, over_mb INTEGER, note TEXT, PRIMARY KEY (app_id, name));
            CREATE TABLE IF NOT EXISTS external_removed (app_id TEXT NOT NULL, name TEXT NOT NULL, external_id TEXT NOT NULL,
                removed_at TEXT NOT NULL, over_mb INTEGER, PRIMARY KEY (app_id, name));
            CREATE TABLE IF NOT EXISTS external_uids (n INTEGER PRIMARY KEY AUTOINCREMENT, app_id TEXT NOT NULL UNIQUE);
            CREATE TABLE IF NOT EXISTS external_networks (slice INTEGER PRIMARY KEY, app_id TEXT NOT NULL, name TEXT NOT NULL, UNIQUE (app_id, name));
            CREATE INDEX IF NOT EXISTS external_builds_listed ON external_builds (app_id, created_at, revision, state, image, error, finished_at);
            """);   // the index has all of a list, which would read past every log without it
        // Tables made by an earlier build have no such column yet.
        AddColumn("external_tokens", "seeded", "INTEGER NOT NULL DEFAULT 0");
        AddColumn("external_environments", "good", "TEXT");
        AddColumn("external_environments", "over_mb", "INTEGER");
        AddColumn("external_environments", "note", "TEXT");
        AddColumn("external_environments", "used_kb", "INTEGER");
        AddColumn("external_environments", "seen", "TEXT");
        AddColumn("external_environments", "uncounted", "INTEGER NOT NULL DEFAULT 0");
        AddColumn("external_removed", "uncounted", "INTEGER NOT NULL DEFAULT 0");
    }

    private void AddColumn(string table, string name, string type)
    {
        if (Query($"SELECT 1 FROM pragma_table_info('{table}') WHERE name='{name}'", r => r.GetInt32(0)).Count == 0)
            Execute($"ALTER TABLE {table} ADD COLUMN {name} {type}");
    }

    // ---- names. \z and not $, which would let a trailing line break through.

    public static bool IsExternalId(string? value) => value is not null && Regex.IsMatch(value, @"\A[a-z0-9-]{1,64}\z");
    public static bool IsRevision(string? value) => value is not null && Regex.IsMatch(value, @"\A[0-9a-f]{64}\z");
    public static bool IsEnvironment(string? value) => value is "live" or "preview";
    public static bool IsAppId(string? value) => value is not null && Regex.IsMatch(value, @"\A[0-9a-f]{32}\z");

    public static string NewAppId() => Guid.NewGuid().ToString("n");

    /// <summary>The compose project of an environment, made of our own id and never of a value from a caller.</summary>
    public static string DockerName(string appId, string environment)
    {
        Require(IsAppId(appId), "app id");
        Require(IsEnvironment(environment), "environment");
        return $"ax{appId[..12]}-{environment}";
    }

    // The message names the field and not the value: it ends up in answers and logs.
    private static void Require(bool ok, string field)
    {
        if (!ok) throw new ArgumentException($"The {field} is not valid.");
    }

    // ---- tokens

    // The token is all that stands between a caller and the apps, so a given one has to be hard to guess too.
    private const int ShortestSecret = 32;

    /// <summary><paramref name="value"/> is for seeding only; otherwise the secret is made here and shown once.</summary>
    public (ExternalToken Token, string Secret) CreateToken(string name, ExternalAppLimits limits,
        IReadOnlyList<string> privateOrigins, string? targetId, string? value = null)
    {
        Require(!string.IsNullOrWhiteSpace(name), "name");
        RequireLimits(limits);
        RequireOrigins(privateOrigins);
        var secret = string.IsNullOrWhiteSpace(value)
            ? TokenPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))
            : value.Trim();
        RequireSecret(secret);
        var token = new ExternalToken("ext" + Guid.NewGuid().ToString("n")[..10], name.Trim(), Shown(secret), Now(), null,
            limits, privateOrigins, targetId);
        Execute("INSERT INTO external_tokens (id,name,prefix,hash,created_at,limits,private_origins,target_id) VALUES ($i,$n,$p,$h,$c,$l,$o,$t)",
            ("$i", token.Id), ("$n", token.Name), ("$p", token.Prefix), ("$h", Hash(secret)), ("$c", token.CreatedAt),
            ("$l", ToJson(limits)), ("$o", ToJson(privateOrigins)), ("$t", targetId));
        return (token, secret);
    }

    /// <summary>
    /// A token whose value the caller of this server knows already. One that has this value stays as it is,
    /// also when an administrator revoked it. Another value goes to the token the seed made under this name,
    /// which is valid again and keeps its apps, limits, origins and target. Bad limits and private origins are refused also
    /// when the token is there and they would not count: whoever wrote them has to hear of it.
    /// </summary>
    /// <returns>Why nothing was done although nothing is wrong with the entry itself, or null.</returns>
    public string? SeedToken(string name, string value, ExternalAppLimits limits, IReadOnlyList<string> privateOrigins, string? targetId)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("it has no name");
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("it has no value");
        RequireLimits(limits);
        if (ExternalAppGateway.Problem(privateOrigins) is { } problem)
        {
            var bad = privateOrigins.Where(o => ExternalAppGateway.PrivateOrigin(o) is null).ToList();
            // As JSON, so that it stays one line, and without a password somebody wrote into it.
            throw new ArgumentException($"{problem} Given: {Regex.Replace(ToJson(bad.Count > 0 ? bad : privateOrigins), "//[^/@\"]*@", "//***@")}");
        }
        lock (_writes)
        {
            if (Query("SELECT name FROM external_tokens WHERE hash=$h", r => r.GetString(0), ("$h", Hash(value.Trim()))).FirstOrDefault() is { } owner)
                return string.Equals(owner, name.Trim(), StringComparison.OrdinalIgnoreCase) ? null : $"its value is already the one of the token '{owner}'";
            RequireSecret(value.Trim());
            var renewed = Execute("""
                UPDATE external_tokens SET hash=$h, prefix=$p, revoked_at=NULL WHERE id = (SELECT id FROM external_tokens
                    WHERE seeded=1 AND name=$n COLLATE NOCASE ORDER BY revoked_at IS NOT NULL, created_at DESC LIMIT 1)
                """, ("$h", Hash(value.Trim())), ("$p", Shown(value.Trim())), ("$n", name.Trim()));
            if (renewed > 0) return null;
            if (ListTokens().Any(t => string.Equals(t.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)))
                return "an administrator made a token of this name; it is left as it is";
            var made = CreateToken(name, limits, privateOrigins, targetId, value).Token;
            Execute("UPDATE external_tokens SET seeded=1 WHERE id=$i", ("$i", made.Id));
            return null;
        }
    }

    private static void RequireSecret(string secret) =>
        Require(secret.Length >= ShortestSecret, $"token (at least {ShortestSecret} characters)");

    // A seeded value may carry no prefix of ours: never show more than a third of it.
    private static string Shown(string secret) => secret[..Math.Min(TokenPrefix.Length + 8, secret.Length / 3)];

    public ExternalToken? Resolve(string secret)
    {
        if (string.IsNullOrEmpty(secret)) return null;
        // All of them and compared here, so that the time taken tells nothing about a stored hash.
        // ponytail: every token is read on each request, an index on a keyed hash if there are ever hundreds
        var hash = Encoding.ASCII.GetBytes(Hash(secret));
        var token = Query($"SELECT {TokenColumns},hash FROM external_tokens WHERE revoked_at IS NULL",
                r => (Token: ReadToken(r), Hash: Encoding.ASCII.GetBytes(r.GetString(9))))
            .Where(t => CryptographicOperations.FixedTimeEquals(t.Hash, hash)).Select(t => t.Token).FirstOrDefault();
        // Every request an app gets passes here, so the time is good to the minute and not a write each.
        if (token is not null && (token.LastUsed is null
                || string.CompareOrdinal(token.LastUsed, DateTime.UtcNow.AddMinutes(-1).ToString("O")) < 0))
            Execute("UPDATE external_tokens SET last_used=$t WHERE id=$i", ("$t", Now()), ("$i", token.Id));
        return token;
    }

    /// <param name="revoked">The revoked ones too.</param>
    public IReadOnlyList<ExternalToken> ListTokens(bool revoked = false) =>
        Query($"SELECT {TokenColumns} FROM external_tokens WHERE revoked_at IS NULL OR $r ORDER BY created_at DESC", ReadToken, ("$r", revoked));

    /// <summary>Also a revoked one: its apps go on, and are cleaned up on its target.</summary>
    public ExternalToken? FindToken(string id) =>
        Query($"SELECT {TokenColumns} FROM external_tokens WHERE id=$i", ReadToken, ("$i", id)).FirstOrDefault();

    /// <summary>For what took a while since the token was read: it may have been revoked meanwhile.</summary>
    public void RequireValid(ExternalToken token)
    {
        if (FindToken(token.Id) is not { RevokedAt: null })
            throw new ExternalAppRefused(StatusCodes.Status401Unauthorized, "external.unauthorized", "This token has been revoked.");
    }

    /// <summary>Changes name, limits, private origins and target; the secret stays.</summary>
    public bool SaveToken(ExternalToken token)
    {
        Require(!string.IsNullOrWhiteSpace(token.Name), "name");
        RequireLimits(token.Limits);
        RequireOrigins(token.PrivateOrigins);
        return Execute("UPDATE external_tokens SET name=$n, limits=$l, private_origins=$o, target_id=$t WHERE id=$i AND revoked_at IS NULL",
            ("$i", token.Id), ("$n", token.Name), ("$l", ToJson(token.Limits)), ("$o", ToJson(token.PrivateOrigins)),
            ("$t", token.TargetId)) > 0;
    }

    /// <summary>Revokes a token. Its row stays, because its apps go on running and belong to it.</summary>
    public bool DeleteToken(string id) =>
        Execute("UPDATE external_tokens SET revoked_at=$t WHERE id=$i AND revoked_at IS NULL", ("$t", Now()), ("$i", id)) > 0;

    private static void RequireOrigins(IReadOnlyList<string> origins)
    {
        if (ExternalAppGateway.Problem(origins) is { } problem) throw new ArgumentException(problem);
    }

    /// <summary>
    /// What is wrong with the limits of a token, or null. No app could run under less, and zero is "no limit" to docker,
    /// which is the opposite of what someone typing 0 wants here.
    /// </summary>
    public static string? Problem(ExternalAppLimits l) =>
        l.MaxApps >= 0 && double.IsFinite(l.Cpus) && l.Cpus >= ExternalAppCompose.LeastCpus && l.MemoryMb >= ExternalAppCompose.LeastMemoryMb
        && new[] { l.Pids, l.DataMb, l.ContextMb, l.ImageMb, l.BuildMinutes }.All(v => v > 0) ? null
            : $"Each limit has to be 1 or more, cpus {ExternalAppCompose.LeastCpus.ToString(CultureInfo.InvariantCulture)} or more, memoryMb {ExternalAppCompose.LeastMemoryMb} or more. Only maxApps may be 0.";

    private static void RequireLimits(ExternalAppLimits limits)
    {
        if (Problem(limits) is { } problem) throw new ArgumentException(problem);
    }

    // ---- apps

    /// <summary>The app a caller means: its own one, or none.</summary>
    public ExternalApp? Find(string tokenId, string externalId) =>
        Query($"SELECT {AppColumns} FROM external_apps WHERE token_id=$t AND external_id=$e", ReadApp,
            ("$t", tokenId), ("$e", externalId)).FirstOrDefault();

    public IReadOnlyList<ExternalApp> ListApps(string tokenId) =>
        Query($"SELECT {AppColumns} FROM external_apps WHERE token_id=$t ORDER BY name", ReadApp, ("$t", tokenId));

    /// <summary>The apps of all tokens: for the administrator and the server's own upkeep, never for a caller.</summary>
    public IReadOnlyList<ExternalApp> ListAllApps() =>
        Query($"SELECT {AppColumns} FROM external_apps ORDER BY name", ReadApp);

    /// <summary>By our id: for the administrator, never for a caller.</summary>
    public ExternalApp? FindApp(string id) =>
        Query($"SELECT {AppColumns} FROM external_apps WHERE id=$i", ReadApp, ("$i", id)).FirstOrDefault();

    /// <summary>Creates or changes an app. Its token and the caller's id for it never change.</summary>
    public void SaveApp(ExternalApp app)
    {
        Require(IsAppId(app.Id), "app id");
        Require(IsExternalId(app.ExternalId), "external id");
        Require(app.Keep.All(IsRevision), "revision to keep");
        var saved = Execute("""
            INSERT INTO external_apps (id,token_id,external_id,name,owner,labels,keep) VALUES ($i,$t,$e,$n,$o,$l,$k)
            ON CONFLICT (id) DO UPDATE SET name=$n, owner=$o, labels=$l, keep=$k WHERE token_id=$t AND external_id=$e
            """, ("$i", app.Id), ("$t", app.TokenId), ("$e", app.ExternalId), ("$n", app.Name), ("$o", app.Owner),
            ("$l", ToJson(app.Labels)), ("$k", ToJson(app.Keep)));
        if (saved == 0) throw new InvalidOperationException("The app belongs to another token or has another external id.");
    }

    /// <summary>
    /// Changes the app a caller has, whose id stays, or creates it. Null when there is none and it would be
    /// one more than <paramref name="maxApps"/>; without a number none is created. Counted and written under one lock.
    /// </summary>
    public ExternalApp? PutApp(ExternalApp app, int? maxApps)
    {
        lock (_writes)
        {
            var known = Find(app.TokenId, app.ExternalId);
            if (known is null && (maxApps is null || ListApps(app.TokenId).Count >= maxApps)) return null;
            var saved = app with { Id = known?.Id ?? app.Id };
            SaveApp(saved);
            return saved;
        }
    }

    /// <summary>Removes an app with its builds, its environments and their secrets: all of it or nothing.</summary>
    /// <param name="onHost">It was removed on its Docker host too, so what is ever found there is a leftover.</param>
    public void DeleteApp(string id, bool onHost = true)
    {
        lock (_writes)
        {
            var references = ListEnvironments(id).SelectMany(References).ToList();
            With("""
                INSERT OR REPLACE INTO external_removed (app_id,name,external_id,removed_at,over_mb)
                    SELECT a.id, e.value, a.external_id, $n, NULL FROM external_apps a, json_each('["live","preview"]') e WHERE a.id=$i AND $h;
                DELETE FROM secrets WHERE 'sec:' || id IN (SELECT value FROM json_each($r));
                DELETE FROM external_environments WHERE app_id=$i;
                DELETE FROM external_builds WHERE app_id=$i;
                DELETE FROM external_networks WHERE app_id=$i;
                DELETE FROM external_uids WHERE app_id=$i;
                DELETE FROM external_apps WHERE id=$i;
                """, [("$i", id), ("$n", Now()), ("$r", ToJson(references)), ("$h", onHost)], cmd =>
            {
                using var all = cmd.Connection!.BeginTransaction();
                cmd.Transaction = all;
                var rows = cmd.ExecuteNonQuery();
                all.Commit();
                return rows;
            });
        }
    }

    // ---- builds

    public ExternalBuild? GetBuild(string appId, string revision) =>
        Query($"SELECT {BuildColumns} FROM external_builds WHERE app_id=$a AND revision=$r", ReadBuild,
            ("$a", appId), ("$r", revision)).FirstOrDefault();

    /// <summary>The newest first.</summary>
    public IReadOnlyList<ExternalBuildEntry> ListBuilds(string appId) =>
        Query("SELECT app_id,revision,state,image,error,created_at,finished_at FROM external_builds WHERE app_id=$a ORDER BY created_at DESC",
            r => new ExternalBuildEntry(r.GetString(0), r.GetString(1), r.GetString(2), Text(r, 3), Text(r, 4), r.GetString(5), Text(r, 6)), ("$a", appId));

    /// <summary>False, and nothing is written, when the app is gone.</summary>
    public bool SaveBuild(ExternalBuild build)
    {
        Require(IsAppId(build.AppId), "app id");
        Require(IsRevision(build.Revision), "revision");
        return Execute($"""
            INSERT OR REPLACE INTO external_builds ({BuildColumns})
            SELECT $a,$r,$s,$l,$i,$e,$c,$f WHERE EXISTS (SELECT 1 FROM external_apps WHERE id=$a)
            """,
            ("$a", build.AppId), ("$r", build.Revision), ("$s", build.State), ("$l", build.Log), ("$i", build.Image),
            ("$e", build.Error), ("$c", build.CreatedAt), ("$f", build.FinishedAt)) > 0;
    }

    /// <summary>For a build that succeeded and is of no use any more.</summary>
    public void FailBuild(string appId, string revision, string error) =>
        Execute("UPDATE external_builds SET state='failed', error=$e WHERE app_id=$a AND revision=$r AND state='succeeded'",
            ("$a", appId), ("$r", revision), ("$e", error));

    public void DeleteBuild(string appId, string revision) =>
        Execute("DELETE FROM external_builds WHERE app_id=$a AND revision=$r", ("$a", appId), ("$r", revision));

    // ---- environments

    public ExternalEnvironment? GetEnvironment(string appId, string name) =>
        Query($"SELECT {EnvironmentColumns} FROM external_environments WHERE app_id=$a AND name=$n", ReadEnvironment,
            ("$a", appId), ("$n", name)).FirstOrDefault();

    /// <summary>The ports of all environments on a Docker host, running or not.</summary>
    /// <param name="there">Whether the target id of a token means that host.</param>
    public IReadOnlyList<int> HostPorts(Func<string?, bool> there) =>
        [.. ListTokens(revoked: true).Where(t => there(t.TargetId)).SelectMany(t => ListApps(t.Id)).SelectMany(a => ListEnvironments(a.Id)).Select(e => e.HostPort)];

    public IReadOnlyList<ExternalEnvironment> ListEnvironments(string appId) =>
        Query($"SELECT {EnvironmentColumns} FROM external_environments WHERE app_id=$a ORDER BY name", ReadEnvironment, ("$a", appId));

    /// <summary>
    /// Keeps the values of <c>Spec.Env</c> (and of <c>Good</c>) as secrets and writes their references into the row; returns
    /// what the row holds. A reference that is in the row for the same name already stays as it is, so
    /// an environment that was read can be saved again. To change only the state use
    /// <see cref="SetState"/>: a copy read before another deploy holds references that are gone.
    /// </summary>
    public ExternalEnvironment SaveEnvironment(ExternalEnvironment environment)
    {
        Require(IsAppId(environment.AppId), "app id");
        Require(IsEnvironment(environment.Name), "environment");
        Require((environment.Revision == "" || IsRevision(environment.Revision)) && IsRevision(environment.Spec.Revision), "revision");
        // A plain key passed by mistake would stand in the row as it is.
        Require(Reveal(environment.GatewayKeyRef) is not null, "reference of the gateway key");
        lock (_writes)
        {
            if (Query("SELECT 1 FROM external_apps WHERE id=$i", r => r.GetInt32(0), ("$i", environment.AppId)).Count == 0)
                throw new InvalidOperationException("The app of the environment does not exist.");
            var before = GetEnvironment(environment.AppId, environment.Name);
            HashSet<KeyValuePair<string, string>> known = before is null ? [] : [.. Specs(before).SelectMany(s => s.Env)];
            ExternalDeploy Kept(ExternalDeploy spec) => spec with
            {
                Env = spec.Env.ToDictionary(e => e.Key, e => known.Contains(e) ? e.Value : Keep(e.Value, "external app environment")),
            };
            var saved = environment with
            {
                Spec = Kept(environment.Spec), Good = environment.Good is { } good ? good with { Spec = Kept(good.Spec) } : null,
            };
            Execute($"INSERT OR REPLACE INTO external_environments ({EnvironmentColumns}) VALUES ($a,$n,$r,$s,$w,$p,$g,$d,$y,$c,$l,$o,$t,$u,$e,$z)",
                ("$a", saved.AppId), ("$n", saved.Name), ("$r", saved.Revision), ("$s", saved.State), ("$w", saved.Reason),
                ("$p", saved.HostPort), ("$g", saved.GatewayKeyRef), ("$d", ToJson(saved.Spec)), ("$y", saved.Wanted ? 1 : 0),
                ("$c", saved.CheckedAt), ("$l", saved.Good is null ? null : ToJson(saved.Good)), ("$o", saved.OverMb), ("$t", saved.Note),
                ("$u", saved.UsedKb), ("$e", saved.Seen), ("$z", saved.Uncounted ? 1 : 0));
            if (before is not null) Forget(References(before).Except(References(saved)));
            return saved;
        }
    }

    public void SetState(string appId, string name, string state, string? reason, string? checkedAt, string? seen = null, string? revision = null) =>
        Execute("UPDATE external_environments SET state=$s, reason=$w, checked_at=$c, seen=$e, revision=coalesce($r,revision) WHERE app_id=$a AND name=$n",
            ("$a", appId), ("$n", name), ("$s", state), ("$w", reason), ("$c", checkedAt), ("$e", seen), ("$r", revision));

    /// <summary>What is to be known of an environment and changes nothing; null when there is nothing.</summary>
    public void SetNote(string appId, string name, string? note) =>
        Execute("UPDATE external_environments SET note=$t WHERE app_id=$a AND name=$n", ("$a", appId), ("$n", name), ("$t", note));

    /// <summary>What /data held when it was measured.</summary>
    public void SetUsed(string appId, string name, long usedKb) =>
        Execute("UPDATE external_environments SET used_kb=$u WHERE app_id=$a AND name=$n", ("$a", appId), ("$n", name), ("$u", usedKb));

    /// <param name="data">Its data went too. Otherwise the limit it was over stays known.</param>
    public void DeleteEnvironment(string appId, string name, bool data)
    {
        lock (_writes)
        {
            var before = GetEnvironment(appId, name);
            // First, so that a server that ends in between still knows both. A row counts more than this.
            // ponytail: these stay for good, a few bytes each; drop those older than a year if they ever count
            Execute("""
                INSERT OR REPLACE INTO external_removed (app_id,name,external_id,removed_at,over_mb,uncounted)
                SELECT id, $n, external_id, $t, $o, $z FROM external_apps WHERE id=$a
                """, ("$a", appId), ("$n", name), ("$t", Now()), ("$o", data ? null : before?.OverMb), ("$z", before?.Uncounted == true ? 1 : 0));
            Execute("DELETE FROM external_environments WHERE app_id=$a AND name=$n", ("$a", appId), ("$n", name));
            FreeSubnets(appId, name + "-");
            if (before is not null) Forget(References(before));
            if (data) _emptied.AddOrUpdate((appId, name), 1, (_, times) => times + 1);
        }
    }

    /// <summary>How often the data of an environment was removed since this server started: another number is another /data.</summary>
    public int Emptied(string appId, string name) => _emptied.GetValueOrDefault((appId, name));

    private readonly ConcurrentDictionary<(string App, string Name), int> _emptied = new();

    /// <summary>
    /// When an environment that is not there was removed on purpose; null when this server knows nothing of that: it may
    /// belong to another server, or to a database that is not this one any more.
    /// </summary>
    public ExternalRemoved? Removed(string appId, string name) =>
        Query("SELECT external_id,removed_at,over_mb,uncounted FROM external_removed WHERE app_id=$a AND name=$n",
            r => new ExternalRemoved(r.GetString(0), DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture), r.IsDBNull(2) ? null : r.GetInt32(2), r.GetInt32(3) != 0),
            ("$a", appId), ("$n", name)).FirstOrDefault();

    // ---- users and networks

    /// <summary>
    /// The number of the user and group an app runs as, live and preview. No other app ever gets it, also not when this one is
    /// gone: AUTOINCREMENT sees to that.
    /// </summary>
    public int Uid(string appId)
    {
        lock (_writes)
        {
            int? There() => Query("SELECT n FROM external_uids WHERE app_id=$a", r => (int?)r.GetInt32(0), ("$a", appId)).FirstOrDefault();
            if (There() is null) Execute("INSERT INTO external_uids (app_id) VALUES ($a)", ("$a", appId));
            return FirstUid + There()!.Value;
        }
    }

    // A range nobody else gives out: above the ids user namespaces get, from 100,000 to about 600,100,000, which the steps of
    // a build have too, and below 2^31, because some tools read an id as a number with a sign.
    internal const int FirstUid = 2_000_000_000;

    /// <summary>
    /// The addresses of the networks of an app: those it has, and the lowest free ones for the others. Null, and nothing is
    /// written, when there are not enough. One range for all Docker hosts, so that nobody has to know which host a network is on.
    /// </summary>
    /// <param name="names">"live-inner", "live-outer", the same for "preview", and "build".</param>
    /// <param name="avoid">What is in use on the Docker host by others; it counts for new ones only.</param>
    /// <param name="made">Whether one of them is new: a network that is there already has other addresses then.</param>
    public IReadOnlyList<string>? Subnets(string appId, IReadOnlyList<string> names, IReadOnlyCollection<IPNetwork> avoid, out bool made)
    {
        made = false;
        // A slice is the number of its first address by eight, so that another range does not change what a row means.
        var first = BinaryPrimitives.ReadUInt32BigEndian(_networks.BaseAddress.GetAddressBytes()) / ExternalAppNetworks.SliceSize;
        var end = first + (1L << (ExternalAppNetworks.SlicePrefix - _networks.PrefixLength));
        static IPNetwork Network(long slice)
        {
            var address = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(address, (uint)(slice * ExternalAppNetworks.SliceSize));
            return new(new IPAddress(address), ExternalAppNetworks.SlicePrefix);
        }
        lock (_writes)
        {
            var rows = Query("SELECT slice, app_id, name FROM external_networks", r => (Slice: r.GetInt64(0), App: r.GetString(1), Name: r.GetString(2)));
            var taken = rows.Select(r => r.Slice).ToHashSet();
            var result = new List<long>();
            var added = new List<(long Slice, string Name)>();
            foreach (var name in names)
            {
                var there = rows.Where(r => r.App == appId && r.Name == name && r.Slice >= first && r.Slice < end).Select(r => (long?)r.Slice).FirstOrDefault();
                if (there is null)
                {
                    for (var slice = first; slice < end && there is null; slice++)
                        if (!taken.Contains(slice) && !avoid.Any(a => ExternalAppNetworks.Overlap(a, Network(slice)))) there = slice;
                    if (there is null) return null;
                    taken.Add(there.Value);
                    added.Add((there.Value, name));
                }
                result.Add(there.Value);
            }
            foreach (var (slice, name) in added)
                Execute("INSERT OR REPLACE INTO external_networks (slice,app_id,name) VALUES ($s,$a,$n)", ("$s", slice), ("$a", appId), ("$n", name));
            made = added.Count > 0;
            return [.. result.Select(s => Network(s).ToString())];
        }
    }

    /// <summary>Gives back the addresses of the networks of an app whose names begin like this.</summary>
    public void FreeSubnets(string appId, string prefix) =>
        Execute("DELETE FROM external_networks WHERE app_id=$a AND substr(name,1,length($p))=$p", ("$a", appId), ("$p", prefix));

    // ---- secrets

    // SecretStore takes "env:NAME", "file:PATH" and "sec:ID" for references and would read them for whoever
    // sent them: a caller could ask for this server's own key. With a mark in front every value is only a value.
    private const string ValueMark = "value:";

    /// <summary>Encrypts a value and returns its reference, for <c>GatewayKeyRef</c>.</summary>
    public string Keep(string value, string label) => _secrets.Put(ValueMark + value, label)!;

    /// <summary>The value behind a reference this store made; null for anything else.</summary>
    public string? Reveal(string reference) =>
        reference.StartsWith("sec:", StringComparison.Ordinal)
        && _secrets.Resolve(reference) is { } value && value.StartsWith(ValueMark, StringComparison.Ordinal)
            ? value[ValueMark.Length..] : null;

    private static IEnumerable<string> References(ExternalEnvironment e) =>
        Specs(e).SelectMany(s => s.Env.Values).Append(e.GatewayKeyRef);

    private static IEnumerable<ExternalDeploy> Specs(ExternalEnvironment e) => e.Good is { } good ? [e.Spec, good.Spec] : [e.Spec];

    private void Forget(IEnumerable<string> references)
    {
        foreach (var reference in references) _secrets.Delete(reference);
    }

    // ---- sqlite

    private const string TokenColumns = "id,name,prefix,created_at,last_used,limits,private_origins,target_id,revoked_at";
    private const string AppColumns = "id,token_id,external_id,name,owner,labels,keep";
    private const string BuildColumns = "app_id,revision,state,log,image,error,created_at,finished_at";
    private const string EnvironmentColumns = "app_id,name,revision,state,reason,host_port,gateway_key_ref,spec,wanted,checked_at,good,over_mb,note,used_kb,seen,uncounted";

    private static ExternalToken ReadToken(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2),
        r.GetString(3), Text(r, 4), FromJson<ExternalAppLimits>(r.GetString(5)), FromJson<List<string>>(r.GetString(6)), Text(r, 7), Text(r, 8));

    private static ExternalApp ReadApp(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
        r.GetString(4), FromJson<Dictionary<string, string>>(r.GetString(5)), FromJson<List<string>>(r.GetString(6)));

    private static ExternalBuild ReadBuild(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2),
        r.GetString(3), Text(r, 4), Text(r, 5), r.GetString(6), Text(r, 7));

    private static ExternalEnvironment ReadEnvironment(SqliteDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2),
        r.GetString(3), Text(r, 4), r.GetInt32(5), r.GetString(6), FromJson<ExternalDeploy>(r.GetString(7)), r.GetInt32(8) != 0, Text(r, 9),
        Text(r, 10) is { } good ? FromJson<ExternalGood>(good) : null, r.IsDBNull(11) ? null : r.GetInt32(11), Text(r, 12),
        r.IsDBNull(13) ? null : r.GetInt64(13), Text(r, 14), r.GetInt32(15) != 0);

    private static string? Text(SqliteDataReader r, int column) => r.IsDBNull(column) ? null : r.GetString(column);
    private static string ToJson<T>(T value) => JsonSerializer.Serialize(value, Json);
    private static T FromJson<T>(string text) => JsonSerializer.Deserialize<T>(text, Json)!;
    private static string Now() => DateTime.UtcNow.ToString("O");
    private static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private T With<T>(string sql, (string Name, object? Value)[] parameters, Func<SqliteCommand, T> run)
    {
        using var conn = new SqliteConnection(_connString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return run(cmd);
    }

    private int Execute(string sql, params (string Name, object? Value)[] parameters) =>
        With(sql, parameters, cmd => cmd.ExecuteNonQuery());

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params (string Name, object? Value)[] parameters) =>
        With(sql, parameters, cmd =>
        {
            var rows = new List<T>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Add(read(r));
            return rows;
        });
}
