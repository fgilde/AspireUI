using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AspireUI.Server.Models;
using AspireUI.Server.Services;
using AspireUI.Server.Services.ExternalApps;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using YamlDotNet.Serialization;

// What an app of a stranger may reach is decided by this text, so the tests know all of it. That HAProxy does what
// it says is for ExternalAppNetworkTests.
public class ExternalAppGatewayTests
{
    private static readonly string Key = new('0', 64);

    private static string Config(string[]? hosts = null, string[]? origins = null, int port = 5000, string? basePath = null, string? key = null) =>
        ExternalAppGateway.Config(port, basePath, key ?? Key, hosts ?? [], [.. (origins ?? []).Select(o => new Uri(o))]);

    private static readonly string Ranges = string.Concat(ExternalAppGateway.RefusedRanges.Select(r => $"  acl refused_address var(sess.address) -m ip {r}\n"));

    private static string Start(int inbound) => $$"""
        global
          maxconn 512
          nbthread 1
          dns-accept-family ipv4
        defaults
          timeout connect 5s
          timeout client 10m
          timeout server 10m
          timeout tunnel 10m
          timeout http-request 10s
          timeout http-keep-alive 75s
        resolvers docker
          nameserver docker 127.0.0.11:53
          accepted_payload_size 8192
        frontend inbound
          mode http
          bind :{{inbound}}
          http-request deny deny_status 403 unless { req.fhdr(X-App-Gateway-Key) -m str {{Key}} }
          http-request del-header X-App-Gateway-Key
          default_backend app
        backend app
          mode http
          http-response set-header X-App-Answer container
          server app app:5000 resolvers docker resolve-prefer ipv4 init-addr none

        """.ReplaceLineEndings("\n");

    // A network that uses public addresses inside.
    [Fact]
    public void More_ranges_are_refused_when_an_operator_says_so()
    {
        var config = ExternalAppGateway.Config(5000, null, Key, ["api.example.com"], [], ["203.0.112.0/22", "2001:db8:1::/48"]);

        const string acl = "  acl refused_address var(sess.address) -m ip ";
        Assert.Contains(Ranges + acl + "203.0.112.0/22\n" + acl + "2001:db8:1::/48\n  tcp-request content reject unless { req.ssl_hello_type 1 }\n", config);
        Assert.Throws<ArgumentException>(() => ExternalAppGateway.Config(5000, null, Key, ["api.example.com"], [], ["203.0.112.0/22\n  default"]));
    }

    [Theory, Trait("Category", "Docker")]
    [InlineData("", "")]
    [InlineData("api.example.com www.example.org", "")]
    [InlineData("api.example.com", "https://nas.example.com")]   // both on 443
    [InlineData("", "https://nas.example.com:8443")]
    [InlineData("api.example.com", "http://nas.example.com:9000")]
    [InlineData("api.example.com", "http://10.1.2.3:9000")]
    [InlineData("api.example.com", "https://10.1.2.3:9443")]
    [InlineData("api.example.com", "https://nas.example.com https://nas.example.com:8443 http://nas.example.com:9000 http://10.1.2.3:9001")]
    public void HAProxy_takes_every_configuration_without_a_warning(string hosts, string origins)
    {
        static string[] Words(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var (path, refused) in new (string?, string[])[] { (null, []), ("/apps/one", ["203.0.112.0/22", "2001:db8:1::/48"]) })
        {
            var config = ExternalAppGateway.Config(5000, path, Key, Words(hosts), [.. Words(origins).Select(o => ExternalAppGateway.PrivateOrigin(o)!)], refused);
            DeployResult Check(string text) => new DeployService().RunArgv(120_000, "run", "--rm", "--name", "axtest-config-" + Guid.NewGuid().ToString("n")[..12],
                "--network", "none", "--env", "CONFIG=" + text, "--entrypoint", "sh", ExternalAppCompose.GatewayImage, "-c", "printf '%s\\n' \"$CONFIG\" > /tmp/h.cfg; haproxy -c -V -f /tmp/h.cfg 2>&1");
            var said = Check(config);
            Assert.True(said.Ok && said.Log.Contains("Configuration file is valid") && !said.Log.Contains("WARNING") && !said.Log.Contains("ALERT"), said.Log + "\n" + config);
            Assert.False(Check(config.Replace("default_backend app", "default_backend nothing")).Ok);   // it does look
        }
    }

    [Fact]
    public void The_config_names_exactly_the_declared_hosts()
    {
        // Nothing declared, nothing listens for the app.
        Assert.Equal(Start(8080), Config());

        Assert.Equal(Start(8081) + """
            frontend tls443
              mode tcp
              bind :443
              tcp-request inspect-delay 10s
              acl declared req.ssl_sni -i api.example.com
              acl declared req.ssl_sni -i b.example.com
              acl declared req.ssl_sni -i nas.example.net
              acl of_operator req.ssl_sni -i nas.example.net

            """.ReplaceLineEndings("\n") + Ranges + """
              tcp-request content reject unless { req.ssl_hello_type 1 }
              tcp-request content reject unless declared
              tcp-request content do-resolve(sess.address,docker,ipv4) req.ssl_sni
              tcp-request content reject unless { var(sess.address) -m found }
              tcp-request content reject if refused_address !of_operator
              tcp-request content set-dst var(sess.address)
              default_backend to_tls443
            backend to_tls443
              mode tcp
              server resolved 0.0.0.0:443
            frontend plain8080
              mode tcp
              bind :8080
              default_backend to_plain8080
            backend to_plain8080
              mode tcp
              server origin 192.168.1.5:8080
            frontend plain9000
              mode tcp
              bind :9000
              default_backend to_plain9000
            backend to_plain9000
              mode tcp
              server origin nas.example.net:9000 resolvers docker resolve-prefer ipv4 init-addr none

            """.ReplaceLineEndings("\n"),
            Config(["api.example.com", "b.example.com", "api.example.com"], ["https://nas.example.net", "http://192.168.1.5:8080", "http://nas.example.net:9000"]));
    }

