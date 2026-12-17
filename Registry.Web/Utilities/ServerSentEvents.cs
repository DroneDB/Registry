using System;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Registry.Web.Utilities;

/// <summary>One server-sent event: its type (the <c>event</c> field) and its data.</summary>
public sealed record ServerSentEvent(string Type, string Data);

/// <summary>
/// A server-sent event stream (<c>text/event-stream</c>): a response that lasts until its client goes away or the
/// application starts stopping, whichever comes first. A graceful stop waits for the responses in flight, so a stream
/// that only ended with its client held the stop for the whole shutdown timeout of the host (and the services stopped
/// after the web server then got a cancelled token). Either way the stream ends cleanly: the response completes and
/// nothing is logged as an error. The client reconnects (after <c>retry</c>), to the next instance after a restart.
/// </summary>
public static class ServerSentEvents
{
    public const string ContentType = "text/event-stream";

    /// <summary>
    /// Writes the stream: the reconnection delay, then every event <paramref name="events"/> yields (numbered from 1 in
    /// its <c>id</c> field), and a keep-alive comment whenever no event came for <paramref name="heartbeat"/>, so proxies
    /// keep the connection open (<c>X-Accel-Buffering: no</c> keeps nginx from buffering it). It returns when the client
    /// goes away (<paramref name="requestAborted"/>), when the application starts stopping
    /// (<paramref name="applicationStopping"/>) or when <paramref name="events"/> is completed.
    /// </summary>
    public static async Task WriteAsync(HttpResponse response, ChannelReader<ServerSentEvent> events,
        TimeSpan heartbeat, TimeSpan reconnectDelay, CancellationToken requestAborted,
        CancellationToken applicationStopping)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(events);

        using var open = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, applicationStopping);
        var ct = open.Token;

        response.ContentType = ContentType;
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";

        var id = 0;
        try
        {
            await SendAsync(response, string.Create(CultureInfo.InvariantCulture,
                $"retry: {(long)reconnectDelay.TotalMilliseconds}\n\n"), ct);

            while (!ct.IsCancellationRequested)
            {
                ServerSentEvent? next = null;
                using (var beat = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    beat.CancelAfter(heartbeat);
                    try
                    {
                        // Completed: the source has no more events, the stream ends
                        if (!await events.WaitToReadAsync(beat.Token))
                            return;
                        events.TryRead(out next);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // No event within the heartbeat: a keep-alive comment is due
                    }
                }

                await SendAsync(response, next is null ? ": ping\n\n" : Format(++id, next), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The client went away, or the application is stopping: the stream ends here
        }
    }

    /// <summary>The text of an event: one <c>data</c> line per line of its data.</summary>
    internal static string Format(int id, ServerSentEvent e)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"id: {id}\nevent: {e.Type}\n");
        foreach (var line in e.Data.Split('\n'))
            text.Append("data: ").Append(line.TrimEnd('\r')).Append('\n');
        return text.Append('\n').ToString();
    }

    private static async Task SendAsync(HttpResponse response, string text, CancellationToken ct)
    {
        await response.WriteAsync(text, ct);
        await response.Body.FlushAsync(ct);
    }
}
