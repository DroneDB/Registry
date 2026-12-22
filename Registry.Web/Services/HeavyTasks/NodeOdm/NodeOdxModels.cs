using System;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>
/// A resolved NodeODX endpoint (base URL + optional access token). Built from
/// <see cref="Registry.Web.Models.Configuration.NodeOdxNodeConfig"/>, or from a node a user added.
/// </summary>
/// <param name="Id">The id the node is addressed by.</param>
/// <param name="Url">The base URL.</param>
/// <param name="Token">The access token, passed as the <c>token</c> query parameter.</param>
/// <param name="Title">The human-readable title.</param>
/// <param name="Guarded">
/// Whether every request to the node goes through the guarded client: its connections reach only addresses the policy of the
/// user-defined nodes allows, and redirects are followed only to the same host. True for the nodes users add, whose
/// address a user chose; false for the nodes the operator configured, which use the plain client as they always did.
/// </param>
/// <param name="RequiresUserToken">Whether the node is a shared-token node of the configuration: one URL for every user,
/// each with a token of their own (its <paramref name="Token"/> is never set from the configuration).</param>
/// <param name="PresetId">The preset a configured node is linked to, for the page where a user gets a token; null for none.</param>
/// <param name="MaxImages">How many images one task may have on this node when its own <c>/info</c> does not say (the
/// configured value of a configured node); null for none.</param>
public sealed record NodeOdxEndpoint(string Id, string Url, string? Token, string? Title, bool Guarded = false,
    bool RequiresUserToken = false, string? PresetId = null, int? MaxImages = null);

/// <summary>
/// NodeODX task lifecycle status codes (NodeODX REST contract).
/// </summary>
public enum NodeOdxTaskStatusCode
{
    Queued = 10,
    Running = 20,
    Failed = 30,
    Completed = 40,
    Canceled = 50
}

/// <summary>Identity / capacity of a NodeODX instance (subset of <c>GET /info</c>).</summary>
/// <param name="Version">The version of the node.</param>
/// <param name="TaskQueueCount">How many tasks the node has queued.</param>
/// <param name="MaxParallelTasks">How many tasks it runs at once (1 when it does not say).</param>
/// <param name="Engine">The engine behind the node (<c>odx</c>, <c>lgt</c>).</param>
/// <param name="EngineVersion">The version of the engine.</param>
/// <param name="MaxImages">How many images one task may have, when the node says.</param>
public sealed record NodeOdxInfo(
    string? Version,
    int TaskQueueCount,
    int MaxParallelTasks,
    string? Engine,
    string? EngineVersion,
    int? MaxImages = null);

/// <summary>Current state of a NodeODX task (subset of <c>GET /task/{uuid}/info</c>).</summary>
public sealed record NodeOdxTaskInfo(
    string Uuid,
    NodeOdxTaskStatusCode StatusCode,
    string? ErrorMessage,
    double Progress,
    int ImagesCount);

/// <summary>
/// A single processing option from NodeODX <c>GET /options</c>.
/// <c>Domain</c> is a string (unit label) for scalar types or a string array for enums.
/// </summary>
public sealed record NodeOdxOption(
    string Name,
    string Type,
    object? Domain,
    string? Help,
    object? Value);

/// <summary>The answer of a node to a request whose status the caller classifies itself, read up to a bound.</summary>
/// <param name="StatusCode">The HTTP status of the final answer (after the redirects that were followed).</param>
/// <param name="Body">The body, or null when it is longer than the bound.</param>
public sealed record NodeOdxRawResponse(int StatusCode, string? Body);

/// <summary>Why a request to a node was refused before it was sent or after a redirect answered it.</summary>
public enum NodeOdxRefusal
{
    /// <summary>The node redirected to another host, to a scheme other than http and https, or from https to http.</summary>
    CrossHostRedirect,

    /// <summary>The node redirected more times than the client follows.</summary>
    TooManyRedirects,

    /// <summary>The address of the node is on a private or local network the Hub does not allow.</summary>
    PrivateNetwork
}

/// <summary>
/// A request to a node the guarded client refused: a redirect it does not follow, or an address it does not dial. Not an
/// <see cref="System.Net.Http.HttpRequestException"/>: the poll of a running task retries those, and a refusal does not
/// pass. The message is one of the node sentences, with no URL and no token in it.
/// </summary>
public sealed class NodeOdxRefusedException : InvalidOperationException
{
    /// <summary>Initializes the exception.</summary>
    /// <param name="refusal">Why the request was refused.</param>
    /// <param name="inner">The failure that led to it, if any.</param>
    public NodeOdxRefusedException(NodeOdxRefusal refusal, Exception? inner = null)
        : base(NodeSentences.ForRefusal(refusal), inner) => Refusal = refusal;

    /// <summary>Why the request was refused.</summary>
    public NodeOdxRefusal Refusal { get; }
}

/// <summary>How far the upload of the files of a task is.</summary>
/// <param name="SentBytes">The bytes of the files sent so far.</param>
/// <param name="TotalBytes">The bytes of all the files.</param>
public readonly record struct NodeOdxUploadProgress(long SentBytes, long TotalBytes);
