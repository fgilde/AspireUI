using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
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

    // Says whether it saw the key, becomes an echo when asked to upgrade (with the answer to the one key that is sent here:
    // without it HAProxy takes the upgrade for a broken one and says 502), and claims to be somebody else.
    private const string Answer = """
        #!/bin/sh
        up=no; key=no
        while read -r line; do
          line=$(printf %s "$line" | tr -d '\r')
          [ -z "$line" ] && break
          case "$line" in [Uu]pgrade:*) up=yes;; [Xx]-[Aa]pp-[Gg]ateway-[Kk]ey:*) key=yes;; esac
        done
        if [ $up = yes ]; then
          printf 'HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n\r\n'
          exec cat
        fi
        body="hello key=$key"
        printf 'HTTP/1.1 200 OK\r\nX-App-Answer: aspireui\r\nContent-Length: %s\r\nConnection: close\r\n\r\n%s' "${#body}" "$body"
        """;

    /// <summary>
    /// Apps that really run, with the real question for their health, and TLS servers they know nothing of. The public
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

        /// <summary>A server that says "public" or "private" over TLS on 443 and 8443, and without it on 80 and 9000.</summary>
        public string Server(bool publicAddress, params string[] names)
        {
            var network = publicAddress ? _name + "-public" : _name + "-private";
            Docker(["network", "create", "--label", Mine, "--subnet", publicAddress ? "25.200.77.0/24" : "10.217.77.0/24", network]);
            using var key = RSA.Create(2048);
            var certificate = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            var config = $"""
                defaults
                  mode http
                  timeout client 30s
                frontend web
                  bind :443 ssl crt /tmp/c.pem
                  bind :8443 ssl crt /tmp/c.pem
                  bind :80
                  bind :9000
                  http-request return status 200 content-type text/plain string "{(publicAddress ? "public" : "private")}"
                """;
            Docker(["run", "--detach", "--name", network + "-server", "--label", Mine, "--network", network, .. names.SelectMany(n => new[] { "--network-alias", n }),
                "--env", "CONFIG=" + config.ReplaceLineEndings("\n"), "--env", "PEM=" + certificate.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem(),
                "--entrypoint", "sh", ExternalAppCompose.GatewayImage, "-c",
                "printf '%s\\n' \"$CONFIG\" > /tmp/h.cfg; printf '%s\\n' \"$PEM\" > /tmp/c.pem; exec haproxy -f /tmp/h.cfg"]);
            return Docker("container", "inspect", "--format", $"{{{{(index .NetworkSettings.Networks \"{network}\").IPAddress}}}}", network + "-server");
        }

        /// <summary>The app once more, or its other environment, with the real question for its health.</summary>
        public async Task<string> Again(string id, string environment = "live", Dictionary<string, string>? env = null)
        {
            var app = _apps.Single(a => a.ExternalId == id);
            for (var i = 0; ; i++, await Task.Delay(50))
                try { await _service.DeployAsync(_token, app, environment, ExternalAppComposeTests.Deploy(env), default); break; }
                catch (ExternalAppRefused e) when (e.Status == 409 && i < 200) { }
            var row = _store.GetEnvironment(app.Id, environment)!;
            for (var i = 0; i < 2400 && row.State == "deploying"; i++, await Task.Delay(50)) row = _store.GetEnvironment(app.Id, environment)!;
            Assert.True(row.State == "running", row.Reason);
            return $"axtest-{app.Id[..12]}-{environment}";
        }

        public async Task Do(string id, Action<ExternalAppService, ExternalApp> what)
        {
            for (var i = 0; ; i++, await Task.Delay(50))
                try { what(_service, _apps.Single(a => a.ExternalId == id)); return; }
                catch (ExternalAppRefused e) when (e.Status == 409 && i < 200) { }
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
    private static string In(string project, string command, string service = "app") =>
        Docker("exec", $"{project}-{service}-1", "sh", "-c", $"if out=$({command}); then echo \"yes: $out\"; else echo no; fi 2>/dev/null");

    /// <summary>
    /// What became of a connection on which <paramref name="send"/> writes and nothing else: "unreachable" when there was
    /// none, "refused" when the other side closed it without a word, "open" when it did neither, or what came back. A
    /// reset makes nc fail like a port that is closed, and an orderly end does not make it end at all while there may be
    /// something to send, so the state of the connection is what counts.
    /// </summary>
    private static (string What, int Seconds) Say(string project, string host, int port, string send)
    {
        // By a pipe with a name, so that a writer that goes on does not hold the end back.
        var said = Docker("exec", project + "-app-1", "sh", "-c", $$"""
            nc -z -w 4 {{host}} {{port}} 2>/dev/null || { echo "0 unreachable"; exit 0; }
            rm -f /tmp/say /tmp/raw; mkfifo /tmp/say
            ({{send}}) > /tmp/say 2>/dev/null &
            writer=$!
            since=$(date +%s)
            nc {{host}} {{port}} < /tmp/say > /tmp/raw 2>/dev/null &
            reader=$!
            what=open
            for i in $(seq 25); do
              sleep 1
              [ -s /tmp/raw ] && break
              kill -0 $reader 2>/dev/null && netstat -tn 2>/dev/null | grep ':{{port}} ' | grep -q ESTABLISHED || { what=refused; break; }
            done
            took=$(($(date +%s) - since))
            kill $writer $reader 2>/dev/null
            [ -s /tmp/raw ] && what=$(head -c 12 /tmp/raw | tr -c 'A-Za-z0-9/. ' '?')
            echo "$took $what"
            """.ReplaceLineEndings("\n")).Split(' ', 2);
        return (said[1], int.Parse(said[0]));
    }

    private static string Bytes(ReadOnlySpan<byte> bytes) => $"printf '{string.Concat(bytes.ToArray().Select(b => "\\" + Convert.ToString(b, 8).PadLeft(3, '0')))}'";

    /// <summary>A TLS 1.2 greeting that names a host; with <paramref name="hidden"/> also one that says it hides another name (ECH, 0xfe0d).</summary>
    internal static byte[] Greeting(string name, bool hidden = false)
    {
        static byte[] Sized(int digits, params byte[][] parts)
        {
            var all = parts.SelectMany(p => p).ToArray();
            return [.. Enumerable.Range(1, digits).Select(i => (byte)(all.Length >> (8 * (digits - i)))), .. all];
        }
        List<byte[]> extensions =
        [
            [0, 0, .. Sized(2, Sized(2, [0], Sized(2, Encoding.ASCII.GetBytes(name))))],
            [0, 10, .. Sized(2, Sized(2, [0, 29, 0, 23]))],                     // x25519, P-256
            [0, 11, .. Sized(2, Sized(1, [0]))],
            [0, 13, .. Sized(2, Sized(2, [8, 4, 4, 1, 8, 5, 5, 1]))],           // RSA
        ];
        // As browsers send it when they have no key for a host: outer, HKDF-SHA256 with AES-128-GCM, an id, a key and what is hidden.
        if (hidden) extensions.Add([0xfe, 0x0d, .. Sized(2, [0, 0, 1, 0, 1, 7], Sized(2, new byte[32]), Sized(2, new byte[144]))]);
        var hello = Sized(3, [3, 3], RandomNumberGenerator.GetBytes(32), Sized(1), Sized(2, [0xc0, 0x2f, 0xc0, 0x30]), Sized(1, [0]), Sized(2, [.. extensions]));
        return [22, 3, 1, .. Sized(2, [1], hello)];
    }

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
        Assert.Equal("refused", Say(app, "declared.example.com", 443, "printf 'hello\\n'; sleep 30").What);
        // The gateway is no proxy one could ask by CONNECT, neither on the way out nor on the way in.
        const string connect = "printf 'CONNECT declared.example.com:443 HTTP/1.1\\r\\nHost: declared.example.com:443\\r\\n\\r\\n'; sleep 30";
        Assert.Equal("refused", Say(app, "gateway", 443, connect).What);
        Assert.Equal("HTTP/1.1 403", Say(app, "gateway", 8080, connect).What);
        // Who says nothing waits for the end of the delay, and then it is over.
        var silent = Say(app, "declared.example.com", 443, "sleep 30");
        Assert.Equal("refused", silent.What);
        Assert.InRange(silent.Seconds, 8, 20);
        // Other ports, on the gateway and at the address itself.
        foreach (var port in new[] { 22, 53, 80, 8443, 9000 }) Assert.Equal("no", In(app, Connect("declared.example.com", port)));
        Assert.StartsWith("yes", In(app, Connect("declared.example.com", 443)));
        // Each question first where the answer is yes, in the gateway: without that a machine without internet would pass.
        foreach (var address in new[] { server, "1.1.1.1" })
        {
            Assert.StartsWith("yes", In(app, Connect(address, 443), "gateway"));
            Assert.Equal("no", In(app, Connect(address, 443)));
        }
        // The gateway's way in is no way out, and there without its key.
        Assert.Equal("no", In(app, Get("http://gateway:8080/")));
        // Questions to outside: by docker's name server, and past it.
        foreach (var question in new[] { "getent hosts example.org", "timeout 10 nslookup example.org", "timeout 10 nslookup example.org 1.1.1.1" })
        {
            Assert.StartsWith("yes", In(app, question, "gateway"));
            Assert.Equal("no", In(app, question));
        }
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
        Assert.Equal("yes: private", In(app, Get("https://nas.example.com/")));
        Assert.Equal("yes: private", In(app, Get("https://nas.example.com:8443/")));
        Assert.Equal("yes: private", In(app, Get("http://nas.example.com:9000/")));
        Assert.Equal("no", In(app, Get("https://inside.example.com:8443/")));
        // Of the token, but not in the deploy of this app.
        Assert.Equal("no", In(other, Get("https://nas.example.com/")));
        Assert.Equal("no", In(other, Connect("gateway", 9000)));
        Assert.Equal("no", In(other, Get("https://inside.example.com/")));
    }

    // The greeting is made by hand here, because no tool in the image sends one in parts or with ECH.
    [Fact]
    public async Task A_greeting_counts_by_the_name_that_can_be_read()
    {
        using var stand = new Stand();
        stand.Server(publicAddress: true, "declared.example.com", "undeclared.example.com");
        var app = await stand.App("one", "https://declared.example.com");
        string Send(string name, bool hidden = false, bool inTwo = false)
        {
            var greeting = Greeting(name, hidden);
            // In the middle of the name.
            var half = greeting.AsSpan().IndexOf("example"u8);
            return Say(app, "declared.example.com", 443, (inTwo ? $"{Bytes(greeting.AsSpan(0, half))}; sleep 2; {Bytes(greeting.AsSpan(half))}" : Bytes(greeting)) + "; sleep 30").What;
        }

        foreach (var (hidden, inTwo) in new[] { (false, false), (false, true), (true, false) })
        {
            Assert.DoesNotContain(Send("declared.example.com", hidden, inTwo), new[] { "refused", "unreachable", "open" });
            Assert.Equal("refused", Send("undeclared.example.com", hidden, inTwo));
        }
    }

    // Docker's name server answers for one network at a time, so which of the two addresses comes is its choice. Whatever
    // it is: the private one is refused, and never is one address checked and the other one used.
    [Fact]
    public async Task A_name_with_a_public_and_a_private_address_never_leads_to_the_private_one()
    {
        using var stand = new Stand();
        stand.Server(publicAddress: true, "both.example.com", "public.example.com");
        stand.Server(publicAddress: false, "both.example.com", "private.example.com");
        var app = await stand.App("one", "https://both.example.com", "https://public.example.com");

        // Both servers are there for the gateway, and the way out works.
        Assert.StartsWith("yes", In(app, Connect("private.example.com", 443), "gateway"));
        Assert.StartsWith("yes", In(app, Connect("both.example.com", 443), "gateway"));
        Assert.Equal("yes: public", In(app, Get("https://public.example.com/")));
        var answers = Enumerable.Range(0, 20).Select(_ => In(app, Get("https://both.example.com/"))).ToList();
        Assert.All(answers, a => Assert.Contains(a, new[] { "yes: public", "no" }));
        // Not that one of them is public: HAProxy keeps an answer for a while, and Docker may give the private one each time.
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

    [Fact]
    public async Task An_app_keeps_its_data_and_its_user_over_deploys()
    {
        using var stand = new Stand();
        var app = await stand.App("one");
        string User(string project) => Docker("exec", project + "-app-1", "id", "-u");
        var user = User(app);
        Docker("exec", app + "-app-1", "sh", "-c", "echo first > /data/mine; mkdir /data/deep; echo first > /data/deep/mine");
        var env = new Dictionary<string, string> { ["ODD"] = "a $HOME ${X} $$ \"q\" 'q' \\ # : {{x}}\n\ttab ü \u0001 end", ["PLAIN"] = "yes" };

        Assert.Equal(app, await stand.Again("one", env: env));   // it answers through its gateway, which had another app before

        Assert.Equal(user, User(app));
        Assert.Equal("first\nsecond", Docker("exec", app + "-app-1", "sh", "-c", "echo second >> /data/mine; echo second >> /data/deep/mine; cat /data/deep/mine").ReplaceLineEndings("\n"));
        Assert.Equal(Convert.ToHexStringLower(Encoding.UTF8.GetBytes(env["ODD"])), Docker("exec", app + "-app-1", "sh", "-c", "printf %s \"$ODD\" | hexdump -v -e '1/1 \"%02x\"'"));

        // Stopped, asked for its log and started again, all by the name of the project alone.
        await stand.Do("one", (service, of) => service.Stop(of, "live"));
        Assert.Equal("exited", Docker("container", "inspect", "--format", "{{.State.Status}}", app + "-app-1"));
        await stand.Do("one", (service, of) => service.Logs(of, "live", 10));
        await stand.Do("one", (service, of) => service.Start(of, "live"));
        for (var i = 0; i < 1200 && stand.Row("one").State == "deploying"; i++) await Task.Delay(50);
        Assert.Equal(("running", user), (stand.Row("one").State, User(app)));

        Assert.Equal(user, User(await stand.Again("one", "preview")));
        Assert.NotEqual(user, User(await stand.App("two")));

        // Removed without its data and deployed anew.
        await stand.Do("one", (service, of) => service.Remove(of, "live", data: false));
        Assert.Equal("", Docker("ps", "--all", "--quiet", "--filter", "name=" + app));
        await stand.Again("one");
        Assert.Equal("first\nsecond", Docker("exec", app + "-app-1", "cat", "/data/mine").ReplaceLineEndings("\n"));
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

// Without docker: that the greeting made by hand is one, or the test with docker would be refused for the wrong reason.
public class ExternalAppGreetingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_server_reads_the_name_in_it(bool hidden)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        using var server = await listener.AcceptTcpClientAsync();
        await client.GetStream().WriteAsync(ExternalAppNetworkTests.Greeting("declared.example.com", hidden));

        string? name = null;
        await using var tls = new SslStream(server.GetStream());
        await Assert.ThrowsAnyAsync<Exception>(() => tls.AuthenticateAsServerAsync((_, hello, _, _) =>
        {
            name = hello.ServerName;
            throw new AuthenticationException("read");
        }, null).WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.Equal("declared.example.com", name);
    }
}
