using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using AspireUI.Server.Endpoints;
using AspireUI.Server.Models;
using Yarp.ReverseProxy.Forwarder;

namespace AspireUI.Server.Services.ExternalApps;

/// <summary>
/// The configuration of the one HAProxy an app has: the only way in, with a key, and the only way out, to the hosts
/// that were declared. Whatever could write into it is checked here again, whoever forgot to check it before.
/// </summary>
public static class ExternalAppGateway
{
    public const string KeyHeader = "X-App-Gateway-Key";

    /// <summary>
    /// Set by the gateway on every answer of the app, in place of one the app sent. What the gateway answers itself
    /// (no key, no app) is without it, so the two cannot be taken for each other.
    /// </summary>
    public const string AnswerHeader = "X-App-Answer";
    public const string AnswerOfApp = "container";

    private const int HttpsPort = 443;

    /// <summary>
    /// Where a declared host may not lead. <b>Never add ::ffff:0:0/96</b>: HAProxy compares an IPv4 address with IPv6
    /// ranges in that very form, so it would refuse every host. It is not needed: an address in that form, and in
    /// those of ::/96 and 2002::/16, is compared with the IPv4 ranges by HAProxy itself (manual, 7.1.6).
    /// </summary>
    public static readonly IReadOnlyList<string> RefusedRanges =
    [
        "0.0.0.0/8",         // "this" network
        "10.0.0.0/8",        // private
        "100.64.0.0/10",     // carrier-grade NAT
        "127.0.0.0/8",       // loopback
        "169.254.0.0/16",    // link-local, with the metadata service of the clouds
        "172.16.0.0/12",     // private
        "192.0.0.0/24",      // protocol assignments
        "192.0.2.0/24",      // documentation
        "192.88.99.0/24",    // old 6to4 relays
        "192.168.0.0/16",    // private
        "198.18.0.0/15",     // benchmarks
        "198.51.100.0/24",   // documentation
        "203.0.113.0/24",    // documentation
        "224.0.0.0/4",       // multicast
        "240.0.0.0/4",       // reserved, with the broadcast address
        "::/96",             // unspecified, loopback, IPv4 in an old form
        "64:ff9b::/96",      // IPv4 behind NAT64
        "64:ff9b:1::/48",    // the same, for private use
        "100::/64",          // discarded
        "2001::/23",         // protocol assignments, with Teredo
        "2001:db8::/32",     // documentation
        "2002::/16",         // 6to4
        "3fff::/20",         // documentation
        "fc00::/7",          // private
        "fe80::/10",         // link-local
        "fec0::/10",         // site-local
        "ff00::/8",          // multicast
    ];

    // ---- what a deploy may reach

    /// <summary>
    /// An origin like http://nas.example.com:8080 or https://10.0.0.7:8443; null for anything else. Plain http names
    /// its port. An address is IPv4, because the gateway has no IPv6, and none that could only mean the gateway itself.
    /// </summary>
    public static Uri? PrivateOrigin(string? origin)
    {
        if (origin is not { Length: <= 270 }
            || Regex.Match(origin, @"\A(https?)://([a-z0-9.-]+)(?::([1-9][0-9]{0,4}))?\z") is not { Success: true } m) return null;
        var (host, port) = (m.Groups[2].Value, m.Groups[3].Value);
        if (port == "" ? m.Groups[1].Value == "http" : int.Parse(port) > 65535) return null;
        return ExternalAppCompose.IsName(host) || IsAddress(host) ? new Uri(origin) : null;
    }

    private static bool IsAddress(string host) =>
        IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetwork && address.ToString() == host
        && address.GetAddressBytes() is var b && b[0] is not (0 or 127 or >= 224) && !(b[0] == 169 && b[1] == 254);

    /// <summary>What is wrong with the private origins of a token, or null.</summary>
    public static string? Problem(IReadOnlyList<string> privateOrigins)
    {
        var origins = privateOrigins.Select(PrivateOrigin).ToList();
        if (origins.Contains(null))
            return "Each private origin has to be like http://nas.example.com:8080 or https://10.0.0.7:8443: lower case, with a port when it is http, "
                + "a name with a dot or an IPv4 address, and nothing after it.";
        return PortsProblem([.. origins.OfType<Uri>().Distinct()]);
    }

    // Only a TLS greeting says which host is meant, and only when the host has a name.
    private static bool SaysItsName(Uri origin) => origin.Scheme == Uri.UriSchemeHttps && origin.HostNameType == UriHostNameType.Dns;

    private static string? PortsProblem(IReadOnlyList<Uri> origins) =>
        origins.Where(o => !SaysItsName(o)).Any(o => o.Port == HttpsPort || origins.Count(other => other.Port == o.Port) > 1)
            ? "A private origin with http, or with an address, needs a port that no other one uses, and not 443." : null;

