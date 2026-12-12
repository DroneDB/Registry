using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Processing;

/// <summary>
/// Whether the nodes users add are on for the current user, on the web host: the switch and the organization allow-list
/// (<see cref="UserNodeAvailability"/>) and the roles of the user (<see cref="ProcessingPlatformSettings.AllowedRoles"/>),
/// by the one rule every gate shares (<see cref="GatingAllowLists"/>). The routes of the nodes, the features feed and the
/// submit of a task ask it; the server enforces it, whatever the client shows.
/// </summary>
public sealed class UserNodeAccess
{
    /// <summary>The refusal of a route while the nodes users add are off for the user or the organization.</summary>
    public const string DisabledMessage = "Processing nodes added by users are not available.";

    private readonly UserNodeAvailability _availability;
    private readonly ProcessingPlatformSettings _settings;
    private readonly IAuthManager _authManager;

    /// <summary>Initializes the gate.</summary>
    public UserNodeAccess(UserNodeAvailability availability, IOptions<ProcessingPlatformSettings> settings,
        IAuthManager authManager)
    {
        _availability = availability;
        _settings = settings.Value;
        _authManager = authManager;
    }

    /// <summary>Whether the roles of the current user allow the nodes users add (every role does when none is listed).</summary>
    public Task<bool> RolesAllowedAsync() =>
        GatingAllowLists.RolesAllowedAsync(_settings.AllowedRoles, _authManager);

    /// <summary>
    /// Whether the nodes users add are on for the current user in <paramref name="orgSlug"/>; with no organization (null), the
    /// part that does not depend on one: the switch and the roles.
    /// </summary>
    public async Task<bool> EnabledAsync(string? orgSlug) =>
        _availability.EnabledFor(orgSlug) && await RolesAllowedAsync();

    /// <summary>The id of the current user, or null for an anonymous caller.</summary>
    public Task<string?> CurrentUserIdAsync() => _authManager.GetCurrentUserId();

    /// <summary>The refusal (403) of a route of the nodes users add when <see cref="EnabledAsync"/> is false.</summary>
    /// <exception cref="ForbiddenException">The nodes users add are off for the user or the organization.</exception>
    public async Task EnsureEnabledAsync(string? orgSlug)
    {
        if (!await EnabledAsync(orgSlug))
            throw new ForbiddenException(DisabledMessage, noRetry: true);
    }
}
