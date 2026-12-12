using System;
using Microsoft.Extensions.Options;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.NodeOdx;

namespace Registry.Web.Services.Processing;

/// <summary>
/// What the fields of an organization's node must be, told as the refusal of the field (400, <c>errors.title</c>,
/// <c>errors.url</c>, <c>errors.token</c>, <c>errors.provider</c>), so a client shows each at its input. One place for the
/// create and the update of a node.
/// </summary>
public sealed class OrganizationNodeRules
{
    /// <summary>The longest token accepted: far above any real one, far below the column that holds its ciphertext.</summary>
    public const int TokenMaxLength = 2048;

    private readonly NodeUrlPolicy _policy;
    private readonly NodePresetCatalog _presets;

    /// <summary>Initializes the rules over the URL policy of the Hub, the presets and the limit of the settings.</summary>
    public OrganizationNodeRules(NodeUrlPolicy policy, NodePresetCatalog presets, IOptions<ProcessingPlatformSettings> settings)
    {
        _policy = policy;
        _presets = presets;
        MaxNodes = Math.Max(1, settings.Value.MaxNodesPerOrganization);
    }

    /// <summary>How many nodes an organization may have (at least 1).</summary>
    public int MaxNodes { get; }

    /// <summary>The title, trimmed.</summary>
    /// <exception cref="InvalidFieldException">The title is missing, blank or longer than <see cref="OrganizationProcessingNode.TitleMaxLength"/>.</exception>
    public static string Title(string? title)
    {
        var trimmed = title?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new InvalidFieldException("title", "Enter a title for the node.");
        if (trimmed.Length > OrganizationProcessingNode.TitleMaxLength)
            throw new InvalidFieldException("title",
                $"The title is at most {OrganizationProcessingNode.TitleMaxLength} characters.");
        return trimmed;
    }

    /// <summary>The token, trimmed; null for none (missing or blank).</summary>
    /// <exception cref="InvalidFieldException">The token is longer than <see cref="TokenMaxLength"/>.</exception>
    public static string? Token(string? token)
    {
        var trimmed = token?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;
        if (trimmed.Length > TokenMaxLength)
            throw new InvalidFieldException("token", "The token is too long.");
        return trimmed;
    }

    /// <summary>
    /// The preset a node is made from; null for a custom node (missing or blank). A name must be a preset of the Hub that is
    /// offered: while the built-in presets are disabled a new node is not made from one, but a node that already is keeps it
    /// (<paramref name="stored"/>), so changing its other fields still works.
    /// </summary>
    /// <param name="provider">The provider the request names.</param>
    /// <param name="stored">The provider the node has now; null for a node that is being added.</param>
    /// <exception cref="InvalidFieldException">The provider names no preset, or one that is not offered.</exception>
    public NodePreset? Preset(string? provider, string? stored = null)
    {
        if (string.IsNullOrWhiteSpace(provider))
            return null;

        var preset = NodePresetCatalog.Find(provider);
        var kept = preset != null && string.Equals(preset.Id, stored, StringComparison.OrdinalIgnoreCase);
        if (preset == null || (!kept && !_presets.IsOffered(preset.Id)))
            throw new InvalidFieldException("provider", "Unknown provider.");
        return preset;
    }

    /// <summary>The preset a stored node was made from; null for a custom node, and for a provider the Hub no longer knows.</summary>
    public NodePreset? StoredPreset(string? provider) => string.IsNullOrWhiteSpace(provider) ? null : NodePresetCatalog.Find(provider);

    /// <summary>
    /// The URL a node of <paramref name="preset"/> has: the preset's own when its address is locked, whatever the request sent,
    /// else what the request sent (null when it sent none).
    /// </summary>
    public static string? UrlSent(NodePreset? preset, string? sent) => preset is { LockUrl: true } ? preset.Url : sent;

    /// <summary>
    /// The URL of an update (see <see cref="UrlSent"/>), for a node that is <paramref name="stored"/> now and that the update
    /// leaves at <paramref name="preset"/>: a node whose preset fixes its address keeps it, and an address sent for it is
    /// refused rather than ignored, so a client never takes the answer of the update for a move that was not made. The
    /// preset's own address changes nothing and is accepted; an update that makes the node custom (no preset) takes the
    /// address it sends.
    /// </summary>
    /// <param name="stored">The preset of the node as it is stored; null for a custom node.</param>
    /// <param name="preset">The preset the node has after the update; null when the update makes it custom.</param>
    /// <param name="sent">The URL the update sends; null when it sends none.</param>
    /// <exception cref="InvalidFieldException">An address other than the preset's own, for a node whose preset fixes it.</exception>
    public static string? UrlSentForUpdate(NodePreset? stored, NodePreset? preset, string? sent)
    {
        if (sent != null && stored is { LockUrl: true } && preset is { LockUrl: true } && !IsAddressOf(preset, sent))
            throw new InvalidFieldException("url", NodeSentences.LockedAddress(preset.Title));
        return UrlSent(preset, sent);
    }

    // The URL is the preset's own address, in any spelling of it that parses to the same canonical URL
    private static bool IsAddressOf(NodePreset preset, string url) =>
        NodeUrl.TryParse(url, out var parsed) && NodeUrl.TryParse(preset.Url, out var own) && parsed.Canonical == own.Canonical;

    /// <summary>
    /// The URL of a node, parsed and checked by the rules of the Hub: its form, https, the list of hosts. What the address
    /// resolves to is checked where the connection is made.
    /// </summary>
    /// <exception cref="InvalidFieldException">The URL is refused; the message is one of the node sentences.</exception>
    public NodeUrl Url(string? url)
    {
        var check = _policy.Check(url);
        return check.Allowed ? check.Url : throw new InvalidFieldException("url", check.Sentence!);
    }

    /// <summary>
    /// The URL of an update: the form is always checked, the rest (https, the list of hosts) only when the URL changes from
    /// <paramref name="stored"/>, so a title edit of a node whose host was taken off the list later still goes through.
    /// </summary>
    /// <exception cref="InvalidFieldException">The URL is refused; the message is one of the node sentences.</exception>
    public NodeUrl UrlOfUpdate(string url, string stored)
    {
        if (!NodeUrl.TryParse(url, out var parsed))
            throw new InvalidFieldException("url", NodeSentences.BadUrl);
        return parsed.Canonical == stored ? parsed : Url(url);
    }
}