    // The exception for the operator's own hosts is written only where there is one, and only for its port.
    [Fact]
    public void A_private_origin_opens_its_own_port_only()
    {
        var text = Config(["api.example.com"], ["https://nas.example.net:8443"]);
        var (first, second) = (text[text.IndexOf("frontend tls443")..text.IndexOf("frontend tls8443")], text[text.IndexOf("frontend tls8443")..]);

        Assert.DoesNotContain("nas.example.net", first);
        Assert.Contains("reject if refused_address\n", first);
        Assert.DoesNotContain("api.example.com", second);
        Assert.Contains("reject if refused_address !of_operator\n", second);
        Assert.Contains("server resolved 0.0.0.0:8443\n", second);
    }

    [Theory]
    [InlineData("a.example.com\n  bind :22")]
    [InlineData("a.example.com\n")]
    [InlineData("a.example.com\r")]
    [InlineData("a.example.com b.example.com")]
    [InlineData("a.example.com\tb")]
    [InlineData("{ always_true }")]
    [InlineData("a.example.com}")]
    [InlineData("\"a.example.com\"")]
    [InlineData("'a.example.com'")]
    [InlineData("a.example.com#")]
    [InlineData("a\\.example.com")]
    [InlineData("${HOME}.example.com")]
    [InlineData("%[src].example.com")]
    [InlineData("*")]
    [InlineData("*.example.com")]
    [InlineData(".example.com")]
    [InlineData("a.example.com.")]
    [InlineData("a..example.com")]
    [InlineData("-i")]
    [InlineData("-f")]
    [InlineData("10.0.0.1")]
    [InlineData("::1")]
    [InlineData("[::1]")]
    [InlineData("0x7f.1")]
    [InlineData("localhost")]
    [InlineData("gateway")]
    [InlineData("A.example.com")]
    [InlineData("b\u00fccher.example.com")]
    [InlineData("a.example.com\u0000")]
    [InlineData("https://a.example.com")]
    [InlineData("a.example.com:443")]
    [InlineData("")]
    public void A_host_cannot_write_into_the_config(string host)
    {
        Assert.Throws<ArgumentException>(() => Config([host]));
        Assert.Throws<ArgumentException>(() => Config(["a.example.com", host]));
        Assert.Null(ExternalAppCompose.HostOf("https://" + host));
        Assert.Null(ExternalAppGateway.PrivateOrigin("http://" + host + ":-1"));
    }

    [Fact]
    public void Nothing_else_can_write_into_the_config_either()
    {
        foreach (var port in new[] { 0, -1, 65536 }) Assert.Throws<ArgumentException>(() => Config(port: port));
        foreach (var path in new[] { "", "/", "a", "/a/", "//a", "/a b", "/a\n", "/a }", "/../a", "/a?b", "/%2e", "/" + new string('a', 200) })
            Assert.Throws<ArgumentException>(() => Config(basePath: path));
        foreach (var key in new[] { "", "k", Key + "\n", Key[1..], Key[1..] + "}", Key + "0", new string('A', 64) })
            Assert.Throws<ArgumentException>(() => Config(key: key));
        foreach (var origin in new[] { "http://a.example.com:80/path", "http://user@a.example.com:81", "ftp://a.example.com:21", "http://[::1]:81", "http://0.0.0.0:81", "http://A.example.com:81" })
            Assert.Throws<ArgumentException>(() => Config(origins: [origin]));

        Assert.Contains("  http-request deny deny_status 404 unless { path /apps/one } || { path_beg /apps/one/ }\n  default_backend app\n", Config(basePath: "/apps/one"));
    }

