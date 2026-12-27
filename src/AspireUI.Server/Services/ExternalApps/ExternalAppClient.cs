using System.Net;
using System.Net.Sockets;
using AspireUI.Server.Endpoints;
using AspireUI.Server.Models;
using Yarp.ReverseProxy.Forwarder;

namespace AspireUI.Server.Services.ExternalApps;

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
