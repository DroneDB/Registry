using System;
using System.Globalization;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>
/// Every sentence a user reads about a processing node: the reason a node is marked unverified, the answer of a test, the
/// refusal of a save or of a submit, the error of a task. They come from here and nowhere else, so a surface shows the
/// sentence another surface stored, word for word. None carries a URL or a token (the host a node lives at is shown by its
/// own field), and none uses a long dash.
/// </summary>
public static class NodeSentences
{
    /// <summary>The URL answered, but not as a NodeODX node.</summary>
    public const string NotNode = "This URL does not answer as a NodeODX node.";

    /// <summary>The node answered 401 or 403 to the token.</summary>
    public const string TokenRejected = "The node rejected the token.";

    /// <summary>The stored token cannot be decrypted: the key it was encrypted with is gone.</summary>
    public const string TokenUnreadable = "The stored token can no longer be read. Enter it again.";

    /// <summary>The node redirected somewhere this Hub does not follow.</summary>
    public const string Redirect = "The node redirected to another host, which this Hub does not follow.";

    /// <summary>The host is not in the list of hosts a node may use.</summary>
    public const string HostBlocked = "This host is not allowed on this Hub.";

    /// <summary>The address is on a private or local network and the Hub does not allow those.</summary>
    public const string PrivateNetwork =
        "This address is on a private or local network, which this Hub does not allow.";

    /// <summary>The URL is http and the Hub allows https only.</summary>
    public const string HttpsRequired = "Use an https URL: the token would travel unencrypted.";

    /// <summary>The text is not a URL a node may have.</summary>
    public const string BadUrl = "Enter a URL with a host and no user name, password, query, or fragment.";

    /// <summary>A task on a shared-token node was retried by someone other than its requester.</summary>
    public const string RetryByRequester = "Only the user who started this task can retry it: it runs on their own token.";

    /// <summary>A personal token was given for a node that has a token of its own.</summary>
    public const string NoPersonalToken = "This node does not take a personal token.";

    /// <summary>No node is configured at all (the answer of a submit that names none, as it always was).</summary>
    public const string NoneConfigured = "No NodeODX processing node is configured.";

    /// <summary>A user already has as many active tasks on nodes of their own as the Hub lets them have.</summary>
    public const string TooManyOnUserNodes =
        "You already have the most tasks the Hub lets you run at once on processing nodes of your own. " +
        "Wait for one to finish before starting another.";

    /// <summary>
    /// The id names no node the caller can use: unknown, deleted, or another organization's, which must read the same. As
    /// it always was.
    /// </summary>
    public static string NotConfigured(string? nodeId) => $"NodeODX node '{nodeId}' is not configured.";

    /// <summary>The task has more images than the node takes in one task: refused before anything is uploaded.</summary>
    public static string TooManyImages(int count, int max) => string.Create(CultureInfo.InvariantCulture,
        $"This node takes at most {max} images in one task and this task has {count}. Choose fewer images, or use another node.");

    /// <summary>A shared-token node the caller has stored no token for.</summary>
    public static string NeedsToken(string? title) => $"Add your token for {title} to use this node.";

    /// <summary>
    /// An update sent another address for a node whose preset (titled <paramref name="title"/>) fixes its address, without
    /// making the node custom.
    /// </summary>
    public static string LockedAddress(string? title) =>
        $"The address of a {title} node is fixed: make it a custom node to give it another address.";

    /// <summary>The node could not be reached, for <paramref name="reason"/>.</summary>
    public static string Unreachable(NodeUnreachableReason reason) => $"The node could not be reached: {reason}.";

    /// <summary>The sentence of a request the guarded client refused.</summary>
    public static string ForRefusal(NodeOdxRefusal refusal) => refusal switch
    {
        NodeOdxRefusal.CrossHostRedirect => Redirect,
        NodeOdxRefusal.PrivateNetwork => PrivateNetwork,
        NodeOdxRefusal.TooManyRedirects => NotNode,
        _ => throw new ArgumentOutOfRangeException(nameof(refusal), refusal, null)
    };
}

/// <summary>What kind of failure made a node unreachable.</summary>
public enum NodeUnreachableKind
{
    /// <summary>No answer within the request timeout.</summary>
    TimedOut,

    /// <summary>The connection was refused, or could not be made.</summary>
    ConnectionRefused,

    /// <summary>The host name does not resolve.</summary>
    HostNotFound,

    /// <summary>The TLS handshake failed (certificate, protocol).</summary>
    TlsError,

    /// <summary>The node answered 429.</summary>
    TooManyRequests,

    /// <summary>The node answered 5xx.</summary>
    ServerError
}

/// <summary>Why a node could not be reached: a kind, with the number the kind shows (the seconds, the status).</summary>
public readonly record struct NodeUnreachableReason(NodeUnreachableKind Kind, int Value = 0)
{
    /// <summary>No answer within <paramref name="seconds"/>.</summary>
    public static NodeUnreachableReason TimedOutAfter(int seconds) => new(NodeUnreachableKind.TimedOut, seconds);

    /// <summary>The connection was refused.</summary>
    public static NodeUnreachableReason Refused => new(NodeUnreachableKind.ConnectionRefused);

    /// <summary>The host name does not resolve.</summary>
    public static NodeUnreachableReason NoSuchHost => new(NodeUnreachableKind.HostNotFound);

    /// <summary>The TLS handshake failed.</summary>
    public static NodeUnreachableReason Tls => new(NodeUnreachableKind.TlsError);

    /// <summary>The node answered 429.</summary>
    public static NodeUnreachableReason Throttled => new(NodeUnreachableKind.TooManyRequests);

    /// <summary>The node answered with the server error <paramref name="status"/>.</summary>
    public static NodeUnreachableReason Failed(int status) => new(NodeUnreachableKind.ServerError, status);

    /// <summary>The reason as the sentence of an unreachable node shows it.</summary>
    public override string ToString() => Kind switch
    {
        NodeUnreachableKind.TimedOut => string.Create(CultureInfo.InvariantCulture, $"timed out after {Value} s"),
        NodeUnreachableKind.ConnectionRefused => "connection refused",
        NodeUnreachableKind.HostNotFound => "host not found",
        NodeUnreachableKind.TlsError => "TLS error",
        NodeUnreachableKind.TooManyRequests => "too many requests",
        NodeUnreachableKind.ServerError => string.Create(CultureInfo.InvariantCulture, $"server error {Value}"),
        _ => throw new InvalidOperationException($"Unknown unreachable kind {Kind}.")
    };
}