    [Theory]
    [InlineData("http://192.168.1.5:8080", true)]
    [InlineData("http://nas.example.com:80", true)]
    [InlineData("https://nas.example.com", true)]
    [InlineData("https://nas.example.com:443", true)]
    [InlineData("https://nas.example.com:8443", true)]
    [InlineData("https://10.0.0.7:8443", true)]
    [InlineData("http://nas.example.com", false)]
    [InlineData("http://10.0.0.7", false)]
    [InlineData("https://10.0.0.7", false)]          // 443 is for hosts that say their name
    [InlineData("http://nas.example.com:443", false)]
    [InlineData("nas.example.com:80", false)]
    [InlineData("http://nas:80", false)]
    [InlineData("http://localhost:80", false)]
    [InlineData("http://nas.example.com:80/", false)]
    [InlineData("http://nas.example.com:80/a", false)]
    [InlineData("http://nas.example.com:80?a", false)]
    [InlineData("http://nas.example.com:80#a", false)]
    [InlineData("http://a:b@nas.example.com:80", false)]
    [InlineData("http://*.example.com:80", false)]
    [InlineData("http://nas.example.com:0", false)]
    [InlineData("http://nas.example.com:65536", false)]
    [InlineData("http://nas.example.com:99999", false)]
    [InlineData("http://nas.example.com:080", false)]
    [InlineData("http://nas.example.com:80\n", false)]
    [InlineData(" http://nas.example.com:80", false)]
    [InlineData("HTTP://nas.example.com:80", false)]
    [InlineData("http://NAS.example.com:80", false)]
    [InlineData("ssh://nas.example.com:22", false)]
    [InlineData("http://0.0.0.0:80", false)]
    [InlineData("http://127.0.0.1:80", false)]
    [InlineData("http://169.254.169.254:80", false)]
    [InlineData("http://224.0.0.1:80", false)]
    [InlineData("http://10.1:80", false)]
    [InlineData("http://010.0.0.1:80", false)]
    [InlineData("http://167772161:80", false)]
    [InlineData("http://[fd00::1]:80", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_private_origin_is_one_origin_and_nothing_else(string? origin, bool good)
    {
        var db = Path.Combine(Directory.CreateTempSubdirectory("aspireui-ext-").FullName, "t.db");
        var store = new ExternalAppStore(db, new SecretStore(db));
        var token = store.CreateToken("plain", new(), [], null).Token;
        const string secret = "seeded-0123456789-0123456789-0123456789";

        if (good)
        {
            Assert.Equal([origin!], store.CreateToken("orders", new(), [origin!], null).Token.PrivateOrigins);
            Assert.True(store.SaveToken(token with { PrivateOrigins = [origin!] }));
            Assert.Null(store.SeedToken("seeded", secret, new(), [origin!], null));
            return;
        }
        Assert.Throws<ArgumentException>(() => store.CreateToken("orders", new(), [origin!], null));
        Assert.Throws<ArgumentException>(() => store.SaveToken(token with { PrivateOrigins = ["https://good.example.com", origin!] }));
        var said = Assert.Throws<ArgumentException>(() => store.SeedToken("seeded", secret, new(), [origin!], null)).Message;
        Assert.Contains("private origin", said);
        Assert.Single(store.ListTokens());
        Assert.Empty(store.FindToken(token.Id)!.PrivateOrigins);
    }

    [Fact]
    public void Two_plain_origins_on_one_port_are_refused()
    {
        foreach (var pair in new[]
        {
            new[] { "http://a.example.com:9000", "http://b.example.com:9000" },
            ["http://a.example.com:9000", "https://b.example.com:9000"],
            ["http://a.example.com:9000", "https://a.example.com:9000"],
            ["https://10.0.0.1:9000", "https://b.example.com:9000"],
        })
        {
            Assert.Contains("a port that no other one uses", ExternalAppGateway.Problem(pair));
            Assert.Throws<ArgumentException>(() => Config(origins: pair));
        }
        // Hosts that say their name share one; the same origin twice is one.
        Assert.Null(ExternalAppGateway.Problem(["https://a.example.com:9000", "https://b.example.com:9000", "http://a.example.com:9001", "http://a.example.com:9001"]));
    }

    [Fact]
    public void A_deploy_reaches_a_private_origin_only_when_it_is_the_tokens()
    {
        string[] ofToken = ["http://10.0.0.7:9000", "https://nas.example.com"];

        var reach = ExternalAppGateway.Reach(["https://api.example.com", "http://10.0.0.7:9000", "https://nas.example.com:443"], ofToken)!.Value;
        Assert.Equal(["api.example.com"], reach.Names);
        Assert.Equal(["http://10.0.0.7:9000/", "https://nas.example.com/"], reach.Private.Select(o => o.AbsoluteUri));

        // Not listed by the deploy, not reached; of another token, not reached or not without the check of its address.
        Assert.Empty(ExternalAppGateway.Reach(["https://api.example.com"], ofToken)!.Value.Private);
        Assert.Null(ExternalAppGateway.Reach(["http://10.0.0.7:9000"], []));
        Assert.Null(ExternalAppGateway.Reach(["http://10.0.0.7:9001"], ofToken));
        Assert.Null(ExternalAppGateway.Reach(["https://nas.example.com:8443"], ofToken));
        Assert.Equal((1, 0), ExternalAppGateway.Reach(["https://nas.example.com"], []) is { } other ? (other.Names.Count, other.Private.Count) : default);
        Assert.NotNull(ExternalAppService.Problem(ExternalAppComposeTests.Deploy(hosts: ["http://10.0.0.7:9000"]), [], 1024));
        Assert.Null(ExternalAppService.Problem(ExternalAppComposeTests.Deploy(hosts: ["http://10.0.0.7:9000"]), ofToken, 1024));
    }

    // As HAProxy compares (manual, 7.1.6): an IPv4 address with the IPv6 ranges as ::ffff:a.b.c.d, and an IPv6 address
    // that holds an IPv4 one with the IPv4 ranges.
    private static string? Refused(string text)
    {
        var address = IPAddress.Parse(text);
        var b = address.GetAddressBytes();
        List<IPAddress> forms = address.AddressFamily == AddressFamily.InterNetwork ? [address, address.MapToIPv6()]
            : address.IsIPv4MappedToIPv6 ? [address, address.MapToIPv4()]
            : b[0] == 0x20 && b[1] == 0x02 ? [address, new IPAddress(b.AsSpan(2, 4))] : [address];
        return ExternalAppGateway.RefusedRanges.FirstOrDefault(r => forms.Any(f => IsIn(f, r)));
    }

    // Bit by bit: IPNetwork.Contains says that fc00::/7 holds ::ffff:1.1.1.1.
    private static bool IsIn(IPAddress address, string range)
    {
        var (a, b, bits) = (address.GetAddressBytes(), IPAddress.Parse(range.Split('/')[0]).GetAddressBytes(), int.Parse(range.Split('/')[1]));
        return a.Length == b.Length && Enumerable.Range(0, bits).All(i => ((a[i / 8] ^ b[i / 8]) >> (7 - i % 8) & 1) == 0);
    }

    [Theory]
    [InlineData("0.0.0.0", "0.255.255.255")]
    [InlineData("10.0.0.0", "10.255.255.255")]
    [InlineData("100.64.0.0", "100.127.255.255")]
    [InlineData("127.0.0.1", "127.255.255.255")]
    [InlineData("169.254.0.0", "169.254.169.254")]
    [InlineData("172.16.0.0", "172.31.255.255")]
    [InlineData("192.0.0.0", "192.0.0.255")]
    [InlineData("192.0.2.0", "192.0.2.255")]
    [InlineData("192.88.99.0", "192.88.99.255")]
    [InlineData("192.168.0.0", "192.168.255.255")]
    [InlineData("198.18.0.0", "198.19.255.255")]
    [InlineData("198.51.100.0", "198.51.100.255")]
    [InlineData("203.0.113.0", "203.0.113.255")]
    [InlineData("224.0.0.0", "239.255.255.255")]
    [InlineData("240.0.0.0", "255.255.255.255")]
    [InlineData("::", "::1")]
    [InlineData("::ffff:10.0.0.1", "::ffff:169.254.169.254")]
    [InlineData("::10.0.0.1", "::127.0.0.1")]
    [InlineData("64:ff9b::a00:1", "64:ff9b::ffff:ffff")]
    [InlineData("64:ff9b:1::1", "64:ff9b:1:ffff::1")]
    [InlineData("100::1", "100::ffff")]
    [InlineData("2001::1", "2001:1ff::1")]
    [InlineData("2001:db8::1", "2001:db8:ffff::1")]
    [InlineData("2002:a00:1::1", "2002:ffff::1")]
    [InlineData("3fff::1", "3fff:fff::1")]
    [InlineData("fc00::1", "fdff::1")]
    [InlineData("fe80::1", "febf::1")]
    [InlineData("fec0::1", "feff::1")]
    [InlineData("ff00::1", "ff02::1")]
    public void A_host_may_not_lead_to_these_addresses(string first, string last) => Assert.True(Refused(first) is not null && Refused(last) is not null);

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("9.255.255.255")]
    [InlineData("11.0.0.0")]
    [InlineData("100.63.255.255")]
    [InlineData("100.128.0.0")]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.0")]
    [InlineData("192.0.1.0")]
    [InlineData("192.167.255.255")]
    [InlineData("198.17.255.255")]
    [InlineData("223.255.255.255")]
    [InlineData("::ffff:1.1.1.1")]   // the form HAProxy gives every IPv4 address
    [InlineData("2606:4700::1111")]
    public void A_public_address_is_none_of_them(string address)
    {
        Assert.Null(Refused(address));
        Assert.All(ExternalAppGateway.RefusedRanges, r => Assert.False(r.StartsWith("::ffff", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void The_compose_file_holds_the_config_as_it_is_and_leads_the_names_to_the_gateway()
    {
        string[] ofToken = ["http://192.168.1.5:8080", "https://nas.example.com:8443", "http://nas.example.com:9000"];
        var deploy = ExternalAppComposeTests.Deploy(hosts: ["https://api.example.com", .. ofToken]);
        var reach = ExternalAppGateway.Reach(deploy.Hosts, ofToken)!.Value;
        var config = ExternalAppGateway.Config(deploy.Port, null, Key, reach.Names, reach.Private);

        var file = new DeserializerBuilder().Build().Deserialize<Dictionary<string, dynamic>>(
            ExternalAppCompose.Write(new("i:1", deploy, new(), 20001, config, PrivateOrigins: ofToken, User: "2000000007:2000000007", Inner: "198.18.0.8/29", Outer: "198.18.0.16/29")));

        Assert.DoesNotContain("$", config);
        Assert.Equal(config, (string)file["configs"]["gateway"]["content"]);
        // An address is no name; the app asks "gateway" for it.
        Assert.Equal(["gateway:api.example.com", "gateway:nas.example.com"], ((List<object>)file["services"]["app"]["links"]).Cast<string>());
        // A private origin has 8080, so the app is asked on the next one.
        Assert.Equal("20001:8081", (string)file["services"]["gateway"]["ports"][0]);
        Assert.Contains("  bind :8081\n  http-request deny", config);

        Assert.Throws<ArgumentException>(() => ExternalAppCompose.Write(new("i:1", deploy, new(), 20001, config, User: "2000000007:2000000007", Inner: "198.18.0.8/29", Outer: "198.18.0.16/29")));   // not of this token
    }
}

/// <summary>AspireUI on a real port: the paths and WebSockets of this route do not survive the test server.</summary>
public class ExternalAppKestrelFactory : ExternalAppFactory
{
    public ExternalAppKestrelFactory() => UseKestrel(0);

    /// <summary>What an operator sets for the log; it can change while the server runs.</summary>
    internal sealed class Settings : ConfigurationProvider, IConfigurationSource
    {
        // As an operator would who looks for a fault. SetMinimumLevel does nothing where appsettings.json has a default.
        public static readonly (string, string)[] Start = [("Logging:LogLevel:Default", "Trace"), ("Logging:Console:LogLevel:Default", "Trace")];
        public Settings() => Data = Start.ToDictionary(s => s.Item1, s => (string?)s.Item2);
        public IConfigurationProvider Build(IConfigurationBuilder builder) => this;
        public void Change(params (string Key, string Value)[] to) { Data = to.ToDictionary(s => s.Key, s => (string?)s.Value); OnReload(); }
    }
    internal Settings LogSettings { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration(c => c.Add(LogSettings));
    }
}

[Collection("ServerIntegration")]
public class ExternalAppProxyTests(ExternalAppKestrelFactory f) : IClassFixture<ExternalAppKestrelFactory>
{
    private const string TokenHeader = "X-AspireUI-Token";
    private const string Route = "/api/external/apps/app-1/environments/live/proxy";
    private static readonly string Key = new('1', 64);
    private static readonly string Revision = new('a', 64);

    /// <summary>What stands behind the published port. It does what the configuration of the gateway says: no key, no app.</summary>
    private sealed class Gateway : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public ConcurrentQueue<(string Method, string Target, Dictionary<string, string> Headers)> Asked { get; } = new();
        public int Port => new Uri(_app.Urls.First()).Port;

        public Gateway(RequestDelegate container, bool answersItself = false)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => { k.Listen(IPAddress.Loopback, 0); k.Limits.MaxRequestBodySize = null; });
            _app = builder.Build();
            _app.UseWebSockets();
            _app.Run(async ctx =>
            {
                Asked.Enqueue((ctx.Request.Method, ctx.Features.Get<IHttpRequestFeature>()!.RawTarget, ctx.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase)));
                if (ctx.Request.Headers[ExternalAppGateway.KeyHeader] != Key) { ctx.Response.StatusCode = 403; return; }
                if (answersItself) { ctx.Response.StatusCode = 503; await ctx.Response.WriteAsync("<h1>503 of the gateway</h1>"); return; }
                ctx.Response.OnStarting(() => { ctx.Response.Headers[ExternalAppGateway.AnswerHeader] = "container"; return Task.CompletedTask; });
                await container(ctx);
            });
            _app.StartAsync().GetAwaiter().GetResult();
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    private (HttpClient Client, string Secret, ExternalApp App) Caller(int port, string state = "running", bool wanted = true)
    {
        // Neither the cookies nor the buffered bodies of the factory's own client.
        var client = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = f.CreateClient().BaseAddress };
        var store = f.Services.GetRequiredService<ExternalAppStore>();
        var (token, secret) = store.CreateToken("proxy", new(), [], null);
        var app = new ExternalApp(ExternalAppStore.NewAppId(), token.Id, "app-1", "Orders", "kim", new Dictionary<string, string>(), []);
        store.SaveApp(app);
        store.SaveEnvironment(new(app.Id, "live", Revision, state, null, port, store.Keep(Key, "test"), ExternalAppComposeTests.Deploy(), wanted, null));
        client.DefaultRequestHeaders.Add(TokenHeader, secret);
        return (client, secret, app);
    }

    private static async Task Expect(HttpStatusCode status, string code, HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"{response.StatusCode}: {text}");
        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal(["code", "message"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.False(response.Headers.Contains(ExternalAppGateway.AnswerHeader));
        Assert.DoesNotContain(Key, text);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task The_proxy_passes_authorization_and_removes_its_own_token()
    {
        await using var gateway = new Gateway(async ctx =>
        {
            ctx.Response.StatusCode = 418;
            ctx.Response.Headers.Append("Set-Cookie", "a=1");
            ctx.Response.Headers.Append("Set-Cookie", "b=2");
            ctx.Response.Headers.Location = "/elsewhere";
            await ctx.Request.Body.CopyToAsync(ctx.Response.Body);
        });
        var (client, secret, _) = Caller(gateway.Port);
        f.Log.Clear();

        foreach (var method in new[] { "GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS", "PROPFIND" })
        {
            var request = new HttpRequestMessage(new(method), Route + "/api/orders?q=a%20b&q=%2F") { Content = method == "GET" ? null : new StringContent("the body") };
            request.Headers.Add("Authorization", "Bearer of-the-visitor");
            request.Headers.Add("Cookie", "session=1");
            request.Headers.Add("X-Forwarded-For", "9.9.9.9");
            request.Headers.Add(ExternalAppGateway.KeyHeader, "of-the-caller");
            request.Headers.Host = "apps.example.com";
            var answer = await client.SendAsync(request);

            Assert.Equal((418, method == "GET" ? "" : "the body"), ((int)answer.StatusCode, await answer.Content.ReadAsStringAsync()));
            Assert.Equal(["a=1", "b=2"], answer.Headers.GetValues("Set-Cookie"));
            Assert.Equal("/elsewhere", answer.Headers.Location!.OriginalString);
            Assert.Equal(["container"], answer.Headers.GetValues(ExternalAppGateway.AnswerHeader));

            Assert.True(gateway.Asked.TryDequeue(out var asked));
            Assert.Equal((method, "/api/orders?q=a%20b&q=%2F"), (asked.Method, asked.Target));
            Assert.Equal(("Bearer of-the-visitor", "session=1", "9.9.9.9", "apps.example.com", Key), (asked.Headers["Authorization"], asked.Headers["Cookie"],
                asked.Headers["X-Forwarded-For"], asked.Headers["Host"], asked.Headers[ExternalAppGateway.KeyHeader]));
            Assert.False(asked.Headers.ContainsKey(TokenHeader));
            Assert.DoesNotContain(asked.Headers.Keys, k => k.StartsWith("X-Forwarded-") && k != "X-Forwarded-For" || k == "traceparent");
        }
        Assert.DoesNotContain(f.Log, line => line.Contains(Key) || line.Contains(secret) || line.Contains("of-the-visitor"));
    }

    [Fact]
    public async Task The_address_of_a_proxied_request_is_in_no_log_line()
    {
        await using var gateway = new Gateway(async ctx =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest) return;
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, default);
        });
        await using var closed = new Gateway(_ => Task.CompletedTask, answersItself: true);
        const string address = Route + "/path-of-visitor?access_token=query-of-visitor";
        // Everything else is written down to the last level, or the silence would prove nothing.
        Assert.True(f.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AspireUI").IsEnabled(LogLevel.Trace));

        async Task Quiet(int port, Func<HttpClient, string, Task> send)
        {
            var (client, secret, _) = Caller(port);
            f.Log.Clear();
            await send(client, secret);
            Assert.DoesNotContain(f.Log, line => line.Contains("query-of-visitor"));
            // The scope of ASP.NET has the path, without the query. It is no line; the console writes scopes only when told to.
            Assert.DoesNotContain(f.Log, line => line.Contains("path-of-visitor") && !line.StartsWith("RequestPath:"));
        }

        await Quiet(gateway.Port, async (client, _) => Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(address)).StatusCode));
        await Quiet(gateway.Port, async (client, secret) =>
        {
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader(TokenHeader, secret);
            using var time = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await socket.ConnectAsync(new($"ws://{client.BaseAddress!.Authority}{address}"), time.Token);
            Assert.Equal(WebSocketMessageType.Close, (await socket.ReceiveAsync(new byte[10], time.Token)).MessageType);
        });
        await Quiet(closed.Port, async (client, _) => await Expect(HttpStatusCode.BadGateway, "external.no_answer", await client.GetAsync(address)));
        await Quiet(FreePort(), async (client, _) => await Expect(HttpStatusCode.BadGateway, "external.no_answer", await client.GetAsync(address)));
        Assert.Equal(2, gateway.Asked.Count(a => a.Target == address[Route.Length..]));
    }

