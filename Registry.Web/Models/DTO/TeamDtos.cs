using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Registry.Common;

namespace Registry.Web.Models.DTO;

/// <summary>The places of the plan of an owner account and how many of them are taken.</summary>
/// <param name="MaxEditors">Editors the account may have, the owner included; null for no limit.</param>
/// <param name="MaxViewers">Viewers the account may have; null for no limit.</param>
/// <param name="Editors">Editors now, the owner included.</param>
/// <param name="Viewers">Viewers now.</param>
public sealed record SeatLimitsDto(int? MaxEditors, int? MaxViewers, int Editors, int Viewers);

/// <summary>An organization by name.</summary>
/// <param name="Slug">Its slug.</param>
/// <param name="Name">Its name.</param>
public sealed record OrganizationRefDto(string Slug, string Name);

/// <summary>The level of a person in one organization.</summary>
/// <param name="Slug">Slug of the organization.</param>
/// <param name="Name">Name of the organization.</param>
/// <param name="Permissions">The level.</param>
public sealed record PersonOrganizationDto(string Slug, string Name, OrganizationPermissions Permissions);

/// <summary>A user who works with an owner account.</summary>
/// <param name="UserName">The user name.</param>
/// <param name="Email">The e-mail address, or null.</param>
/// <param name="IsOwner">The person is the owner of the account.</param>
/// <param name="IsEditor">The person counts as an editor.</param>
/// <param name="Organizations">The organizations of the owner the person is a member of, with the level; none for the owner.</param>
public sealed record TeamPersonDto(string UserName, string? Email, bool IsOwner, bool IsEditor,
    IReadOnlyList<PersonOrganizationDto> Organizations);

/// <summary>An invitation that is neither accepted nor cancelled.</summary>
public sealed class InvitationDto
{
    /// <summary>Id of the invitation.</summary>
    public required Guid Id { get; init; }

    /// <summary>The invited address.</summary>
    public required string Email { get; init; }

    /// <summary>The organization the invitation is for.</summary>
    public required OrganizationRefDto Organization { get; init; }

    /// <summary>The level the invitation gives.</summary>
    public required OrganizationPermissions Permissions { get; init; }

    /// <summary>User name of who sent it.</summary>
    public required string InvitedBy { get; init; }

    /// <summary>When it was made (UTC).</summary>
    public required DateTime CreatedAt { get; init; }

    /// <summary>When its e-mail was last sent (UTC), or null: not sent.</summary>
    public required DateTime? SentAt { get; init; }

    /// <summary>When it ends (UTC).</summary>
    public required DateTime ExpiresAt { get; init; }

    /// <summary><c>open</c> or <c>ended</c>.</summary>
    public required string State { get; init; }

    /// <summary>How many times its e-mail was sent or tried.</summary>
    public required int SendCount { get; init; }

    /// <summary>From when it may be sent again (UTC); null: not any more.</summary>
    public required DateTime? CanSendAgainAt { get; init; }

    /// <summary>The link, only in the answer that made it on a server that sends no e-mail.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AcceptUrl { get; init; }
}

/// <summary>The people of an owner account: <c>GET /team/people</c>.</summary>
/// <param name="Limits">The places of the plan.</param>
/// <param name="People">The owner and the members of the organizations of the owner, each once.</param>
/// <param name="Invitations">The invitations to those organizations, open and ended.</param>
/// <param name="Organizations">Every organization of the owner.</param>
public sealed record TeamDto(SeatLimitsDto Limits, IReadOnlyList<TeamPersonDto> People,
    IReadOnlyList<InvitationDto> Invitations, IReadOnlyList<OrganizationRefDto> Organizations);

/// <summary>A record of the log of an account.</summary>
/// <param name="Id">Id of the record; the records before it are asked with <c>before</c>.</param>
/// <param name="At">When it happened (UTC).</param>
/// <param name="Actor">User name of who did it.</param>
/// <param name="Action">What was done, for example <c>member.added</c>.</param>
/// <param name="Target">The person or object it was done to.</param>
/// <param name="Organization">Slug of the organization, or null.</param>
/// <param name="OldValue">The value before, or null; a level is its number.</param>
/// <param name="NewValue">The value after, or null.</param>
public sealed record ActivityDto(long Id, DateTime At, string Actor, string Action, string Target, string? Organization,
    string? OldValue, string? NewValue);
