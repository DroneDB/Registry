using System;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Import;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>How a node answered the capability probe.</summary>
public enum NodeProbeOutcome
{
    /// <summary>It answered as a NodeODX node, to this token.</summary>
    Verified,

    /// <summary>It answered 401 or 403: the token is wrong or missing, not the node down.</summary>
    TokenRejected,

    /// <summary>It could not be reached or is overloaded (timeout, refused, no such host, TLS, 429, 5xx).</summary>
    Unreachable,

    /// <summary>It answered, but not as a NodeODX node.</summary>
    NotANode,

    /// <summary>It redirected to another host (or from https to http), which is not followed.</summary>
    CrossHostRedirect,

    /// <summary>Its address is on a private or local network this Hub does not allow.</summary>
    PrivateNetwork
}

/// <summary>
/// The class of a probe's answer and the sentence that tells it. Verified, token rejected and unreachable are states of a
/// node a row keeps (<see cref="IsNodeState"/>); the others refuse the save and change nothing.
/// </summary>
/// <param name="Outcome">The class of the answer.</param>
/// <param name="Sentence">The sentence of the outcome (null when verified); one of <see cref="NodeSentences"/>.</param>
/// <param name="Info">What a verified node said about itself; null otherwise.</param>
public sealed record NodeProbeResult(NodeProbeOutcome Outcome, string? Sentence, NodeOdxInfo? Info = null)
{
    /// <summary>Whether the node is verified.</summary>
    public bool IsVerified => Outcome == NodeProbeOutcome.Verified;

    /// <summary>
    /// Whether the outcome is stored as the state of the node or credential that was probed: verified, token rejected and
    /// unreachable. The other outcomes say the URL is no node here (or not allowed), and nothing is stored for them.
    /// </summary>
    public bool IsNodeState => Outcome is NodeProbeOutcome.Verified or NodeProbeOutcome.TokenRejected
        or NodeProbeOutcome.Unreachable;
}

/// <summary>What the probe request came to: the answer of the node, or the failure of the request.</summary>
/// <param name="Response">The status and body of the final answer; null when the request failed.</param>
/// <param name="Failure">What the request failed with; null when it was answered.</param>
public sealed record NodeProbeAnswer(NodeOdxRawResponse? Response, Exception? Failure);

/// <summary>
/// The capability gate of a node a user adds: one <c>GET /info</c> with the candidate token (no retry, within the request
/// timeout), through the guarded client, classified by <see cref="Classify"/>. A save and a test both ask it, so a node is
/// judged the same way wherever it is checked. It does not limit how often it is asked: the caller does, before it asks.
/// </summary>
public sealed class NodeCapabilityProbe
{
    private readonly INodeOdxClient _client;
    private readonly TimeSpan _timeout;

    /// <summary>Initializes the probe.</summary>
    public NodeCapabilityProbe(INodeOdxClient client, IOptions<ProcessingPlatformSettings> settings)
    {
        _client = client;
        _timeout = NodeOdxClient.RequestTimeoutFor(settings.Value);
    }

    /// <summary>
    /// Probes the node at <paramref name="canonicalUrl"/> (already through <see cref="NodeUrlPolicy"/>) with
    /// <paramref name="token"/> (null for a node without one). A cancel of <paramref name="ct"/> is thrown, not classified.
    /// </summary>
    public async Task<NodeProbeResult> ProbeAsync(string canonicalUrl, string? token, CancellationToken ct)
    {
        var node = new NodeOdxEndpoint("probe", canonicalUrl, string.IsNullOrEmpty(token) ? null : token, null, Guarded: true);
        return Classify(await AskAsync(node, ct), _timeout);
    }

    /// <summary>
    /// The class of a request to a node (its options, its status) that failed with <paramref name="failure"/>, told as the probe
    /// tells a node it asked: a 401 or 403 is a rejected token, a 429 or 5xx and a transport failure are an unreachable node, any other
    /// answer is not a node. The sentence of the result is one of <see cref="NodeSentences"/>, with no URL and no token.
    /// </summary>
    /// <param name="failure">What the request threw.</param>
    public NodeProbeResult Explain(Exception failure) => failure switch
    {
        HttpRequestException { StatusCode: { } status } =>
            Classify(new NodeProbeAnswer(new NodeOdxRawResponse((int)status, null), null), _timeout),
        // An answer that is not what a node sends
        JsonException => NotANode(),
        _ => Classify(new NodeProbeAnswer(null, failure), _timeout)
    };