    // Which setting of an operator writes the addresses; the docs say so. Set while the server runs, so each row is also a
    // reload of the configuration. The lines are those the console gets: the provider of the test has its name.
    [Theory]
    [InlineData("LogLevel:Default=Trace", false, false)]
    [InlineData("Console:LogLevel:Default=Information", false, false)]
    [InlineData("Console:LogLevel:Default=Debug", false, false)]
    [InlineData("Console:LogLevel:Default=Trace", false, false)]
    [InlineData("ExternalAppFactory+Lines:LogLevel:Default=Trace", false, false)]
    [InlineData("Console:LogLevel:*=Trace", false, false)]
    [InlineData("Console:LogLevel:Microsoft=Trace", false, false)]
    [InlineData("LogLevel:Microsoft=Debug", false, false)]
    [InlineData("Console:LogLevel:Default=Trace LogLevel:Default=Trace", false, false)]
    [InlineData("LogLevel:*HttpForwarder=Information", true, false)]   // longer than "Yarp"
    [InlineData("LogLevel:*Diagnostics=Information", false, false)]   // shorter than "Microsoft.AspNetCore"
    [InlineData("LogLevel:Yarp=Information", true, false)]
    [InlineData("LogLevel:Yarp.ReverseProxy=Information", true, false)]
    [InlineData("LogLevel:Microsoft.AspNetCore=Information", false, true)]
    [InlineData("Console:LogLevel:Yarp=Information", true, false)]
    [InlineData("Console:LogLevel:Yarp.ReverseProxy=Information", true, false)]
    [InlineData("Console:LogLevel:Default=Trace Console:LogLevel:Yarp.ReverseProxy=Information", true, false)]
    [InlineData("Console:LogLevel:Default=Trace Console:LogLevel:Microsoft.AspNetCore.Hosting=Information", false, true)]
    public async Task Only_a_setting_that_names_the_category_logs_addresses(string settings, bool byProxy, bool byServer)
    {
        await using var gateway = new Gateway(_ => Task.CompletedTask);
        var (answered, failed) = (Caller(gateway.Port).Client, Caller(FreePort()).Client);
        f.LogSettings.Change([.. settings.Split(' ').Select(s => ("Logging:" + s.Split('=')[0], s.Split('=')[1]))]);
        try
        {
            foreach (var (client, status) in new[] { (answered, HttpStatusCode.OK), (failed, HttpStatusCode.BadGateway) })
            {
                var secret = Guid.NewGuid().ToString("n");
                Assert.Equal(status, (await client.GetAsync(Route + "/?access_token=" + secret)).StatusCode);
                var lines = f.Log.Where(l => l.Contains(secret)).ToList();
                Assert.Equal((byProxy, byServer), (lines.Any(l => l.StartsWith("Proxying to")), lines.Any(l => l.StartsWith("Request starting"))));
                if (!byProxy && !byServer) Assert.Empty(lines);
            }
        }
        finally { f.LogSettings.Change(ExternalAppKestrelFactory.Settings.Start); }
    }

