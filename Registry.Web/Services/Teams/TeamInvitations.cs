using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Models.Email;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Teams;

/// <summary>
/// The invitations as the people who manage members see and write them (<see cref="InvitationRights"/>). Rows are written with the lock of the owner held; e-mails go out after it,
/// so that a slow mail server holds nobody else.
/// </summary>
public sealed class TeamInvitations
{
    /// <summary>The address got an invitation.</summary>
    public const string Invited = "invited";

    /// <summary>The address had an invitation, which the new one replaced.</summary>
    public const string Replaced = "replaced";

    /// <summary>The address belongs to a member, who is not changed.</summary>
    public const string AlreadyMember = "alreadyMember";

    private readonly InvitationRights _rights;
    private readonly RegistryContext _context;
    private readonly TeamSeats _seats;
    private readonly AccountActivityLog _activity;
    private readonly InvitationMailer _mailer;
    private readonly TimeProvider _time;
    private readonly ILogger<TeamInvitations> _logger;

    public TeamInvitations(InvitationRights rights, RegistryContext context, TeamSeats seats,
        AccountActivityLog activity, InvitationMailer mailer, TimeProvider time, ILogger<TeamInvitations> logger)
    {
        _rights = rights;
        _context = context;
        _seats = seats;
        _activity = activity;
        _mailer = mailer;
        _time = time;
        _logger = logger;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>The invitations to one organization and the places of the plan of its owner.</summary>
    public async Task<OrganizationInvitationsDto> ListAsync(string orgSlug, CancellationToken ct = default)
    {
        var (organization, ownerId) = await _rights.RequireTeamAsync(orgSlug, ct);
        var roster = await _seats.ReadAsync(ownerId, ct);

        var invitations = roster.Invitations
            .Where(i => i.OrganizationSlug == organization.Slug)
            .OrderBy(i => i.Email, StringComparer.Ordinal)
            .Select(i => InvitationRules.ToDto(i, organization.Name, roster.ReadAtUtc))
            .ToList();

        return new OrganizationInvitationsDto(roster.Limits, invitations);
    }

    /// <summary>
    /// Invites each address to each organization: one e-mail with one link for each address. An address that is invited
    /// already gets the new level and link in place of the old ones; an address of a member stays as it is.
    /// </summary>
    public async Task<InvitationResultsDto> SendAsync(SendInvitationsRequestDto request,
        CancellationToken ct = default)
    {
        var sender = await _rights.ActorAsync();
        var emails = Addresses(request.Emails!);
        // The validation of the request does not look at an element that is null
        if (request.Organizations!.Any(t => t?.Slug == null || t.Permissions == null))
            throw new InvalidFieldException("organizations", "Name an organization and a level");
        foreach (var target in request.Organizations!)
            EnsureLevel(target.Permissions!.Value);
        var targets = await _rights.TargetsAsync(request.Organizations!, ct);
        var ownerId = targets[0].Organization.OwnerId!;

        var results = new List<(string Email, Organization Organization, string Result)>();
        var letters = new List<InvitationLetter>();

        using (await _seats.LockAsync(ownerId, ct))
        {
            var roster = await _seats.ReadAsync(ownerId, ct);
            var planned = Plan(emails, targets, roster, results);
            await _seats.EnsureRoomAsync(ownerId,
                planned.Select(p => new Seat(null, p.Email, p.Organization.Slug, p.Permissions)).ToList(), ct);

            var addresses = planned.Select(p => p.Email).Distinct().ToList();
            await EnsureEmailsLeftAsync(ownerId, addresses, ct);

            var slugs = targets.Select(t => t.Organization.Slug).ToList();
            var existing = await _context.OrganizationInvitations
                .Where(i => slugs.Contains(i.OrganizationSlug) && addresses.Contains(i.Email))
                .ToListAsync(ct);
            var now = Now;

            foreach (var address in planned.GroupBy(p => p.Email))
            {
                var token = InvitationRules.NewToken();
                var emailId = NewEmailId();
                foreach (var (email, organization, permissions) in address)
                {
                    var row = existing.FirstOrDefault(i =>
                        i.OrganizationSlug == organization.Slug && i.Email == email);
                    if (row == null)
                    {
                        row = new OrganizationInvitation
                        {
                            Id = Guid.NewGuid(), OrganizationSlug = organization.Slug, Email = email
                        };
                        _context.OrganizationInvitations.Add(row);
                    }

                    row.Permissions = permissions;
                    row.TokenHash = InvitationRules.TokenHash(token);
                    row.InvitedBy = sender;
                    row.CreatedAtUtc = now;
                    row.SentAtUtc = SendingAt(now);
                    row.SendCount = 1;
                    row.ExpiresAtUtc = now + InvitationRules.Lifetime;
                    _activity.Add(organization, sender, ActivityActions.InvitationSent, email,
                        newValue: AccountActivityLog.Level(permissions), emailId: emailId);
                    _logger.LogInformation("Invitation {InvitationId} to organization {OrgSlug} made by {UserName}",
                        row.Id, organization.Slug, sender);
                }

                letters.Add(new InvitationLetter(address.Key, token, sender,
                    address.Select(p => new InvitedOrganizationDto(p.Organization.Name, p.Permissions)).ToList(),
                    now + InvitationRules.Lifetime, emailId));
            }

            await _context.SaveChangesAsync(ct);
        }

        var sent = await DeliverAsync(ownerId, letters);
        var acceptUrl = _mailer.SendsEmail ? null : await _mailer.AcceptUrlsAsync(ownerId, ct);

        return new InvitationResultsDto(results.Select(r =>
        {
            var index = r.Result == AlreadyMember ? -1 : letters.FindIndex(l => l.Email == r.Email);
            return new InvitationResultDto(r.Email, r.Organization.Slug, r.Result, index >= 0 && sent[index],
                index >= 0 ? acceptUrl?.Invoke(letters[index].Token) : null);
        }).ToList());
    }

    /// <summary>Changes the level of an invitation; its link stays.</summary>
    public async Task<InvitationDto> ChangeLevelAsync(Guid id, OrganizationPermissions permissions,
        CancellationToken ct = default)
    {
        EnsureLevel(permissions);
        var (organization, ownerId) = await RequireManagedAsync(id, ct);
        var actor = await _rights.ActorAsync();

        using var seats = await _seats.LockAsync(ownerId, ct);
        var row = await RequireRowAsync(id, ct);
        var old = row.Permissions;
        if (old != permissions)
        {
            // An ended invitation takes no place until it is sent again
            if (InvitationRules.IsOpen(row, Now))
                await _seats.EnsureRoomAsync(ownerId,
                    [new Seat(null, row.Email, row.OrganizationSlug, permissions)], ct);

            row.Permissions = permissions;
            _activity.Add(organization, actor, ActivityActions.InvitationChanged, row.Email,
                AccountActivityLog.Level(old), AccountActivityLog.Level(permissions));
            await _context.SaveChangesAsync(ct);
            _logger.LogInformation("Invitation {InvitationId} changed by {UserName}", row.Id, actor);
        }

        return InvitationRules.ToDto(row, organization.Name, Now);
    }

    /// <summary>
    /// Sends one invitation again, with a new link: the old one stops for this invitation only, and its time starts
    /// again.
    /// </summary>
    public async Task<InvitationDto> SendAgainAsync(Guid id, CancellationToken ct = default)
    {
        var (organization, ownerId) = await RequireManagedAsync(id, ct);
        var actor = await _rights.ActorAsync();
        InvitationLetter letter;

        using (await _seats.LockAsync(ownerId, ct))
        {
            var row = await RequireRowAsync(id, ct);
            var now = Now;
            EnsureMaySendAgain(row, ownerId, now);
            await _seats.EnsureRoomAsync(ownerId, [InvitationRules.SeatOf(row)], ct);
            await EnsureEmailsLeftAsync(ownerId, [row.Email], ct);

            var token = InvitationRules.NewToken();
            var emailId = NewEmailId();
            row.TokenHash = InvitationRules.TokenHash(token);
            row.SentAtUtc = SendingAt(now);
            row.SendCount++;
            row.ExpiresAtUtc = now + InvitationRules.Lifetime;
            _activity.Add(organization, actor, ActivityActions.InvitationResent, row.Email,
                newValue: AccountActivityLog.Level(row.Permissions), emailId: emailId);
            await _context.SaveChangesAsync(ct);
            _logger.LogInformation("Invitation {InvitationId} sent again by {UserName}", row.Id, actor);

            letter = new InvitationLetter(row.Email, token, row.InvitedBy,
                [new InvitedOrganizationDto(organization.Name, row.Permissions)], row.ExpiresAtUtc, emailId);
        }

        await DeliverAsync(ownerId, [letter]);

        var stored = await _context.OrganizationInvitations.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, ct)
                     ?? throw NotFound();
        return InvitationRules.ToDto(stored, organization.Name, Now,
            _mailer.SendsEmail ? null : (await _mailer.AcceptUrlsAsync(ownerId, ct))(letter.Token));
    }

