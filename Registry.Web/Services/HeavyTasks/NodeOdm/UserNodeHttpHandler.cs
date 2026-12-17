using System;
using System.Net.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Import;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>
/// The primary handler of the client of the nodes users add (<see cref="NodeOdxClient.GuardedHttpClientName"/>): every
/// connection it opens is judged by the policy of the user-defined nodes (<see cref="SsrfPolicy.ForNodes"/>: the keys of the
/// processing platform, not the import's), on the addresses the host resolves to at that moment, and those addresses are the
/// ones it dials, so a name that resolves elsewhere a second later changes nothing. It follows no redirect itself:
/// <see cref="NodeOdxClient"/> follows the ones it allows, because the token travels in the URL. It never goes through the
/// proxy of the process: the connection would then be the one to the proxy, and the address of the node would never be judged.
/// It keeps no cookies: the handler is shared by the nodes of every user, and the download of an asset may be redirected to
/// the object storage of a node, which must receive nothing a node set.
/// </summary>
public sealed class UserNodeHttpHandler : DelegatingHandler
{
    /// <summary>Initializes the handler over the settings and the log of the processing platform.</summary>
    public UserNodeHttpHandler(IOptions<ProcessingPlatformSettings> settings, ILoggerFactory loggers)
        : base(Create(settings.Value, loggers))
    {
    }

    private static SocketsHttpHandler Create(ProcessingPlatformSettings settings, ILoggerFactory loggers)
    {
        var handler = SsrfHttpHandler.Create(new SsrfGuard(SsrfPolicy.ForNodes(settings), loggers.CreateLogger<SsrfGuard>()),
            NodeOdxClient.MaxRedirects, NodeOdxClient.RequestTimeoutFor(settings), followRedirects: false, useProxy: false);
        handler.UseCookies = false;
        return handler;
    }
}