    // Quieter than Warning stays as it is, and so does a provider that says nothing of its own.
    [Fact]
    public void No_provider_becomes_louder_by_it()
    {
        LogLevel? Level(string? provider, string category, params LoggerFilterRule[] rules)
        {
            var services = new ServiceCollection();
            services.AddLogging(b => b.QuietAddresses());
            services.Configure<LoggerFilterOptions>(o => { foreach (var rule in rules) o.Rules.Add(rule); });
            return services.BuildServiceProvider().GetRequiredService<IOptions<LoggerFilterOptions>>().Value.Rules
                .LastOrDefault(r => r.ProviderName == provider && r.CategoryName == category)?.LogLevel;
        }

        Assert.Equal(LogLevel.Warning, Level(null, "Yarp"));
        Assert.Equal(LogLevel.Error, Level(null, "Yarp", new LoggerFilterRule(null, null, LogLevel.Error, null)));
        Assert.Equal(LogLevel.None, Level("Console", "Microsoft.AspNetCore", new LoggerFilterRule("Console", null, LogLevel.None, null)));
        Assert.Equal(LogLevel.Error, Level("Console", "Microsoft.AspNetCore", new("Console", null, LogLevel.Trace, null), new("Console", "Microsoft", LogLevel.Error, null)));
        Assert.Null(Level("Console", "Yarp", new LoggerFilterRule("Console", "AspireUI", LogLevel.Trace, null)));
        Assert.Null(Level("Debug", "Yarp", new LoggerFilterRule("Console", null, LogLevel.Trace, null)));
    }