    /// <summary>Cancels an invitation; nothing when it is gone.</summary>
    public async Task CancelAsync(Guid id, CancellationToken ct = default)
    {
        var invitation = await _context.OrganizationInvitations.AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == id, ct);
        if (invitation == null)
            return;

        var organization = await _rights.RequireManagerAsync(invitation.OrganizationSlug, ct);
        var actor = await _rights.ActorAsync();

        using var seats = await _seats.LockAsync(organization.OwnerId, ct);
        var row = await _context.OrganizationInvitations.FirstOrDefaultAsync(i => i.Id == id, ct);
        if (row == null)
            return;

        _context.OrganizationInvitations.Remove(row);
        _activity.Add(organization, actor, ActivityActions.InvitationCancelled, row.Email,
            AccountActivityLog.Level(row.Permissions));
        await _context.SaveChangesAsync(ct);
        _logger.LogInformation("Invitation {InvitationId} cancelled by {UserName}", row.Id, actor);
    }

    // A row whose e-mail is about to go out counts as sent from now, so that a request that comes while the mail server
    // is at work waits as after any e-mail; where no e-mail goes out nothing is ever sent
    private DateTime? SendingAt(DateTime now) => _mailer.SendsEmail ? now : null;

    // The e-mails of rows that are stored. A row whose e-mail did not go out says so, if it still has that link, and the
    // e-mail does not count for the limits
    private async Task<bool[]> DeliverAsync(string ownerId, List<InvitationLetter> letters)
    {
        var sent = new bool[letters.Count];
        try
        {
            sent = await _mailer.SendAsync(letters, ownerId);
        }
        finally
        {
            var failed = letters.Where((_, i) => !sent[i]).ToList();
            if (failed.Count > 0)
            {
                var hashes = failed.Select(l => InvitationRules.TokenHash(l.Token)).ToList();
                await _context.OrganizationInvitations
                    .Where(x => hashes.Contains(x.TokenHash))
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.SentAtUtc, (DateTime?)null),
                        CancellationToken.None);
                await _activity.UncountEmailsAsync(ownerId, Now - InvitationRules.EmailWindow,
                    failed.Select(l => l.EmailId).OfType<string>().ToHashSet(StringComparer.Ordinal));
            }
        }

        return sent;
    }

    // One result for each address and organization, in the order of the request; what is left is to be written
    private static List<(string Email, Organization Organization, OrganizationPermissions Permissions)> Plan(
        List<string> emails,
        List<(Organization Organization, OrganizationPermissions Permissions)> targets, TeamRoster roster,
        List<(string, Organization, string)> results)
    {
        var owner = targets[0].Organization.OwnerId!;
        var planned = new List<(string, Organization, OrganizationPermissions)>();

        foreach (var email in emails)
        foreach (var (organization, permissions) in targets)
        {
            var isMember = HasAddress(owner) || roster.Members.Any(m =>
                m.OrganizationSlug == organization.Slug && HasAddress(m.UserId));
            if (isMember)
            {
                results.Add((email, organization, AlreadyMember));
                continue;
            }

            var invited = roster.Invitations.Any(i => i.OrganizationSlug == organization.Slug && i.Email == email);
            results.Add((email, organization, invited ? Replaced : Invited));
            planned.Add((email, organization, permissions));

            bool HasAddress(string userId) =>
                roster.Users.TryGetValue(userId, out var user) &&
                string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase);
        }

        return planned;
    }

    private static List<string> Addresses(string[] emails)
    {
        var refused = new Dictionary<string, string[]>();
        for (var i = 0; i < emails.Length; i++)
        {
            var email = emails[i]?.Trim();
            if (email == null || email.Length > OrganizationInvitation.EmailMaxLength || !EmailAddress.IsValid(email))
                refused[$"emails[{i}]"] = ["Not an e-mail address"];
        }

        if (refused.Count > 0)
            throw new BadRequestException("Some addresses are not valid") { FieldErrors = refused };

        return emails.Select(InvitationRules.NormalizeEmail).Distinct(StringComparer.Ordinal).ToList();
    }

    private static void EnsureLevel(OrganizationPermissions permissions)
    {
        if (!Enum.IsDefined(permissions))
            throw new InvalidFieldException("permissions", "Not a level");
    }

    private async Task<(Organization Organization, string OwnerId)> RequireManagedAsync(Guid id, CancellationToken ct)
    {
        var invitation = await _context.OrganizationInvitations.AsNoTracking()
                             .FirstOrDefaultAsync(i => i.Id == id, ct)
                         ?? throw NotFound();
        return await _rights.RequireTeamAsync(invitation.OrganizationSlug, ct);
    }

    // As stored now, with the lock of the owner held
    private async Task<OrganizationInvitation> RequireRowAsync(Guid id, CancellationToken ct) =>
        await _context.OrganizationInvitations.FirstOrDefaultAsync(i => i.Id == id, ct) ?? throw NotFound();

    private void EnsureMaySendAgain(OrganizationInvitation row, string ownerId, DateTime now)
    {
        var from = InvitationRules.CanSendAgainAt(row);
        if (from <= now)
            return;

        _logger.LogWarning("Invitation {InvitationId} of account {OwnerId} may not be sent again yet", row.Id, ownerId);
        throw from == null
            ? new TooManyRequestsException(
                "This invitation cannot be sent again: cancel it and invite the address again. One address gets at " +
                $"most {InvitationRules.MaxEmailsPerAddress} e-mails in 24 hours",
                (int)InvitationRules.EmailWindow.TotalSeconds)
            : new TooManyRequestsException("This invitation was just sent: wait some minutes before you send it again",
                Math.Max(1, (int)Math.Ceiling((from.Value - now).TotalSeconds)));
    }

    // One more e-mail to each address. Counted only where e-mails go out: the limits protect the sender, and the people
    // it writes to
    private async Task EnsureEmailsLeftAsync(string ownerId, List<string> addresses, CancellationToken ct)
    {
        if (!_mailer.SendsEmail || addresses.Count == 0)
            return;

        var sent = await _activity.EmailsSinceAsync(ownerId, Now - InvitationRules.EmailWindow, ct);

        // From the log and not from the invitations: a cancelled or replaced one leaves no row to count
        var counts = sent.CountBy(address => address, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal);
        var full = addresses.Where(a => counts.GetValueOrDefault(a) >= InvitationRules.MaxEmailsPerAddress).ToList();
        if (full.Count > 0)
        {
            _logger.LogWarning("Account {OwnerId} reached the limit of {Limit} invitation e-mails to one address in 24 hours",
                ownerId, InvitationRules.MaxEmailsPerAddress);
            throw new TooManyRequestsException(
                $"One address gets at most {InvitationRules.MaxEmailsPerAddress} invitation e-mails in 24 hours. " +
                $"Try later for {string.Join(", ", full)}", 3600);
        }

        if (sent.Count + addresses.Count <= InvitationRules.MaxEmailsPerWindow)
            return;

        _logger.LogWarning("Account {OwnerId} reached the limit of {Limit} invitation e-mails in 24 hours", ownerId,
            InvitationRules.MaxEmailsPerWindow);
        throw new TooManyRequestsException(
            $"An account sends at most {InvitationRules.MaxEmailsPerWindow} invitation e-mails in 24 hours: try later",
            3600);
    }

    // One id for the records of one e-mail; none where no e-mail goes out
    private string? NewEmailId() => _mailer.SendsEmail ? Guid.NewGuid().ToString("N") : null;

    private static NotFoundException NotFound() => new("There is no such invitation");
}
