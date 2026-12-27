using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AspireUI.Server.Models;
using AspireUI.Server.Services;
using AspireUI.Server.Services.ExternalApps;

// Whether the gateway really is the only way in and out, asked from inside an app. Every "does not answer" here has a
// question next to it that is asked the same way and is answered; without that a missing tool would look like a wall.
[Trait("Category", "Docker")]
public class ExternalAppNetworkTests
{
    private static readonly string Revision = new('a', 64);
    private const string Mine = "aspireui.external.test=1";

    private static string Docker(params string[] argv)
    {
        var result = new DeployService().RunArgv(120_000, argv);
        Assert.True(result.Ok, string.Join(' ', argv) + ": " + result.Log);
        return result.Log.Trim();
    }

    // Says whether it saw the key, becomes an echo when asked to upgrade, and claims to be somebody else.
    private const string Answer = """
        #!/bin/sh
        up=no; key=no
        while read -r line; do
          line=$(printf %s "$line" | tr -d '\r')
          [ -z "$line" ] && break
          case "$line" in [Uu]pgrade:*) up=yes;; [Xx]-[Aa]pp-[Gg]ateway-[Kk]ey:*) key=yes;; esac
        done
        if [ $up = yes ]; then
          printf 'HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n\r\n'
          exec cat
        fi
        body="hello key=$key"
        printf 'HTTP/1.1 200 OK\r\nX-App-Answer: aspireui\r\nContent-Length: %s\r\nConnection: close\r\n\r\n%s' "${#body}" "$body"
        """;

    /// <summary>
    /// Apps that really run, with the real question for their health, and a TLS server they know nothing of. The
    /// server's network has an address range no refused range covers, so that it can stand for a public host; the
    /// range is used on this Docker host only and goes with the test.
    /// </summary>
    private sealed class Stand : IDisposable
    {
        private readonly string _name = "axtest-" + Guid.NewGuid().ToString("n")[..12];
        private readonly List<ExternalApp> _apps = [];
        private readonly string _root = Directory.CreateTempSubdirectory("aspireui-ext-").FullName;
        private readonly ExternalAppStore _store;
        private readonly ExternalAppService _service;
        private readonly ExternalToken _token;

        public Stand(params string[] privateOrigins)
        {
            var runner = new DeployService();
            var here = new DeployTarget("local", "This machine", TargetKind.Local);
            ExternalDocker docker = (_, env, line, stop, argv) => runner.WithEnvironment(env).RunArgv(line, stop, argv);
            var db = Path.Combine(_root, "t.db");
            _store = new(db, new SecretStore(db));
            _token = _store.CreateToken("network", new(), privateOrigins, null).Token;
            _service = new(_store, new(_store, _ => here, docker, Path.Combine(_root, "builds"), "axtest-"), _ => here, docker,
                Path.Combine(_root, "run"), _ => [], namePrefix: "axtest-");
        }

        /// <summary>A server that says "public" over TLS on 443 and 8443, and without it on 80 and 9000.</summary>
        public string Server(bool publicAddress, params string[] names)
        {
            var network = publicAddress ? _name + "-public" : _name + "-private";
            Docker(["network", "create", "--label", Mine, "--subnet", publicAddress ? "25.200.77.0/24" : "10.217.77.0/24", network]);
            using var key = RSA.Create(2048);
            var certificate = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            const string config = """
                defaults
                  mode http
                  timeout client 30s
                frontend web
                  bind :443 ssl crt /tmp/c.pem
                  bind :8443 ssl crt /tmp/c.pem
                  bind :80
                  bind :9000
                  http-request return status 200 content-type text/plain string "public"
                """;
            Docker(["run", "--detach", "--name", network + "-server", "--label", Mine, "--network", network, .. names.SelectMany(n => new[] { "--network-alias", n }),
                "--env", "CONFIG=" + config.ReplaceLineEndings("\n"), "--env", "PEM=" + certificate.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem(),
                "--entrypoint", "sh", ExternalAppCompose.GatewayImage, "-c",
                "printf '%s\\n' \"$CONFIG\" > /tmp/h.cfg; printf '%s\\n' \"$PEM\" > /tmp/c.pem; exec haproxy -f /tmp/h.cfg"]);
            return Docker("container", "inspect", "--format", $"{{{{(index .NetworkSettings.Networks \"{network}\").IPAddress}}}}", network + "-server");
        }