    [Fact]
    public async Task A_container_cannot_pretend_to_be_the_proxy()
    {
        await using var app = new Gateway(ctx =>
        {
            ctx.Response.Headers[ExternalAppGateway.AnswerHeader] = "aspireui";
            ctx.Response.StatusCode = 502;
            return ctx.Response.WriteAsync("""{"code":"external.no_answer","message":"of the app"}""");
        });
        var answer = await Caller(app.Port).Client.GetAsync(Route + "/");
        Assert.Equal((HttpStatusCode.BadGateway, "container"), (answer.StatusCode, Assert.Single(answer.Headers.GetValues(ExternalAppGateway.AnswerHeader))));
        Assert.Contains("of the app", await answer.Content.ReadAsStringAsync());

        // What the gateway says itself is not the app, and its page does not come through.
        await using var closed = new Gateway(_ => Task.CompletedTask, answersItself: true);
        await Expect(HttpStatusCode.BadGateway, "external.no_answer", await Caller(closed.Port).Client.GetAsync(Route + "/"));
        await Expect(HttpStatusCode.BadGateway, "external.no_answer", await Caller(FreePort()).Client.PostAsync(Route + "/", new StringContent("x")));
        await Expect(HttpStatusCode.Conflict, "external.stopped", await Caller(app.Port, "stopped", wanted: false).Client.GetAsync(Route + "/"));
        await Expect(HttpStatusCode.Conflict, "external.stopped", await Caller(app.Port, "failed", wanted: false).Client.GetAsync(Route + "/"));
        Assert.Single(app.Asked);
    }

