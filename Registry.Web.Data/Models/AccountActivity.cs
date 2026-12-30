using System;

namespace Registry.Web.Data.Models;

/// <summary>
/// A record of the log of an account: who did what, when. It names users and organizations by value, with no foreign
/// key, so it stays as written when they are deleted.
/// </summary>
public class AccountActivity
{
    /// <summary>The longest <see cref="ActorName"/> and <see cref="Target"/>: the facet of a user name or an address.</summary>
    public const int NameMaxLength = 256;

    /// <summary>The longest <see cref="Action"/>.</summary>
    public const int ActionMaxLength = 32;

    /// <summary>Id of the record (primary key); it grows with time.</summary>
    public long Id { get; set; }

    /// <summary>Id of the owner of the account the record belongs to.</summary>
    public string OwnerId { get; set; } = null!;

    /// <summary>When it happened (UTC).</summary>
    public DateTime AtUtc { get; set; }

    /// <summary>User name of who did it.</summary>
    public string ActorName { get; set; } = null!;

    /// <summary>What was done, for example <c>member.added</c>.</summary>
    public string Action { get; set; } = null!;

    /// <summary>The person or object it was done to.</summary>
    public string Target { get; set; } = null!;

    /// <summary>Slug of the organization it was done in, or null.</summary>
    public string? OrganizationSlug { get; set; }

    /// <summary>The values that go with the action, as JSON, or null.</summary>
    public string? Details { get; set; }
}