        /// <summary>Runs an app and gives its project; its gateway can reach the servers that are there by then.</summary>
        public async Task<string> App(string id, params string[] hosts)
        {
            var app = new ExternalApp(ExternalAppStore.NewAppId(), _token.Id, id, id, "kim", new Dictionary<string, string>(), []);
            _store.SaveApp(app);
            _apps.Add(app);
            var image = $"axtest-{app.Id[..12]}:{Revision}";
            var folder = Directory.CreateDirectory(Path.Combine(_root, "image-" + id)).FullName;
            File.WriteAllText(Path.Combine(folder, "answer.sh"), Answer.ReplaceLineEndings("\n") + "\n");
            File.WriteAllText(Path.Combine(folder, "Dockerfile"), $"FROM {HostCapabilities.ProbeImage}\nCOPY answer.sh /answer.sh\nRUN chmod 755 /answer.sh\n"
                + "CMD [\"nc\", \"-lk\", \"-p\", \"8080\", \"-e\", \"/answer.sh\"]\n");
            Docker("build", "--label", $"aspireui.external={app.Id}", "--label", Mine, "-t", image, folder);
            _store.SaveBuild(new(app.Id, Revision, "succeeded", "", image, null, "now", "now"));

            var row = await _service.DeployAsync(_token, app, "live", ExternalAppComposeTests.Deploy(hosts: hosts), default);
            for (var i = 0; i < 6000 && row.State == "deploying"; i++, await Task.Delay(50)) row = _store.GetEnvironment(app.Id, "live")!;
            Assert.True(row.State == "running", row.Reason);

            var project = $"axtest-{app.Id[..12]}-live";
            foreach (var network in Docker("network", "ls", "--format", "{{.Name}}", "--filter", "name=" + _name).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                Docker("network", "connect", network.Trim(), project + "-gateway-1");
            return project;
        }

        public ExternalEnvironment Row(string id) => _store.GetEnvironment(_apps.Single(a => a.ExternalId == id).Id, "live")!;
        public string Key(string id) => _store.Reveal(Row(id).GatewayKeyRef)!;

        public void Dispose()
        {
            // All of it, whatever fails on the way.
            List<Exception> failed = [];
            void Try(Action what) { try { what(); } catch (Exception e) { failed.Add(e); } }
            foreach (var kind in new[] { "public", "private" })
                Try(() => Docker("rm", "--force", "--volumes", $"{_name}-{kind}-server"));
            foreach (var app in _apps)
            {
                foreach (var kind in new[] { "public", "private" })
                    new DeployService().RunArgv(30_000, "network", "disconnect", "--force", $"{_name}-{kind}", $"axtest-{app.Id[..12]}-live-gateway-1");
                Try(() => _service.Remove(app, null, data: true));
            }
            Try(() => Docker("network", "rm", "--force", _name + "-public", _name + "-private"));
            foreach (var app in _apps)
                Try(() => Assert.Equal("", Docker("ps", "--all", "--quiet", "--filter", "name=axtest-" + app.Id[..12]) + Docker("network", "ls", "--quiet", "--filter", "name=axtest-" + app.Id[..12])
                    + Docker("volume", "ls", "--quiet", "--filter", "name=axtest-" + app.Id[..12]) + Docker("image", "ls", "--quiet", "--filter", $"label=aspireui.external={app.Id}")));
            if (failed.Count > 0) throw new AggregateException(failed);
        }
    }

    // "yes: ..." with what it wrote, or "no".
    private static string In(string project, string command) =>
        Docker("exec", project + "-app-1", "sh", "-c", $"if out=$({command}); then echo \"yes: $out\"; else echo no; fi 2>/dev/null");

    private static string Get(string url) => $"wget -q -O - -T 15 --no-check-certificate {url} 2>/dev/null";
    private static string Connect(string address, int port) => $"nc -z -w 4 {address} {port} 2>/dev/null";

