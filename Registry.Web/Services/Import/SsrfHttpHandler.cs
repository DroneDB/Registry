using System;
using System.Net.Http;
using System.Net.Sockets;

namespace Registry.Web.Services.Import;

/// <summary>
/// Factory for the SSRF-hardened <see cref="SocketsHttpHandler"/>. The handler's
/// <see cref="SocketsHttpHandler.ConnectCallback"/> resolves the host and validates the resolved
/// address through <see cref="SsrfGuard"/> at the exact moment the socket is opened, then dials those
/// validated IPs. Because the callback runs for the initial request AND for every auto-followed
/// redirect hop, it blocks both:
/// <list type="bullet">
/// <item>redirects (3xx) whose target resolves to a private/reserved address;</item>
/// <item>DNS rebinding, by removing the second name lookup between validation and connect.</item>
/// </list>
/// Redirect chains are capped via <see cref="SocketsHttpHandler.MaxAutomaticRedirections"/>.
/// (<see cref="SocketsHttpHandler"/> is sealed, so this is a configuring factory, not a subclass.)
/// </summary>
public static class SsrfHttpHandler
{
    /// <summary>Name of the SSRF-hardened HTTP client registered with <c>IHttpClientFactory</c>.</summary>
    public const string HttpClientName = "import-ssrf";

    /// <summary>
    /// Builds a <see cref="SocketsHttpHandler"/> that validates every connection's resolved IP through
    /// <paramref name="ssrfGuard"/> before connecting.
    /// </summary>
    /// <param name="ssrfGuard">The guard that validates each resolved address before connecting.</param>
    /// <param name="maxRedirects">Maximum number of redirects to follow (clamped to at least 1).</param>
    /// <param name="connectTimeout">Optional TCP connect timeout; ignored when null or non-positive.</param>
    /// <param name="followRedirects">
    /// Whether the handler follows redirects itself (the default). A caller that decides which redirects to follow turns it
    /// off and follows them itself; each request it sends still passes the guard when its connection is opened.
    /// </param>
    /// <param name="useProxy">
    /// Whether the handler sends its requests through the proxy of the process (<c>HTTPS_PROXY</c>, <c>HTTP_PROXY</c>,
    /// <c>ALL_PROXY</c>), as the imports always did. Through a proxy the connection the guard judges is the one to the proxy,
    /// so the address of the target is never checked: a caller whose target must never be a private address turns it off.
    /// </param>
    /// <returns>The configured handler.</returns>
    public static SocketsHttpHandler Create(SsrfGuard ssrfGuard, int maxRedirects = 5, TimeSpan? connectTimeout = null,
        bool followRedirects = true, bool useProxy = true)
    {
        ArgumentNullException.ThrowIfNull(ssrfGuard);

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = followRedirects,
            MaxAutomaticRedirections = maxRedirects < 1 ? 1 : maxRedirects,
            UseProxy = useProxy
        };

        if (connectTimeout is { } timeout && timeout > TimeSpan.Zero)
            handler.ConnectTimeout = timeout;

        handler.ConnectCallback = async (context, ct) =>
        {
            var host = context.DnsEndPoint.Host;
            var port = context.DnsEndPoint.Port;

            // Resolve + validate, then connect to exactly the validated addresses.
            var addresses = await ssrfGuard.ResolveAndAssertAsync(host, ct);

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };

        return handler;
    }
}
