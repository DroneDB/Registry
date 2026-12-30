using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Registry.Common;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Organizations;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Teams;

/// <summary>
/// Who writes invitations: whoever may manage the members of each organization they are for, while the organization has
/// an owner and the owner a team.
/// </summary>
public sealed class InvitationRights
{
    private const string NoTeamMessage = "The plan of the owner of this organization has no team";

    private readonly IAuthManager _authManager;
    private readonly IUserAuthSnapshotProvider _accounts;
    private readonly OrganizationRights _rights;

    public InvitationRights(IAuthManager authManager, IUserAuthSnapshotProvider accounts, OrganizationRights rights)
    {
        _authManager = authManager;
        _accounts = accounts;
        _rights = rights;
    }

    /// <summary>User name of the signed-in user, who the log and an invitation name.</summary>
    public async Task<string> ActorAsync() => (await _authManager.GetRequiredCurrentUser()).RequiredUserName();

    /// <summary>The organization, whose members the signed-in user may manage.</summary>
    public Task<Organization> RequireManagerAsync(string orgSlug, CancellationToken ct = default) =>
        _rights.RequireAdministratorAsync(orgSlug, ct);

    /// <summary>
    /// <see cref="RequireManagerAsync"/> of an organization that can have invitations: it has an owner, who has a team.
    /// </summary>
    public async Task<(Organization Organization, string OwnerId)> RequireTeamAsync(string orgSlug,
        CancellationToken ct = default)
    {
        var organization = await RequireManagerAsync(orgSlug, ct);
        return (organization, await RequireTeamOwnerAsync(organization));
    }

    /// <summary>The organizations of one request: each managed by the caller, all of one owner, who has a team.</summary>
    public async Task<List<(Organization Organization, OrganizationPermissions Permissions)>> TargetsAsync(
        IReadOnlyList<InvitationTargetDto> requested, CancellationToken ct = default)
    {
        var targets = new List<(Organization Organization, OrganizationPermissions Permissions)>();
        foreach (var target in requested)
        {
            var organization = await RequireManagerAsync(target.Slug!, ct);
            if (targets.Any(t => t.Organization.Slug == organization.Slug))
                throw new InvalidFieldException("organizations", "An organization is named twice");
            targets.Add((organization, target.Permissions!.Value));
        }

        if (targets.Any(t => t.Organization.OwnerId == null))
            throw NoOwner();
        if (targets.Select(t => t.Organization.OwnerId).Distinct().Count() > 1)
            throw InvitationRefusals.DifferentOwners();

        await RequireTeamOwnerAsync(targets[0].Organization);
        return targets;
    }

    private async Task<string> RequireTeamOwnerAsync(Organization organization)
    {
        var ownerId = organization.OwnerId ?? throw NoOwner();
        if (!(await _accounts.GetAsync(ownerId)).HasTeam)
            throw await _authManager.RefusalAsync(NoTeamMessage);
        return ownerId;
    }

    private static BadRequestException NoOwner() =>
        new("An organization without an owner has no invitations", noRetry: true);
}
