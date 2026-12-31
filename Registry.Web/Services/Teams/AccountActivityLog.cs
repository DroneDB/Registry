using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Registry.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Teams;

/// <summary>What the log of an account records.</summary>
public static class ActivityActions
{
    public const string InvitationSent = "invitation.sent";
    public const string InvitationChanged = "invitation.changed";
    public const string InvitationResent = "invitation.resent";
    public const string InvitationCancelled = "invitation.cancelled";
    public const string InvitationAccepted = "invitation.accepted";
    public const string MemberAdded = "member.added";
    public const string MemberChanged = "member.changed";
    public const string MemberRemoved = "member.removed";
    public const string BrandChanged = "brand.changed";
    public const string SubdomainSet = "subdomain.set";
    public const string SubdomainRemoved = "subdomain.removed";
    public const string SiteStopped = "site.stopped";
    public const string SiteStarted = "site.started";
}

/// <summary>The values that go with a record.</summary>
/// <param name="OldValue">The value before, or null.</param>
/// <param name="NewValue">The value after, or null.</param>
/// <param name="EmailId">The e-mail that was sent: one e-mail for several organizations has one id in all its records.</param>
public sealed record ActivityDetails(string? OldValue, string? NewValue, string? EmailId);

/// <summary>
/// The log of the accounts. A record is added to the context and written by the next save of the caller, so it is in the
/// same transaction as the change it tells.
/// </summary>
public sealed class AccountActivityLog
{
    private readonly RegistryContext _context;
    private readonly TimeProvider _time;

    public AccountActivityLog(RegistryContext context, TimeProvider time)
    {
        _context = context;
        _time = time;
    }

    /// <summary>A level as a record writes it: its number.</summary>
    public static string Level(OrganizationPermissions permissions) =>
        ((int)permissions).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Adds a record to the log of <paramref name="ownerId"/>; nothing for an organization without an owner, which is
    /// nobody's account.
    /// </summary>
    /// <param name="ownerId">The owner of the account, or null.</param>
    /// <param name="organizationSlug">The organization, or null when there is none.</param>
    /// <param name="actorName">User name of who does it.</param>
    /// <param name="action">One of <see cref="ActivityActions"/>.</param>
    /// <param name="target">The person or object.</param>
    /// <param name="oldValue">The value before, or null.</param>
    /// <param name="newValue">The value after, or null.</param>
    /// <param name="emailId">The e-mail the record stands for, or null.</param>
    public void Add(string? ownerId, string? organizationSlug, string actorName, string action, string target,
        string? oldValue = null, string? newValue = null, string? emailId = null)
    {
        if (ownerId == null)
            return;

        _context.AccountActivities.Add(new AccountActivity
        {
            OwnerId = ownerId,
            AtUtc = _time.GetUtcNow().UtcDateTime,
            ActorName = actorName,
            Action = action,
            Target = target,
            OrganizationSlug = organizationSlug,
            Details = Json(new ActivityDetails(oldValue, newValue, emailId))
        });
    }

    /// <summary><see cref="Add(string?, string?, string, string, string, string?, string?, string?)"/> in an organization.</summary>
    public void Add(Organization organization, string actorName, string action, string target,
        string? oldValue = null, string? newValue = null, string? emailId = null) =>
        Add(organization.OwnerId, organization.Slug, actorName, action, target, oldValue, newValue, emailId);

    /// <summary>The records of the account of <paramref name="ownerId"/>, newest first.</summary>
    /// <param name="ownerId">The owner.</param>
    /// <param name="before">Only the records before this id, or null.</param>
    /// <param name="limit">The most records to return.</param>
    /// <param name="ct">Ends the read.</param>
    public Task<List<ActivityDto>> ListAsync(string ownerId, long? before, int limit, CancellationToken ct = default) =>
        PageAsync(_context.AccountActivities.Where(a => a.OwnerId == ownerId), before, limit, ct);

    /// <summary>
    /// The records of one organization: those of its present owner that are newer than the organization, so neither a
    /// former owner nor a deleted organization of the same slug shows.
    /// </summary>
    public Task<List<ActivityDto>> ListAsync(Organization organization, long? before, int limit,
        CancellationToken ct = default) =>
        PageAsync(_context.AccountActivities.Where(a => a.OwnerId == organization.OwnerId &&
                                                        a.OrganizationSlug == organization.Slug &&
                                                        a.AtUtc >= organization.CreationDate), before, limit, ct);

    /// <summary>
    /// The address of each invitation e-mail that the account of <paramref name="ownerId"/> sent since
    /// <paramref name="sinceUtc"/>: once for each e-mail, whatever the number of its organizations.
    /// </summary>
    public async Task<List<string>> EmailsSinceAsync(string ownerId, DateTime sinceUtc, CancellationToken ct = default)
    {
        var records = await EmailRecords(ownerId, sinceUtc)
            .Select(a => new { a.Target, a.Details })
            .ToListAsync(ct);

        return records
            .Select(r => (Address: r.Target, Id: Details(r.Details)?.EmailId))
            .Where(email => email.Id != null)
            .DistinctBy(email => email.Id, StringComparer.Ordinal)
            .Select(email => email.Address)
            .ToList();
    }

    /// <summary>
    /// Takes the e-mails <paramref name="emailIds"/>, which did not go out, from what <see cref="EmailsSinceAsync"/>
    /// tells: their records stay, without the e-mail. It runs to its end, as the records are stored already.
    /// </summary>
    public async Task UncountEmailsAsync(string ownerId, DateTime sinceUtc, IReadOnlySet<string> emailIds)
    {
        if (emailIds.Count == 0)
            return;

        foreach (var record in await EmailRecords(ownerId, sinceUtc).AsTracking().ToListAsync(CancellationToken.None))
            if (Details(record.Details) is { EmailId: { } id } details && emailIds.Contains(id))
                record.Details = Json(details with { EmailId = null });
        await _context.SaveChangesAsync(CancellationToken.None);
    }

    private IQueryable<AccountActivity> EmailRecords(string ownerId, DateTime sinceUtc) =>
        _context.AccountActivities.AsNoTracking()
            .Where(a => a.OwnerId == ownerId && a.AtUtc >= sinceUtc &&
                        (a.Action == ActivityActions.InvitationSent || a.Action == ActivityActions.InvitationResent));

    private static ActivityDetails? Details(string? json) =>
        json == null ? null : ApiJson.Deserialize<ActivityDetails>(json);

    private static string? Json(ActivityDetails details) =>
        details is { OldValue: null, NewValue: null, EmailId: null } ? null : ApiJson.Serialize(details);

    private static async Task<List<ActivityDto>> PageAsync(IQueryable<AccountActivity> records, long? before,
        int limit, CancellationToken ct)
    {
        var page = await records.AsNoTracking()
            .Where(a => before == null || a.Id < before)
            .OrderByDescending(a => a.Id)
            .Take(limit)
            .ToListAsync(ct);

        return page.Select(a =>
        {
            var details = Details(a.Details);
            return new ActivityDto(a.Id, DateTime.SpecifyKind(a.AtUtc, DateTimeKind.Utc), a.ActorName, a.Action,
                a.Target, a.OrganizationSlug, details?.OldValue, details?.NewValue);
        }).ToList();
    }
}
