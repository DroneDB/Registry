using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Registry.Common;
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

    /// <summary>The most invitation e-mails of one account in <see cref="EmailWindow"/>: our sender must not be a way to spam.</summary>
    public const int MaxEmailsPerWindow = 100;

    /// <summary>
    /// The most invitation e-mails of one account to one address in <see cref="EmailWindow"/>: the first one and its
    /// repeats, also when they come from new invitations of the address.
    /// </summary>
    public const int MaxEmailsPerAddress = 1 + MaxResends;

    /// <summary>The time <see cref="MaxEmailsPerWindow"/> and <see cref="MaxEmailsPerAddress"/> count in.</summary>
    public static readonly TimeSpan EmailWindow = TimeSpan.FromHours(24);

    /// <summary>How long an invitation that ended stays listed before it is deleted.</summary>
    public static readonly TimeSpan KeptAfterEnd = TimeSpan.FromDays(30);

    // 190 bits from the cryptographic generator; letters and digits, so it needs no escaping in an address
    private const int TokenLength = 32;

    /// <summary>The state of an invitation that can be accepted.</summary>
    public const string Open = "open";

    /// <summary>The state of an invitation whose time is over.</summary>
    public const string Ended = "ended";

    /// <summary>A new token for a link. It is not stored: <see cref="TokenHash"/> is.</summary>
    public static string NewToken() => CommonUtils.RandomString(TokenLength);

    /// <summary>
    /// What the database keeps of a token. The token is random and long, so a plain SHA-256 is enough, and the row is
    /// found by it: how long the search takes tells nothing about a token.
    /// </summary>
    public static string TokenHash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Who a person joins, by the names of the organizations of one link.</summary>
    public static string CustomerName(IReadOnlyList<string> organizations) => organizations.Count switch
    {
        1 => organizations[0],
        2 => $"{organizations[0]} and {organizations[1]}",
        _ => $"{organizations[0]} and {organizations.Count - 1} other organizations"
    };

    /// <summary>What a level lets the invited person do, in the words the Hub uses.</summary>
    public static string LevelWords(OrganizationPermissions permissions) => permissions switch
    {
        OrganizationPermissions.ReadOnly => "View and download",
        OrganizationPermissions.ReadWrite => "View, upload and edit",
        OrganizationPermissions.ReadWriteDelete => "View, edit and delete files",
        _ => "Manage datasets and people"
    };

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
    /// <param name="acceptUrl">Its link, for the answer that made it on a server that sends no e-mail.</param>
    public static InvitationDto ToDto(OrganizationInvitation invitation, string organizationName, DateTime nowUtc,
        string? acceptUrl = null) =>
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
            CanSendAgainAt = CanSendAgainAt(invitation),
            AcceptUrl = acceptUrl
        };

    // The database keeps no kind; the API says that its times are UTC
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
