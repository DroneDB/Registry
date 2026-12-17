using System;
using System.Globalization;

namespace Registry.Web.Data.Models;

/// <summary>
/// A NodeODX processing node an organization added for its members to run photogrammetry on: its address, an optional
/// token (stored encrypted) and the state of its last check. Deleted with the organization. The task that ran on it keeps
/// its own record of the node (<see cref="JobIndex.NodeId"/> and the columns after it), so the history outlives the row.
/// </summary>
public class OrganizationProcessingNode
{
    /// <summary>The longest <see cref="Title"/> (and so <see cref="TitleKey"/>).</summary>
    public const int TitleMaxLength = 100;

    /// <summary>The longest <see cref="Url"/> (the canonical form of the node URL).</summary>
    public const int UrlMaxLength = 400;

    /// <summary>The id of the node: <c>o_</c> and 16 lowercase base32 characters, made by the server. Key.</summary>
    public string NodeId { get; set; } = null!;

    /// <summary>Slug of the organization (foreign key; indexed with <see cref="TitleKey"/>).</summary>
    public string OrgSlug { get; set; } = null!;

    /// <summary>The name the members see, trimmed and not blank.</summary>
    public string Title { get; set; } = null!;

    /// <summary>
    /// <see cref="Title"/> as <see cref="TitleKeyOf"/> makes it: the unique key of the title within the organization (two
    /// nodes of one organization may share a URL, never a title). On MySQL and MariaDB the column compares binary, so the
    /// index agrees with the application on what is the same title.
    /// </summary>
    public string TitleKey { get; set; } = null!;

    /// <summary>The URL of the node in its canonical form. Several rows of one organization may have the same one.</summary>
    public string Url { get; set; } = null!;

    /// <summary>The token, encrypted; null for a node without one. Never leaves the server, as plain text or as ciphertext.</summary>
    public string? ProtectedToken { get; set; }

    /// <summary>The id of the preset the node was made from (<c>webodm-lightning</c>); null for a custom node.</summary>
    public string? Provider { get; set; }

    /// <summary>
    /// When the node last answered as a NodeODX node to its token (UTC); null while it has not, whether because it was
    /// unreachable or because it rejected the token (<see cref="VerifyError"/> says which).
    /// </summary>
    public DateTime? VerifiedAtUtc { get; set; }

    /// <summary>The sentence that says why the node is not verified; null when it is.</summary>
    public string? VerifyError { get; set; }

    /// <summary>User name of the member who added the node.</summary>
    public string CreatedBy { get; set; } = null!;

    /// <summary>When the node was added (UTC).</summary>
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>User name of the member who last changed the node.</summary>
    public string UpdatedBy { get; set; } = null!;

    /// <summary>When the node was last changed (UTC).</summary>
    public DateTime UpdatedAtUtc { get; set; }

    /// <summary>
    /// Counts the changes made by a user (1 when the node is added). A concurrency token: a write that read an older version
    /// does not overwrite a newer one. A verification does not change it.
    /// </summary>
    public int Version { get; set; }

    /// <summary>The unique key of a title: trimmed and lowercased, in the invariant culture.</summary>
    public static string TitleKeyOf(string title) => title.Trim().ToLower(CultureInfo.InvariantCulture);
}