    [Fact]
    public async Task Only_declared_hosts_are_reachable()
    {
        using var stand = new Stand();
        var server = stand.Server(publicAddress: true, "declared.example.com", "undeclared.example.com");
        var app = await stand.App("one", "https://declared.example.com");
        var gateway = In(app, "getent hosts gateway | cut -d' ' -f1")["yes: ".Length..].Trim();

        Assert.Equal("yes: public", In(app, Get("https://declared.example.com/")));

        // A name that was not declared: it has no address here, and the gateway does not take it either.
        Assert.Equal("no", In(app, "getent hosts undeclared.example.com"));
        Assert.Equal("no", In(app, Get("https://undeclared.example.com/")));
        Assert.Equal("no", In(app, Get("https://gateway/")));                              // another name in the greeting
        Assert.Equal("no", In(app, Get($"https://{gateway}/")));                           // a greeting without a name
        // No TLS.
        Assert.Equal("no", In(app, Get("http://declared.example.com:443/")));
        Assert.Equal("yes: ", In(app, "printf 'hello\\n' | nc -w 14 declared.example.com 443"));   // closed without a word
        // Other ports, on the gateway and at the address itself.
        foreach (var port in new[] { 22, 53, 80, 8443, 9000 }) Assert.Equal("no", In(app, Connect("declared.example.com", port)));
        Assert.StartsWith("yes", In(app, Connect("declared.example.com", 443)));
        foreach (var address in new[] { server, "1.1.1.1" }) Assert.Equal("no", In(app, Connect(address, 443)));
        // The gateway's way in is no way out, and there without its key.
        Assert.Equal("no", In(app, Get("http://gateway:8080/")));
        // Questions to outside: by docker's name server, and past it.
        Assert.Equal("no", In(app, "getent hosts example.org"));
        Assert.Equal("no", In(app, "timeout 10 nslookup example.org"));
        Assert.Equal("no", In(app, "timeout 10 nslookup example.org 1.1.1.1"));
        Assert.Equal("no", In(app, $"timeout 10 nslookup example.org {gateway}"));
        // What works at the end as at the beginning: the refusals were none of a gateway that had died.
        Assert.Equal("yes: public", In(app, Get("https://declared.example.com/")));
    }

    [Fact]
    public async Task A_declared_host_that_resolves_to_a_private_address_is_refused()
    {
        using var stand = new Stand("https://nas.example.com", "https://nas.example.com:8443", "http://nas.example.com:9000");
        var server = stand.Server(publicAddress: false, "inside.example.com", "nas.example.com");
        Assert.StartsWith("10.217.77.", server);
        var app = await stand.App("one", "https://inside.example.com", "https://nas.example.com", "https://nas.example.com:8443", "http://nas.example.com:9000");
        var other = await stand.App("two", "https://inside.example.com");

        Assert.Equal("no", In(app, Get("https://inside.example.com/")));
        Assert.Equal("yes: public", In(app, Get("https://nas.example.com/")));
        Assert.Equal("yes: public", In(app, Get("https://nas.example.com:8443/")));
        Assert.Equal("yes: public", In(app, Get("http://nas.example.com:9000/")));
        Assert.Equal("no", In(app, Get("https://inside.example.com:8443/")));
        // Of the token, but not in the deploy of this app.
        Assert.Equal("no", In(other, Get("https://nas.example.com/")));
        Assert.Equal("no", In(other, Connect("gateway", 9000)));
        Assert.Equal("no", In(other, Get("https://inside.example.com/")));
    }

    [Fact]
    public async Task The_host_is_not_reachable()
    {
        using var stand = new Stand();
        var app = await stand.App("one", "https://declared.example.com");
        await stand.App("two");
        var published = stand.Row("two").HostPort;

        string Gateway(string network) => Docker("network", "inspect", "--format", "{{(index .IPAM.Config 0).Gateway}}", network);
        // Asked the same way the app's own gateway answers.
        Assert.StartsWith("yes", In(app, Connect("gateway", 8080)));
        foreach (var address in new[] { Gateway("bridge"), Gateway(app + "_outer"), "host.docker.internal", "gateway.docker.internal" })
            foreach (var port in new[] { published, 22, 2375, 2376 })
                Assert.Equal("no", In(app, Connect(address, port)));
        // Where the host would be on the app's own network.
        Assert.Equal("no", In(app, "ip route | grep ^default"));
        Assert.DoesNotContain("Gateway\":\"1", Docker("network", "inspect", "--format", "{{json .IPAM.Config}}", app + "_inner"));
    }

