using System;
using Registry.Web.Data.Models;
using Registry.Web.Models.DTO;

namespace Registry.Web.Services.Teams;

/// <summary>The rules of an invitation that everything that reads or sends one shares.</summary>
public static class InvitationRules
{
    /// <summary>How long after its e-mail an invitation ends.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    /// <summary>The time between two e-mails of one invitation.</summary>
    public static readonly TimeSpan ResendWait = TimeSpan.FromMinutes(5);

    /// <summary>How many times one invitation is sent again.</summary>
    public const int MaxResends = 5;

    /// <summary>The state of an invitation that can be accepted.</summary>
    public const string Open = "open";

    /// <summary>The state of an invitation whose time is over.</summary>
    public const string Ended = "ended";

    /// <summary>The form an address is stored and compared in.</summary>
    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

    /// <summary>Whether the invitation can be accepted at <paramref name="nowUtc"/>; it takes a place only then.</summary>
    public static bool IsOpen(OrganizationInvitation invitation, DateTime nowUtc) => invitation.ExpiresAtUtc > nowUtc;

    /// <summary>The place an open invitation takes.</summary>
    public static Seat SeatOf(OrganizationInvitation invitation) =>
        new(null, invitation.Email, invitation.OrganizationSlug, invitation.Permissions);

    /// <summary>
    /// From when the invitation may be sent again: at once when it was not sent, else <see cref="ResendWait"/> after the
    /// last e-mail; null after <see cref="MaxResends"/> times. <see cref="OrganizationInvitation.SendCount"/> counts the
    /// first e-mail too.
    /// </summary>
    public static DateTime? CanSendAgainAt(OrganizationInvitation invitation) =>
        invitation.SendCount > MaxResends
            ? null
            : Utc(invitation.SentAtUtc?.Add(ResendWait) ?? invitation.CreatedAtUtc);

    /// <summary>The invitation as the API tells it.</summary>
    /// <param name="invitation">The invitation.</param>
    /// <param name="organizationName">Name of its organization.</param>
    /// <param name="nowUtc">The moment its state is told for.</param>
    public static InvitationDto ToDto(OrganizationInvitation invitation, string organizationName, DateTime nowUtc) =>
        new()
        {
            Id = invitation.Id,
            Email = invitation.Email,
            Organization = new OrganizationRefDto(invitation.OrganizationSlug, organizationName),
            Permissions = invitation.Permissions,
            InvitedBy = invitation.InvitedBy,
            CreatedAt = Utc(invitation.CreatedAtUtc),
            SentAt = invitation.SentAtUtc is { } sent ? Utc(sent) : null,
            ExpiresAt = Utc(invitation.ExpiresAtUtc),
            State = IsOpen(invitation, nowUtc) ? Open : Ended,
            SendCount = invitation.SendCount,
            CanSendAgainAt = CanSendAgainAt(invitation)
        };

    // The database keeps no kind; the API says that its times are UTC
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