    /// <summary>
    /// The names and the private origins behind the hosts of a deploy; null when one of them is neither an https name
    /// nor an origin of the token.
    /// </summary>
    public static (IReadOnlyList<string> Names, IReadOnlyList<Uri> Private)? Reach(IEnumerable<string> hosts, IEnumerable<string> ofToken)
    {
        var allowed = ofToken.Select(PrivateOrigin).OfType<Uri>().ToHashSet();
        var (names, origins) = (new HashSet<string>(), new HashSet<Uri>());
        foreach (var host in hosts)
            if (PrivateOrigin(host) is { } origin && allowed.Contains(origin)) origins.Add(origin);
            else if (ExternalAppCompose.HostOf(host) is { } name) names.Add(name);
            else return null;
        return ([.. names], [.. origins]);
    }

    /// <summary>Where the gateway takes requests for the app: 8080, or the next port no private origin needs.</summary>
    public static int InboundPort(IReadOnlyList<Uri> privateOrigins) =>
        Enumerable.Range(8080, privateOrigins.Count + 1).First(port => privateOrigins.All(o => o.Port != port));

    // ---- the configuration

    /// <summary>
    /// The whole file. <paramref name="hosts"/> are names, reached with TLS on 443. <paramref name="basePath"/> is the
    /// path the app is served under: anything beside it is not passed on, the path itself is not changed.
    /// </summary>
    public static string Config(int appPort, string? basePath, string key, IReadOnlyList<string> hosts, IReadOnlyList<Uri> privateOrigins)
    {
        Require(appPort is > 0 and <= 65535, "port");
        Require(basePath is null || (basePath.Length <= 200 && Regex.IsMatch(basePath, @"\A(/[A-Za-z0-9_-]+)+\z")), "base path");
        Require(Regex.IsMatch(key, @"\A[0-9a-f]{64}\z"), "key");
        Require(hosts.All(ExternalAppCompose.IsName), "hosts");
        Require(privateOrigins.All(o => PrivateOrigin(o.OriginalString) == o) && PortsProblem(privateOrigins) is null, "private origins");

        // The two sides wait equally long, as the manual advises, and as long as the proxy route: an app may work on a
        // request, or wait for one of its own, for minutes. A connection that has become a WebSocket may be silent for
        // the same time.
        // A name is looked up when it is needed, at docker's own name server, and for IPv4 only: the gateway has
        // no other addresses. "init-addr none", because the gateway may be there before the app is.
        var text = new StringBuilder($$"""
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
              bind :{{InboundPort(privateOrigins)}}
              http-request deny deny_status 403 unless { req.fhdr({{KeyHeader}}) -m str {{key}} }
              http-request del-header {{KeyHeader}}

            """);
        if (basePath is not null)
            text.AppendLine($"  http-request deny deny_status 404 unless {{ path {basePath} }} || {{ path_beg {basePath}/ }}");
        text.AppendLine($"""
              default_backend app
            backend app
              mode http
              http-response set-header {AnswerHeader} {AnswerOfApp}
              server app app:{appPort} resolvers docker resolve-prefer ipv4 init-addr none
            """);

        foreach (var port in privateOrigins.Where(SaysItsName).Select(o => o.Port).Concat(hosts.Select(_ => HttpsPort)).Distinct().Order())
        {
            var ofOperator = privateOrigins.Where(o => SaysItsName(o) && o.Port == port).Select(o => o.Host).Distinct().ToList();
            WriteTls(text, port, [.. (port == HttpsPort ? hosts : []).Concat(ofOperator).Distinct()], ofOperator);
        }
        foreach (var origin in privateOrigins.Where(o => !SaysItsName(o)))
            text.AppendLine($"""
                frontend plain{origin.Port}
                  mode tcp
                  bind :{origin.Port}
                  default_backend plain{origin.Port}
                backend plain{origin.Port}
                  mode tcp
                  server origin {origin.Host}:{origin.Port}{(origin.HostNameType == UriHostNameType.Dns ? " resolvers docker resolve-prefer ipv4 init-addr none" : "")}
                """);
        return text.ToString().ReplaceLineEndings("\n");
    }

    // The order is the protection: a greeting, a declared name, an address for it, none that is refused, and then a
    // connection to that very address. Without an address "set-dst" would leave the one the app connected to, which is
    // the gateway. A rule that lacks data waits for it until the delay is over, and then the condition is not met.
    private static void WriteTls(StringBuilder text, int port, IReadOnlyList<string> names, IReadOnlyList<string> ofOperator)
    {
        text.AppendLine($"frontend tls{port}\n  mode tcp\n  bind :{port}\n  tcp-request inspect-delay 10s");
        foreach (var name in names) text.AppendLine($"  acl declared req.ssl_sni -i {name}");
        foreach (var name in ofOperator) text.AppendLine($"  acl of_operator req.ssl_sni -i {name}");
        foreach (var range in RefusedRanges) text.AppendLine($"  acl refused_address var(sess.address) -m ip {range}");
        text.AppendLine($$"""
              tcp-request content reject unless { req.ssl_hello_type 1 }
              tcp-request content reject unless declared
              tcp-request content do-resolve(sess.address,docker,ipv4) req.ssl_sni
              tcp-request content reject unless { var(sess.address) -m found }
              tcp-request content reject if refused_address{{(ofOperator.Count > 0 ? " !of_operator" : "")}}
              tcp-request content set-dst var(sess.address)
              default_backend tls{{port}}
            backend tls{{port}}
              mode tcp
              server resolved 0.0.0.0:{{port}}
            """);
    }

