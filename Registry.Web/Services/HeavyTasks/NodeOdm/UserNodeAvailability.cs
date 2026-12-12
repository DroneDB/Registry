using Microsoft.Extensions.Options;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.Adapters;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>
/// Whether the nodes users add are on for an organization: <see cref="ProcessingPlatformSettings.AllowUserNodes"/> and the
/// organization allow-list (<see cref="ProcessingPlatformSettings.AllowedOrgs"/>, the rule of
/// <see cref="GatingAllowLists"/>). It needs no user, so the host that runs a task answers it too; the roles of the user
/// (<see cref="ProcessingPlatformSettings.AllowedRoles"/>) are checked where there is one, by <c>UserNodeAccess</c>.
/// </summary>
public sealed class UserNodeAvailability
{
    private readonly ProcessingPlatformSettings _settings;

    /// <summary>Initializes the rule over the processing platform settings.</summary>
    public UserNodeAvailability(IOptions<ProcessingPlatformSettings> settings) => _settings = settings.Value;

    /// <summary>Whether the feature is switched on at all.</summary>
    public bool Enabled => _settings.AllowUserNodes;

    /// <summary>
    /// Whether the nodes users add are on in <paramref name="orgSlug"/>; with no organization (null), whether they are on for
    /// the instance, which the organization list does not narrow.
    /// </summary>
    public bool EnabledFor(string? orgSlug) =>
        _settings.AllowUserNodes && GatingAllowLists.OrgAllowed(_settings.AllowedOrgs, orgSlug);
}
