using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Registry.Ports;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// Scoped <see cref="IDatasetAccessResolver"/>: lookups through <see cref="IDatasetResolver"/>, decisions through
/// <see cref="IAuthManager"/>, indexes through <see cref="IDdbManager"/>. The only place that turns a
/// refused access check into an exception: the end of the session (<see cref="SessionEndedException"/>) for a deactivated
/// account, else a <see cref="ForbiddenException"/> with the message of the rule. A refusal of a row of the permission
/// matrix is logged at Information with the user, the organization, the dataset (when there is one) and the access the
/// row needs.
/// </summary>
public sealed class DatasetAccessResolver : IDatasetAccessResolver
{
    private readonly IDatasetResolver _datasets;
    private readonly IAuthManager _authManager;
    private readonly IDdbManager _ddbManager;
    private readonly DatasetPathPolicy _paths;
    private readonly ILogger<DatasetAccessResolver> _logger;

    // Datasets granted in this scope, by (organization, dataset, capability): authorize once per request
    private readonly ConcurrentDictionary<(string OrgSlug, string DsSlug, Capability Capability), Dataset> _grants = new();

    public DatasetAccessResolver(IDatasetResolver datasets, IAuthManager authManager, IDdbManager ddbManager,
        DatasetPathPolicy paths, ILogger<DatasetAccessResolver>? logger = null)
    {
        _datasets = datasets;
        _authManager = authManager;
        _ddbManager = ddbManager;
        _paths = paths;
        _logger = logger ?? NullLogger<DatasetAccessResolver>.Instance;
    }

    public Task<DatasetAccess> ResolveAsync(string orgSlug, string dsSlug, AccessType access,
        string? path = null, CancellationToken ct = default) =>
        ResolveAsync(orgSlug, dsSlug, CapabilityOf(access), action: null, path, ct);

    public Task<DatasetAccess> ResolveAsync(string orgSlug, string dsSlug, PermissionAction action,
        string? path = null, CancellationToken ct = default) =>
        ResolveAsync(orgSlug, dsSlug, RequireScope(action, PermissionScope.Dataset).Capability, action, path, ct);

    private async Task<DatasetAccess> ResolveAsync(string orgSlug, string dsSlug, Capability capability,
        PermissionAction? action, string? path, CancellationToken ct)
    {
        var dataset = await AuthorizeAsync(orgSlug, dsSlug, capability, action, ct);

        if (path == null)
            return new DatasetAccess(dataset, () => _ddbManager.Get(orgSlug, dataset.InternalRef));

        var normalized = _paths.NormalizeRequestPath(path);
        var ddb = _ddbManager.Get(orgSlug, dataset.InternalRef);
        return new DatasetAccess(dataset, () => ddb, normalized, ddb.GetEntry(normalized));
    }

    public Task EnsureAccessAsync(Dataset dataset, AccessType access) =>
        EnsureAccessAsync(dataset, CapabilityOf(access), action: null);

    public Task EnsureAccessAsync(Dataset dataset, PermissionAction action) =>
        EnsureAccessAsync(dataset, RequireScope(action, PermissionScope.Dataset).Capability, action);

    private async Task EnsureAccessAsync(Dataset dataset, Capability capability, PermissionAction? action)
    {
        // A dataset has no rule that depends on more than the capability: it is all the check needs
        var access = AccessTypeOf(capability);
        if (await _authManager.RequestAccess(dataset, access))
            return;

        if (action != null)
            await LogRefusalAsync(action, dataset.Organization?.Slug, dataset.Slug);
        throw await _authManager.RefusalAsync(AccessDeniedMessages.Dataset(access));
    }

    public async Task<Organization> ResolveOrganizationAsync(string orgSlug, AccessType access,
        bool withTracking = false, bool withDatasets = false, CancellationToken ct = default)
    {
        var organization = await _datasets.GetRequiredOrganizationAsync(orgSlug, withTracking: withTracking,
            withDatasets: withDatasets, ct: ct);
        await EnsureAccessAsync(organization, access);
        return organization;
    }

    public async Task<Organization> ResolveOrganizationAsync(string orgSlug, PermissionAction action,
        bool withTracking = false, bool withDatasets = false, CancellationToken ct = default)
    {
        RequireScope(action, PermissionScope.Organization);
        var organization = await _datasets.GetRequiredOrganizationAsync(orgSlug, withTracking: withTracking,
            withDatasets: withDatasets, ct: ct);
        await EnsureAccessAsync(organization, action);
        return organization;
    }

    public async Task EnsureAccessAsync(Organization organization, AccessType access)
    {
        if (!await _authManager.RequestAccess(organization, access))
            throw await _authManager.RefusalAsync(AccessDeniedMessages.Organization(access));
    }

    /// <summary>Checks that the current user may do <paramref name="action"/> to the organization.</summary>
    /// <exception cref="ForbiddenException">The current user may not do the action.</exception>
    public async Task EnsureAccessAsync(Organization organization, PermissionAction action)
    {
        if (await _authManager.RequestAccess(organization, action))
            return;

        await LogRefusalAsync(action, organization.Slug, dataset: null);
        throw await _authManager.RefusalAsync(AccessDeniedMessages.Organization(action.Capability));
    }

    private async Task<Dataset> AuthorizeAsync(string orgSlug, string dsSlug, Capability capability,
        PermissionAction? action, CancellationToken ct)
    {
        var key = (orgSlug, dsSlug, capability);
        if (_grants.TryGetValue(key, out var granted))
            return granted;

        var dataset = await _datasets.GetRequiredDatasetAsync(orgSlug, dsSlug, ct: ct);
        await EnsureAccessAsync(dataset, capability, action);
        _grants[key] = dataset;
        return dataset;
    }

    // A row is asked about the kind of resource it is done on: the other kind is a mistake of the caller, not a refusal
    private static PermissionAction RequireScope(PermissionAction action, PermissionScope scope)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action.Scope == scope
            ? action
            : throw new ArgumentException($"The action '{action.Id}' is not done on a {scope.ToString().ToLowerInvariant()}",
                nameof(action));
    }

    private static Capability CapabilityOf(AccessType access) =>
        access.ToCapability() ?? throw new ArgumentOutOfRangeException(nameof(access), access, "Not an access type");

    private static AccessType AccessTypeOf(Capability capability) =>
        capability.ToAccessType() ??
        throw new ArgumentException($"No dataset action needs the {capability} capability", nameof(capability));

    // A refused guarded action: who, on what, and what the row asks of them
    private async Task LogRefusalAsync(PermissionAction action, string? organization, string? dataset)
    {
        var user = await _authManager.SafeGetCurrentUserName();
        if (dataset == null)
            _logger.LogInformation(
                "Refused {Action} to user {User} on organization {Organization}: it needs {Access} access",
                action.Id, user, organization, action.Capability);
        else
            _logger.LogInformation(
                "Refused {Action} to user {User} on dataset {Organization}/{Dataset}: it needs {Access} access",
                action.Id, user, organization, dataset, action.Capability);
    }
}