    private static void Require(bool ok, string what)
    {
        if (!ok) throw new ArgumentException($"The {what} cannot be written into the configuration of a gateway.");
    }
}

/// <summary>Requests from this server to an app, always through its gateway.</summary>
public static class ExternalAppClient
{
    // An app is a stranger: no redirect is followed and no cookie kept. No proxy, and nothing added to a request.
    private static readonly SocketsHttpHandler Handler = new()
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, AutomaticDecompression = DecompressionMethods.None,
        ActivityHeadersPropagator = null, ConnectTimeout = TimeSpan.FromSeconds(10), ConnectCallback = Connect,
    };
    private static readonly HttpMessageInvoker Invoker = new(Handler);
    private static readonly HttpClient Http = new(Handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly ForwarderRequestConfig Forwarding = new()
    {
        ActivityTimeout = TimeSpan.FromMinutes(10), Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact,
    };

    /// <summary>The status the app itself answers a GET with; null when it is not the app that answers, or nobody.</summary>
    public static async Task<int?> Ask(DeployTarget target, int port, string path, string key, CancellationToken stop)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Address(target, port, path));
            request.Headers.Add(ExternalAppGateway.KeyHeader, key);
            using var answer = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop);
            return IsOfTheApp(answer) ? (int)answer.StatusCode : null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { return null; }
    }

    /// <summary>
    /// Passes a request on as it came and streams the answer back. False when the app did not answer; then nothing
    /// has been written yet.
    /// </summary>
    /// <param name="path">Path and query for the app, begins with a slash and is not changed on the way.</param>
    public static async Task<bool> Forward(HttpContext ctx, IHttpForwarder forwarder, DeployTarget target, int port, string path, string key)
    {
        var transformer = new Transformer(Address(target, port, path), key);
        var error = await forwarder.SendAsync(ctx, $"http://{Host(target)}:{port}", Invoker, Forwarding, transformer);
        // A caller that went away or sent a broken body is not the app's failure.
        return ctx.Response.HasStarted || (error == ForwarderError.None ? transformer.Answered
            : error is ForwarderError.RequestCanceled or ForwarderError.RequestBodyCanceled or ForwarderError.RequestBodyClient);
    }

    private static string Host(DeployTarget target) => ExternalAppService.Addresses(target)[0];

    // Not normalised: "/.." and "%2e" are for the app to understand, and could not leave its address anyway.
    private static Uri Address(DeployTarget target, int port, string path) =>
        new($"http://{Host(target)}:{port}{path}", new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });

    private static bool IsOfTheApp(HttpResponseMessage answer) =>
        answer.Headers.TryGetValues(ExternalAppGateway.AnswerHeader, out var by) && by.SequenceEqual([ExternalAppGateway.AnswerOfApp]);

    // This machine may have several addresses to try, see Addresses.
    private static async ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken stop)
    {
        var (host, port) = (context.DnsEndPoint.Host, context.DnsEndPoint.Port);
        var hosts = host == "localhost" ? ExternalAppService.OwnAddresses() : [host];
        for (var i = 0; ; i++)
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using var time = CancellationTokenSource.CreateLinkedTokenSource(stop);
            time.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await socket.ConnectAsync(hosts[i], port, time.Token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception e)
            {
                socket.Dispose();
                if (stop.IsCancellationRequested || i == hosts.Count - 1 || e is not (SocketException or OperationCanceledException)) throw;
            }
        }
    }

    // The base copies every header but those of one connection, the Host included, and adds none.
    private sealed class Transformer(Uri address, string key) : HttpTransformer
    {
        public bool Answered { get; private set; }

        public override async ValueTask TransformRequestAsync(HttpContext ctx, HttpRequestMessage request, string prefix, CancellationToken stop)
        {
            await base.TransformRequestAsync(ctx, request, prefix, stop);
            request.RequestUri = address;
            request.Headers.Remove(ExternalAppEndpoints.TokenHeader);
            request.Headers.Remove(ExternalAppGateway.KeyHeader);
            request.Headers.Add(ExternalAppGateway.KeyHeader, key);
        }

        public override async ValueTask<bool> TransformResponseAsync(HttpContext ctx, HttpResponseMessage? response, CancellationToken stop)
        {
            if (response is null || !IsOfTheApp(response)) return false;
            Answered = true;
            var body = await base.TransformResponseAsync(ctx, response, stop);
            ctx.Response.Headers[ExternalAppGateway.AnswerHeader] = ExternalAppGateway.AnswerOfApp;
            return body;
        }
    }
}