    // What the request came to; a cancel of the caller is not an answer
    private async Task<NodeProbeAnswer> AskAsync(NodeOdxEndpoint node, CancellationToken ct)
    {
        try
        {
            return new NodeProbeAnswer(await _client.ProbeInfoAsync(node, ct), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            return new NodeProbeAnswer(null, ex);
        }
        catch (OperationCanceledException ex)
        {
            return new NodeProbeAnswer(null, ex);
        }
        catch (TimeoutException ex)
        {
            return new NodeProbeAnswer(null, ex);
        }
        catch (IOException ex)
        {
            return new NodeProbeAnswer(null, ex);
        }
        catch (NodeOdxRefusedException ex)
        {
            return new NodeProbeAnswer(null, ex);
        }
    }

    /// <summary>
    /// The one classification of a probe's answer. Verified: HTTP 200 with a JSON object that has a string
    /// <c>version</c> and a numeric <c>taskQueueCount</c>. Token rejected: 401 or 403 (a node answers a missing or wrong
    /// token with an empty 401, so that is not a node that is down). Unreachable: no answer in time, connection refused, host
    /// not found, TLS failure, 429, 5xx. Not a node: any other answer (another 2xx body, another 4xx, a body that is not
    /// JSON, a redirect that goes nowhere). A redirect to another host and an address the guard blocks have outcomes of
    /// their own.
    /// </summary>
    /// <param name="answer">What the request came to.</param>
    /// <param name="timeout">The time a request was given, for the sentence of a timeout.</param>
    internal static NodeProbeResult Classify(NodeProbeAnswer answer, TimeSpan timeout)
    {
        if (answer.Failure is { } failure)
            return ClassifyFailure(failure, timeout);

        var response = answer.Response ?? throw new ArgumentException("An answer has a response or a failure.", nameof(answer));
        return response.StatusCode switch
        {
            200 => TryReadInfo(response.Body) is { } info
                ? new NodeProbeResult(NodeProbeOutcome.Verified, null, info)
                : NotANode(),
            401 or 403 => new NodeProbeResult(NodeProbeOutcome.TokenRejected, NodeSentences.TokenRejected),
            429 => Unreachable(NodeUnreachableReason.Throttled),
            >= 500 and <= 599 => Unreachable(NodeUnreachableReason.Failed(response.StatusCode)),
            _ => NotANode()
        };
    }

    private static NodeProbeResult NotANode() => new(NodeProbeOutcome.NotANode, NodeSentences.NotNode);

    private static NodeProbeResult Unreachable(NodeUnreachableReason reason) =>
        new(NodeProbeOutcome.Unreachable, NodeSentences.Unreachable(reason));

    private static NodeProbeResult ClassifyFailure(Exception failure, TimeSpan timeout)
    {
        if (failure is NodeOdxRefusedException refused)
            return refused.Refusal switch
            {
                NodeOdxRefusal.CrossHostRedirect => new NodeProbeResult(NodeProbeOutcome.CrossHostRedirect, NodeSentences.Redirect),
                NodeOdxRefusal.PrivateNetwork => new NodeProbeResult(NodeProbeOutcome.PrivateNetwork, NodeSentences.PrivateNetwork),
                _ => NotANode()
            };

        var timedOut = NodeUnreachableReason.TimedOutAfter((int)Math.Ceiling(timeout.TotalSeconds));
        if (failure is OperationCanceledException or TimeoutException)
            return Unreachable(timedOut);

        if (failure is HttpRequestException http)
        {
            // What the guard or the system said while the connection was opened is deeper than the exception of the request
            for (var inner = (Exception?)http; inner != null; inner = inner.InnerException)
                switch (inner)
                {
                    case SsrfUnresolvedException:
                        return Unreachable(NodeUnreachableReason.NoSuchHost);
                    case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData }:
                        return Unreachable(NodeUnreachableReason.NoSuchHost);
                    case SocketException { SocketErrorCode: SocketError.TimedOut }:
                        return Unreachable(timedOut);
                }

            return http.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => Unreachable(NodeUnreachableReason.NoSuchHost),
                HttpRequestError.SecureConnectionError => Unreachable(NodeUnreachableReason.Tls),
                HttpRequestError.InvalidResponse or HttpRequestError.ResponseEnded => NotANode(),
                _ => Unreachable(NodeUnreachableReason.Refused)
            };
        }

        // A connection that broke while the answer was read
        return Unreachable(NodeUnreachableReason.Refused);
    }

    // The node's own words about itself, when the body is what NodeODX sends: an object with a string version and a numeric
    // taskQueueCount (the rest of /info is optional)
    private static NodeOdxInfo? TryReadInfo(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("taskQueueCount", out var queue) || queue.ValueKind != JsonValueKind.Number)
                return null;

            return NodeOdxClient.ParseInfo(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
