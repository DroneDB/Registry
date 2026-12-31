using System;
using Registry.Common;

namespace Registry.Web.Data.Models;

/// <summary>
/// The offer of one level in one organization to one e-mail address. An address has at most one for each organization;
/// deleted with its organization.
/// </summary>
public class OrganizationInvitation
{
    /// <summary>The longest <see cref="Email"/>.</summary>
    public const int EmailMaxLength = 256;

    /// <summary>The longest <see cref="TokenHash"/>: a SHA-256 written in hexadecimal.</summary>
    public const int TokenHashMaxLength = 64;

    /// <summary>Id of the invitation (primary key).</summary>
    public Guid Id { get; set; }

    /// <summary>Slug of the organization the invitation is for.</summary>
    public string OrganizationSlug { get; set; } = null!;

    /// <summary>The organization the invitation is for.</summary>
    public Organization Organization { get; set; } = null!;

    /// <summary>The invited address, in lower case.</summary>
    public string Email { get; set; } = null!;

    /// <summary>The level the invitation gives.</summary>
    public OrganizationPermissions Permissions { get; set; }

    /// <summary>
    /// Hash of the token of the link; the token itself is not stored. The invitations of one e-mail share it until one of
    /// them is sent again.
    /// </summary>
    public string TokenHash { get; set; } = null!;

    /// <summary>User name of who sent the invitation.</summary>
    public string InvitedBy { get; set; } = null!;

    /// <summary>When the invitation was made (UTC).</summary>
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>When its e-mail was last sent (UTC), or null: not sent.</summary>
    public DateTime? SentAtUtc { get; set; }

    /// <summary>How many times its e-mail was sent or tried.</summary>
    public int SendCount { get; set; }

    /// <summary>When the invitation ends (UTC).</summary>
    public DateTime ExpiresAtUtc { get; set; }
}
