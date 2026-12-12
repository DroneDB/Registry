using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Microsoft.Extensions.Options;
using Registry.Web.Models.Configuration;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>Why a URL is not one a node may have on this Hub.</summary>
public enum NodeUrlRefusal
{
    /// <summary>The text is not a URL a node may have (<see cref="NodeUrl.TryParse"/>).</summary>
    BadUrl,

    /// <summary>The URL is http and the Hub allows https only.</summary>
    HttpsRequired,

    /// <summary>The host is not in the list of hosts a node may use.</summary>
    HostBlocked
}

/// <summary>The verdict of <see cref="NodeUrlPolicy.Check"/>: the canonical URL, or why there is none.</summary>
public sealed record NodeUrlCheck
{
    private NodeUrlCheck(NodeUrl? url, NodeUrlRefusal? refusal)
    {
        Url = url;
        Refusal = refusal;
    }

    /// <summary>The canonical URL; null when it was refused.</summary>
    public NodeUrl? Url { get; }

    /// <summary>Why the URL was refused; null when it was not.</summary>
    public NodeUrlRefusal? Refusal { get; }

    /// <summary>Whether the URL passed.</summary>
    [MemberNotNullWhen(true, nameof(Url))]
    public bool Allowed => Url != null;

    /// <summary>The sentence a user is told when the URL was refused; null when it was not.</summary>
    public string? Sentence => Refusal switch
    {
        null => null,
        NodeUrlRefusal.BadUrl => NodeSentences.BadUrl,
        NodeUrlRefusal.HttpsRequired => NodeSentences.HttpsRequired,
        NodeUrlRefusal.HostBlocked => NodeSentences.HostBlocked,
        _ => throw new InvalidOperationException($"Unknown refusal {Refusal}.")
    };

    internal static NodeUrlCheck Pass(NodeUrl url) => new(url, null);

    internal static NodeUrlCheck Refuse(NodeUrlRefusal refusal) => new(null, refusal);
}

/// <summary>
/// The rules a node URL must satisfy on this Hub, applied the same way when a user saves it and every time a stored one is
/// used (a setting turned off after a row was saved stops the row without erasing it, and turning it on brings it back):
/// the form of <see cref="NodeUrl"/>, https unless <see cref="ProcessingPlatformSettings.AllowInsecureNodeUrls"/>, and the
/// host in <see cref="ProcessingPlatformSettings.NodeAllowedHosts"/> when that list is not empty. What the address
/// resolves to is checked where the connection is made (the guarded client), not here.
/// </summary>
public sealed class NodeUrlPolicy
{
    private readonly ProcessingPlatformSettings _settings;

    /// <summary>Initializes the policy over the processing platform settings.</summary>
    public NodeUrlPolicy(IOptions<ProcessingPlatformSettings> settings) => _settings = settings.Value;

    /// <summary>
    /// Checks <paramref name="url"/> in the order the rules are told to a user: the form, then https, then the host list.
    /// </summary>
    public NodeUrlCheck Check(string? url)
    {
        if (!NodeUrl.TryParse(url, out var parsed))
            return NodeUrlCheck.Refuse(NodeUrlRefusal.BadUrl);

        if (!parsed.IsHttps && !_settings.AllowInsecureNodeUrls)
            return NodeUrlCheck.Refuse(NodeUrlRefusal.HttpsRequired);

        var allowed = _settings.NodeAllowedHosts;
        if (allowed is { Length: > 0 } && !allowed.Contains(parsed.Host, StringComparer.OrdinalIgnoreCase))
            return NodeUrlCheck.Refuse(NodeUrlRefusal.HostBlocked);

        return NodeUrlCheck.Pass(parsed);
    }
}