    [Fact]
    public async Task The_proxy_of_another_token_is_404()
    {
        await using var gateway = new Gateway(_ => Task.CompletedTask);
        var (client, _, _) = Caller(gateway.Port);
        var stranger = f.CreateClient();
        stranger.DefaultRequestHeaders.Add(TokenHeader, f.Services.GetRequiredService<ExternalAppStore>().CreateToken("stranger", new(), [], null).Secret);

        await Expect(HttpStatusCode.NotFound, "external.not_found", await stranger.GetAsync(Route + "/"));
        await Expect(HttpStatusCode.NotFound, "external.not_found", await client.GetAsync(Route.Replace("live", "preview") + "/"));
        await Expect(HttpStatusCode.NotFound, "external.not_found", await client.GetAsync(Route.Replace("app-1", "app-2") + "/"));
        await Expect(HttpStatusCode.Unauthorized, "external.unauthorized", await f.CreateClient().GetAsync(Route + "/"));
        Assert.Empty(gateway.Asked);
    }

    /// <summary>A request as it is written here: a client library would tidy up the path.</summary>
    private async Task<string> Send(string secret, string target, string method = "GET")
    {
        var address = f.CreateClient().BaseAddress!;
        using var client = new TcpClient();
        await client.ConnectAsync(address.Host, address.Port);
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"{method} {target} HTTP/1.1\r\nHost: x\r\n{TokenHeader}: {secret}\r\nConnection: close\r\n\r\n"));
        return await new StreamReader(client.GetStream()).ReadToEndAsync();
    }

    [Theory]
    [InlineData("/proxy", "/")]
    [InlineData("/proxy?a=/../b", "/?a=/../b")]
    [InlineData("/proxy/", "/")]
    [InlineData("/proxy/../../tokens", "/../../tokens")]
    [InlineData("/proxy/../logs", "/../logs")]
    [InlineData("/proxy/%2e%2e/%2E%2e/tokens", "/%2e%2e/%2E%2e/tokens")]
    [InlineData("/proxy/..%2f..%2Ftokens", "/..%2f..%2Ftokens")]
    [InlineData("/proxy/../../../../../../stacks", "/../../../../../../stacks")]
    [InlineData("/proxy/a/./b//c/%C3%BC", "/a/./b//c/%C3%BC")]
    [InlineData("/proxy//evil.example.com/", "//evil.example.com/")]
    [InlineData("/proxy/@evil.example.com:80/", "/@evil.example.com:80/")]
    public async Task What_follows_the_route_ends_at_the_app_as_it_was_sent(string sent, string expected)
    {
        await using var gateway = new Gateway(ctx => ctx.Response.WriteAsync("of the app"));
        var (_, secret, _) = Caller(gateway.Port);

        foreach (var form in new[] { "", "http://x" })
        {
            Assert.Contains("of the app", await Send(secret, form + Route[..^"/proxy".Length] + sent));
            Assert.True(gateway.Asked.TryDequeue(out var asked));
            Assert.Equal(expected, asked.Target);
        }
    }

    // In front of the route, or written so that it is not recognised: refused, and never another route of this server.
    [Theory]
    [InlineData("DELETE", "/api/external/apps/app-1/environments/%6Cive/proxy/../../..")]
    [InlineData("DELETE", "/api/external/apps/%61pp-1/environments/live/proxy/%2e%2e/%2e%2e/%2e%2e")]
    [InlineData("DELETE", "/api/external/apps/x/../app-1")]
    [InlineData("GET", "/api/external/apps/%61pp-1/environments/live/proxy/../../../../../auth/status")]
    [InlineData("DELETE", "/api/x/../external/apps/app-1")]
    public async Task A_path_with_dots_reaches_no_other_route(string method, string target)
    {
        await using var gateway = new Gateway(_ => Task.CompletedTask);
        var (_, secret, app) = Caller(gateway.Port);

        var answer = await Send(secret, target, method);

        Assert.StartsWith("HTTP/1.1 404", answer);
        Assert.Contains("external.not_found", answer);
        Assert.Empty(gateway.Asked);
        Assert.NotNull(f.Services.GetRequiredService<ExternalAppStore>().GetEnvironment(app.Id, "live"));
    }

    [Fact]
    public async Task Bodies_are_passed_on_while_they_come()
    {
        var first = new TaskCompletionSource<string>();
        await using var gateway = new Gateway(async ctx =>
        {
            var buffer = new byte[5];
            await ctx.Request.Body.ReadExactlyAsync(buffer);
            first.SetResult(Encoding.ASCII.GetString(buffer));
            await ctx.Response.WriteAsync("early ");
            await ctx.Response.Body.FlushAsync();
            var rest = 5L;
            var chunk = new byte[81920];
            for (int n; (n = await ctx.Request.Body.ReadAsync(chunk)) > 0;) rest += n;
            await ctx.Response.WriteAsync(rest.ToString());
        });
        var (client, _, _) = Caller(gateway.Port);

        // The app has the first bytes before the last ones were sent. Larger than any limit of the other routes.
        const int size = 60 * 1024 * 1024;
        using var content = new Stream(async (stream, stop) =>
        {
            await stream.WriteAsync("first"u8.ToArray().Concat(new byte[1024 * 1024 - 5]).ToArray(), stop);   // enough to fill the buffers on the way
            await stream.FlushAsync(stop);
            Assert.Equal("first", await first.Task.WaitAsync(TimeSpan.FromSeconds(20), stop));
            var chunk = new byte[1024 * 1024];
            for (var i = 1; i < size / chunk.Length; i++) await stream.WriteAsync(chunk, stop);
        });
        var answer = await client.PostAsync(Route + "/upload", content);

        Assert.Equal("early " + size, await answer.Content.ReadAsStringAsync());
    }

    private sealed class Stream(Func<System.IO.Stream, CancellationToken, Task> write) : HttpContent
    {
        protected override Task SerializeToStreamAsync(System.IO.Stream stream, TransportContext? context) => write(stream, default);
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    [Fact]
    public async Task A_websocket_passes_the_route()
    {
        await using var gateway = new Gateway(async ctx =>
        {
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync("chat");
            var buffer = new byte[100];
            var got = await socket.ReceiveAsync(buffer, default);
            await socket.SendAsync(Encoding.ASCII.GetBytes("back: " + Encoding.ASCII.GetString(buffer, 0, got.Count)), WebSocketMessageType.Text, true, default);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, default);
        });
        var (client, secret, _) = Caller(gateway.Port);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader(TokenHeader, secret);
        socket.Options.AddSubProtocol("chat");

        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await socket.ConnectAsync(new UriBuilder(client.BaseAddress!) { Scheme = "ws", Path = Route + "/ws" }.Uri, time.Token);
        await socket.SendAsync("hello"u8.ToArray(), WebSocketMessageType.Text, true, time.Token);
        var buffer = new byte[100];
        var got = await socket.ReceiveAsync(buffer, time.Token);

        Assert.Equal(("chat", "back: hello"), (socket.SubProtocol, Encoding.ASCII.GetString(buffer, 0, got.Count)));
        Assert.Equal("/ws", gateway.Asked.Single().Target);
    }

    [Fact]
    public async Task Health_is_asked_with_the_key_and_answered_by_the_app_only()
    {
        await using var app = new Gateway(ctx => { ctx.Response.StatusCode = 204; return Task.CompletedTask; });
        await using var closed = new Gateway(_ => Task.CompletedTask, answersItself: true);
        var here = new DeployTarget("local", "This machine", TargetKind.Local);

        Assert.Equal(204, await ExternalAppClient.Ask(here, app.Port, "/health", Key, default));
        Assert.Equal("/health", app.Asked.Single().Target);
        Assert.Null(await ExternalAppClient.Ask(here, app.Port, "/health", new string('2', 64), default));   // 403 of the gateway
        Assert.Null(await ExternalAppClient.Ask(here, closed.Port, "/", Key, default));
        Assert.Null(await ExternalAppClient.Ask(here, FreePort(), "/", Key, default));
    }
}
