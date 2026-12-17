using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Registry.Web.Models.DTO;

/// <summary>
/// A processing node of an organization, as the members see it. Never the URL, the token or its ciphertext: the host the
/// node lives at is the <c>displayHost</c>, and whether it has a token is <c>hasToken</c>.
/// </summary>
/// <param name="NodeId">The id of the node (<c>o_</c> and 16 characters), made by the server.</param>
/// <param name="Title">The name members pick it by; unique in the organization without regard to letter case.</param>
/// <param name="Provider">The preset the node was made from, or null for a custom node.</param>
/// <param name="DisplayHost">The host (and the port when it is not the default one) the node lives at.</param>
/// <param name="Verified">Whether the node answered as a node to its token when it was last checked.</param>
/// <param name="LastVerifyError">The sentence that says why the node is not verified; null when it is.</param>
/// <param name="UpdatedBy">The user name of the member who last changed the node.</param>
/// <param name="UpdatedAtUtc">When it was last changed.</param>
/// <param name="Version">Counts the changes: an update names the version it read and is refused when it is no longer the stored one.</param>
/// <param name="Source">Always <c>org</c>: where the node comes from.</param>
/// <param name="HasToken">Whether a token is stored for the node (it is never returned).</param>
/// <param name="Insecure">Whether the node's URL is http, so its token travels unencrypted.</param>
public sealed record OrganizationNodeDto(
    string NodeId,
    string Title,
    string? Provider,
    string? DisplayHost,
    bool Verified,
    string? LastVerifyError,
    string UpdatedBy,
    DateTime UpdatedAtUtc,
    int Version,
    string Source,
    bool HasToken,
    bool Insecure);

/// <summary>The body that adds a node to an organization. The members are nullable so that a missing one is refused with a message of its own.</summary>
public sealed class OrganizationNodeCreateDto
{
    /// <summary>Never accepted: the server makes the id. A request that sends one is refused.</summary>
    public string? NodeId { get; set; }

    /// <summary>The name members pick the node by: at most 100 characters, not blank.</summary>
    public string? Title { get; set; }

    /// <summary>The URL of the node: <c>http</c> or <c>https</c>, a host, an optional port and path, no user name, query or fragment.</summary>
    public string? Url { get; set; }

    /// <summary>The token of the node, if it needs one. Write-only: it is never returned.</summary>
    public string? Token { get; set; }

    /// <summary>The preset the node is made from, or null for a custom node.</summary>
    public string? Provider { get; set; }
}

/// <summary>
/// The body that changes a node. A member that is left out is kept as it is. <c>token</c> is the one that tells absent from
/// null: left out it keeps the stored token, <c>null</c> removes it, a string replaces it.
/// </summary>
public sealed class OrganizationNodeUpdateDto
{
    /// <summary>The version the caller read; the update is refused (409) when the stored one is another.</summary>
    public int? Version { get; set; }

    /// <summary>The new title, or null to keep it.</summary>
    public string? Title { get; set; }

    /// <summary>
    /// The new URL, or null to keep it. A node whose preset fixes its address keeps that address: another URL is refused
    /// (400, <c>errors.url</c>) unless the same update makes the node custom.
    /// </summary>
    public string? Url { get; set; }

    /// <summary>The new preset (an empty string makes the node custom), or null to keep it.</summary>
    public string? Provider { get; set; }

    /// <summary>
    /// The token: left out keeps the stored one, null removes it, a string replaces it. A <see cref="JsonElement"/>, which is
    /// the one type that tells a member that is absent (undefined) from one that is null; an absent one is not written back.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement Token { get; set; }
}

/// <summary>The answer of a test of a node.</summary>
/// <param name="Verified">Whether the node answered as a node to its token.</param>
/// <param name="LastVerifyError">The sentence that says why not; null when it did.</param>
public sealed record NodeTestResultDto(bool Verified, string? LastVerifyError);

/// <summary>
/// A node of another organization the user may copy into this one (route of the importable nodes): what the members see of a
/// node, without its token or URL.
/// </summary>
/// <param name="NodeId">The id of the node in its organization.</param>
/// <param name="Title">The name of the node there.</param>
/// <param name="Provider">The preset it was made from, or null for a custom node.</param>
/// <param name="DisplayHost">The host (and the port when it is not the default one) it lives at.</param>
/// <param name="Verified">Whether it answered as a node to its token when it was last checked.</param>
/// <param name="LastVerifyError">The sentence that says why it is not verified; null when it is.</param>
/// <param name="Insecure">Whether its URL is http, so its token travels unencrypted.</param>
public sealed record ImportableNodeDto(
    string NodeId,
    string Title,
    string? Provider,
    string? DisplayHost,
    bool Verified,
    string? LastVerifyError,
    bool Insecure);

/// <summary>An organization whose nodes the user may copy into another one, with the nodes it holds.</summary>
/// <param name="OrgSlug">The slug of the organization.</param>
/// <param name="OrgName">Its name.</param>
/// <param name="Nodes">The nodes it holds, oldest first.</param>
public sealed record ImportableOrganizationDto(string OrgSlug, string OrgName, IReadOnlyList<ImportableNodeDto> Nodes);

/// <summary>The body that copies a node of another organization into this one.</summary>
public sealed class OrganizationNodeImportDto
{
    /// <summary>The slug of the organization the node is copied from.</summary>
    public string? SourceOrgSlug { get; set; }

    /// <summary>The id of the node in that organization.</summary>
    public string? SourceNodeId { get; set; }

    /// <summary>The title of the copy in this organization (the title of the source when the client does not change it).</summary>
    public string? Title { get; set; }
}

/// <summary>A template an administrator adds a node from (<c>GET /sys/processingNodes/presets</c>).</summary>
/// <param name="Id">The id of the preset; it is the <c>provider</c> of the nodes made from it.</param>
/// <param name="Title">The name of the service.</param>
/// <param name="Url">The address the preset gives its nodes.</param>
/// <param name="LockUrl">
/// Whether the address is fixed: the Registry stores it and ignores the one a client sends with an add, and refuses another
/// one in a change of a node of the preset that keeps it.
/// </param>
/// <param name="TokenHelpUrl">The page where a user gets a token for the service; null when there is none.</param>
public sealed record NodePresetDto(string Id, string Title, string Url, bool LockUrl, string? TokenHelpUrl);

/// <summary>
/// The token of the signed-in user for one shared-token node of the configuration. The token is never returned: only whether
/// there is one and what the node last said to it.
/// </summary>
/// <param name="ConfigNodeId">The id of the node in the configuration.</param>
/// <param name="Title">The name of the node.</param>
/// <param name="HasToken">Whether the user stored a token for the node.</param>
/// <param name="Verified">Whether the node answered as a node to the token when it was last checked.</param>
/// <param name="LastVerifyError">The sentence that says why it is not verified; null when it is, and when there is no token.</param>
/// <param name="TokenHelpUrl">The page where a user gets a token (the preset the node is linked to); null when there is none.</param>
public sealed record NodeCredentialDto(
    string ConfigNodeId,
    string Title,
    bool HasToken,
    bool Verified,
    string? LastVerifyError,
    string? TokenHelpUrl);

/// <summary>The body that stores the token of the user for a shared-token node. Nullable so a missing token is refused with a message of its own.</summary>
public sealed class NodeCredentialSaveDto
{
    /// <summary>The token. Write-only: never returned.</summary>
    public string? Token { get; set; }
}
