using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace RadioPit.Core.Security;

/// <summary>Factories for the two kinds of HttpClient the app uses.</summary>
public static class Http
{
    /// <summary>
    /// Client for api.radiopit.fm. The key is attached only to https requests to the API host,
    /// and redirects are followed manually so it never travels to another host (docs ch. 1).
    /// </summary>
    public static HttpClient CreateApiClient(Func<string?> keyProvider)
    {
        var inner = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(new ApiKeyRedirectHandler(keyProvider) { InnerHandler = inner })
        {
            BaseAddress = ClientInfo.ApiBase,
            Timeout = TimeSpan.FromSeconds(20),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(ClientInfo.UserAgent);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    /// <summary>
    /// Client for untrusted URLs (stream probes, logos, cover art): http(s) only, every redirect
    /// re-checked, and the socket itself refuses to connect to private addresses (defeats DNS rebinding).
    /// </summary>
    public static HttpClient CreateUntrustedClient(TimeSpan? timeout = null)
    {
        var inner = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = PublicOnlyConnectAsync,
        };
        var client = new HttpClient(new GuardedRedirectHandler { InnerHandler = inner })
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(20),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(ClientInfo.UserAgent);
        return client;
    }

    internal static async ValueTask<Stream> PublicOnlyConnectAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        var host = ctx.DnsEndPoint.Host;
        IPAddress[] addrs = IPAddress.TryParse(host.Trim('[', ']'), out var lit)
            ? [lit]
            : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        var allowed = addrs.Where(UrlGuard.IsPublic).ToArray();
        if (allowed.Length == 0)
            throw new BlockedUrlException($"Blocked connection to a private address ({host}).");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    internal static HttpRequestMessage? BuildRedirect(HttpRequestMessage req, HttpResponseMessage resp)
    {
        var code = (int)resp.StatusCode;
        if (code is not (301 or 302 or 303 or 307 or 308)) return null;
        var loc = resp.Headers.Location;
        if (loc is null) return null;
        var target = loc.IsAbsoluteUri ? loc : new Uri(req.RequestUri!, loc);
        var keepMethod = code is 307 or 308 || req.Method == HttpMethod.Get || req.Method == HttpMethod.Head;
        var next = new HttpRequestMessage(keepMethod ? req.Method : HttpMethod.Get, target)
        {
            Version = req.Version,
            VersionPolicy = req.VersionPolicy,
        };
        foreach (var h in req.Headers)
            if (!h.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                next.Headers.TryAddWithoutValidation(h.Key, h.Value);
        if (keepMethod && req.Content is not null) next.Content = req.Content;
        return next;
    }

    internal const int MaxRedirects = 6;
}

internal sealed class ApiKeyRedirectHandler(Func<string?> keyProvider) : DelegatingHandler
{
    public const string HeaderName = "x-api-key";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var current = request;
        for (var hop = 0; ; hop++)
        {
            current.Headers.Remove(HeaderName);
            var uri = current.RequestUri!;
            if (uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals(ClientInfo.ApiHost, StringComparison.OrdinalIgnoreCase))
            {
                var key = keyProvider();
                if (!string.IsNullOrEmpty(key)) current.Headers.TryAddWithoutValidation(HeaderName, key);
            }
            var resp = await base.SendAsync(current, ct).ConfigureAwait(false);
            var next = hop < Http.MaxRedirects ? Http.BuildRedirect(current, resp) : null;
            if (next is null) return resp;
            resp.Dispose();
            current = next;
        }
    }
}

internal sealed class GuardedRedirectHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var current = request;
        for (var hop = 0; ; hop++)
        {
            if (!UrlGuard.IsAllowedScheme(current.RequestUri!))
                throw new BlockedUrlException("Only http and https addresses are allowed.");
            current.Headers.Remove(ApiKeyRedirectHandler.HeaderName); // belt and braces
            var resp = await base.SendAsync(current, ct).ConfigureAwait(false);
            var next = hop < Http.MaxRedirects ? Http.BuildRedirect(current, resp) : null;
            if (next is null) return resp;
            resp.Dispose();
            current = next;
        }
    }
}
