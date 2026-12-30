using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Registry.Common;

namespace Registry.Web.Models.DTO;

/// <summary>The body of <c>POST /team/invitations</c>.</summary>
public sealed class SendInvitationsRequestDto
{
    /// <summary>The most addresses of one request.</summary>
    public const int MaxEmails = 20;

    /// <summary>The addresses to invite.</summary>
    [Required, MinLength(1), MaxLength(MaxEmails)]
    public string[]? Emails { get; set; }

    /// <summary>The organizations they are invited to, all of one owner, with the level in each.</summary>
    [Required, MinLength(1), MaxLength(200)]
    public InvitationTargetDto[]? Organizations { get; set; }
}

/// <summary>An organization of an invitation request.</summary>
public sealed class InvitationTargetDto
{
    /// <summary>Slug of the organization.</summary>
    [Required]
    public string? Slug { get; set; }

    /// <summary>The level.</summary>
    [Required]
    public OrganizationPermissions? Permissions { get; set; }
}

/// <summary>The body of <c>PUT /team/invitations/{id}</c>.</summary>
public sealed class InvitationLevelRequestDto
{
    /// <summary>The new level.</summary>
    [Required]
    public OrganizationPermissions? Permissions { get; set; }
}

/// <summary>What an invitation request did for one address and one organization.</summary>
/// <param name="Email">The address.</param>
/// <param name="Organization">Slug of the organization.</param>
/// <param name="Result"><c>invited</c>, <c>replaced</c> or <c>alreadyMember</c>.</param>
/// <param name="Sent">An e-mail with the link was sent.</param>
/// <param name="AcceptUrl">The link, only when the server sends no e-mail.</param>
public sealed record InvitationResultDto(string Email, string Organization, string Result, bool Sent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AcceptUrl);

/// <summary>The answer of <c>POST /team/invitations</c>.</summary>
/// <param name="Results">One for each address and organization.</param>
public sealed record InvitationResultsDto(IReadOnlyList<InvitationResultDto> Results);

/// <summary>The invitations of one organization: <c>GET /orgs/{org}/invitations</c>.</summary>
/// <param name="Limits">The places of the plan of the owner.</param>
/// <param name="Invitations">The invitations to the organization, open and ended.</param>
public sealed record OrganizationInvitationsDto(SeatLimitsDto Limits, IReadOnlyList<InvitationDto> Invitations);

/// <summary>The body of <c>POST /invitations/open</c>.</summary>
public class InvitationTokenRequestDto
{
    /// <summary>The token of the link.</summary>
    [Required, MaxLength(128)]
    public string? Token { get; set; }
}

/// <summary>
/// The body of <c>POST /invitations/accept</c>: who accepts is a new account (<see cref="NewPassword"/>), an account
/// that signs in (<see cref="Username"/> and <see cref="Password"/>) or the account of the session.
/// </summary>
public sealed class AcceptInvitationRequestDto : InvitationTokenRequestDto
{
    /// <summary>The password of the account to make for the invited address.</summary>
    public string? NewPassword { get; set; }

    /// <summary>The user name, or the address, of an existing account.</summary>
    public string? Username { get; set; }

    /// <summary>Its password.</summary>
    public string? Password { get; set; }

    /// <summary>The person accepts with an account whose address is not the invited one.</summary>
    public bool ConfirmAddress { get; set; }

    /// <summary>The person accepts that the public data and the share links of their organizations close.</summary>
    public bool ConfirmClose { get; set; }
}

/// <summary>An organization an invitation link offers.</summary>
/// <param name="Name">Name of the organization.</param>
/// <param name="Permissions">The level.</param>
public sealed record InvitedOrganizationDto(string Name, OrganizationPermissions Permissions);

/// <summary>What an invitation link offers: <c>POST /invitations/open</c>.</summary>
/// <param name="Email">The invited address.</param>
/// <param name="Customer">Who the person joins, by name: that of the brand when there is one.</param>
/// <param name="InvitedBy">User name of who invites.</param>
/// <param name="Organizations">The organizations and the level in each.</param>
/// <param name="Brand">The brand of the customer, or null when none is shown or the invitations have two owners.</param>
/// <param name="SignIn">Where the accounts come from: <c>website</c>, <c>local</c> or <c>directory</c>.</param>
public sealed record InvitationOpeningDto(string Email, string Customer, string InvitedBy,
    IReadOnlyList<InvitedOrganizationDto> Organizations, BrandDto? Brand, string SignIn);

/// <summary>The answer of an acceptance: the session, as a sign-in answers, and the organizations joined.</summary>
public sealed class AcceptInvitationResponse : AuthenticateResponse
{
    public AcceptInvitationResponse(AuthenticateResponse session, IReadOnlyList<string> organizations)
        : base(session.Username, session.Token, session.Expires)
    {
        Organizations = organizations;
    }

    /// <summary>Slugs of the organizations of the invitations.</summary>
    public IReadOnlyList<string> Organizations { get; }
}

/// <summary>Who belongs to an organization or is invited to one: <c>GET /users/memberships</c>.</summary>
/// <param name="Users">User names with a membership.</param>
/// <param name="Invited">Addresses with an open invitation.</param>
public sealed record MembershipsDto(IReadOnlyList<string> Users, IReadOnlyList<string> Invited);