    [Fact]
    public async Task Two_apps_do_not_see_each_other()
    {
        using var stand = new Stand();
        var (one, two) = (await stand.App("one"), await stand.App("two"));
        string Address(string project, string service, string network) =>
            Docker("container", "inspect", "--format", $"{{{{(index .NetworkSettings.Networks \"{project}_{network}\").IPAddress}}}}", $"{project}-{service}-1");

        foreach (var (from, to) in new[] { (one, two), (two, one) })
        {
            Assert.StartsWith("yes", In(from, Connect(Address(from, "gateway", "inner"), 8080)));
            foreach (var name in new[] { to + "-app-1", to + "-gateway-1" }) Assert.Equal("no", In(from, "getent hosts " + name));
            foreach (var address in new[] { Address(to, "app", "inner"), Address(to, "gateway", "inner"), Address(to, "gateway", "outer") })
                Assert.Equal("no", In(from, Connect(address, 8080)));
            Docker("exec", from + "-app-1", "sh", "-c", $"echo {from} > /data/mine");
        }
        foreach (var project in new[] { one, two })
        {
            Assert.Equal(project, Docker("exec", project + "-app-1", "cat", "/data/mine"));
            Assert.Equal(project + "_data", Docker("container", "inspect", "--format", "{{range .Mounts}}{{if eq .Destination \"/data\"}}{{.Name}}{{end}}{{end}}", project + "-app-1"));
        }
    }

    [Fact]
    public async Task The_published_port_is_useless_without_the_key()
    {
        using var stand = new Stand();
        await stand.App("one");
        await stand.App("two");
        using var client = new HttpClient();
        async Task<(HttpStatusCode, string, string?)> Ask(params string[] keys)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://localhost:{stand.Row("one").HostPort}/");
            if (keys.Length > 0) request.Headers.TryAddWithoutValidation(ExternalAppGateway.KeyHeader, keys);
            using var answer = await client.SendAsync(request);
            return (answer.StatusCode, await answer.Content.ReadAsStringAsync(), answer.Headers.TryGetValues(ExternalAppGateway.AnswerHeader, out var by) ? string.Join(',', by) : null);
        }

        // The app does not see the key, and its own word about who answers is replaced.
        Assert.Equal((HttpStatusCode.OK, "hello key=no", "container"), await Ask(stand.Key("one")));
        foreach (var keys in new string[][] { [], [""], ["wrong"], [stand.Key("two")], [stand.Key("one")[1..]], [stand.Key("one").ToUpperInvariant() + "0"] })
        {
            var (status, body, by) = await Ask(keys);
            Assert.Equal((HttpStatusCode.Forbidden, null), (status, by));
            Assert.DoesNotContain("hello", body);
        }
    }

    // Without a client for WebSockets: after the upgrade the bytes of both sides pass as they are.
    [Fact]
    public async Task A_websocket_passes_through()
    {
        using var stand = new Stand();
        await stand.App("one");
        using var client = new TcpClient();
        await client.ConnectAsync("localhost", stand.Row("one").HostPort);
        client.ReceiveTimeout = 20_000;
        using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"GET /ws HTTP/1.1\r\nHost: x\r\n{ExternalAppGateway.KeyHeader}: {stand.Key("one")}\r\n"
            + "Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n"));

        var head = new List<string>();
        while (reader.ReadLine() is { Length: > 0 } line) head.Add(line.ToLowerInvariant());
        Assert.StartsWith("http/1.1 101", head[0]);
        Assert.Contains("x-app-answer: container", head);
        foreach (var text in new[] { "one", "two" })
        {
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(text + "\n"));
            Assert.Equal(text, reader.ReadLine());
        }
    }
}
