using System;
using System.Threading;
using System.Threading.Tasks;
using Registry.Ports.DroneDB;
using Registry.Web.Data.Models;
using Registry.Web.Models;
using Registry.Web.Services.Managers;
using Entry = Registry.Ports.DroneDB.Entry;

namespace Registry.Web.Services.Ports;

/// <summary>
/// The one gate between a request and an organization or a dataset: it looks the resource up,
/// asks <see cref="IAuthManager"/> whether the current user may access it, and turns a refusal into a
/// <see cref="Exceptions.ForbiddenException"/> with the one message of the rule
/// (<see cref="Utilities.Auth.AccessDeniedMessages"/>: a 401 for an anonymous
/// caller and a 403 for a signed-in one). The access rules themselves stay in <see cref="IAuthManager"/>.
/// <para>A guarded action of the permission matrix (<see cref="PermissionMatrix"/>) is asked for by its row: the
/// capability comes from the row, never from the call site, and a refusal is logged with the user, the organization,
/// the dataset and the access the row needs. The refusal of a deactivated account is a
/// <see cref="Exceptions.SessionEndedException"/> whatever the request asked.</para>
/// <para>A grant is remembered for the scope (the request): the OGC authorization filter, the MVT
/// endpoint and the managers of one request authorize a dataset once.</para>
/// </summary>
public interface IDatasetAccessResolver
{
    /// <summary>
    /// The dataset <paramref name="dsSlug"/> of <paramref name="orgSlug"/>, after checking that the current
    /// user has <paramref name="access"/> to it. With a <paramref name="path"/>, the result also carries
    /// the normalized dataset-relative path (<see cref="Utilities.DatasetPathPolicy.NormalizeRequestPath"/>:
    /// libddb's path rule, one leading '/' dropped) and the entry at that path, if any.
    /// <para>Only for a route that is no action of the permission matrix (a write no row names: a task cancel or retry,
    /// a raster merge): a guarded action, the read of a dataset among them (<see cref="PermissionMatrix.DatasetRead"/>),
    /// takes its row through <see cref="ResolveAsync(string, string, PermissionAction, string?, CancellationToken)"/>.</para>
    /// </summary>
    /// <exception cref="Exceptions.BadRequestException">A slug is missing or invalid.</exception>
    /// <exception cref="Exceptions.NotFoundException">There is no such dataset.</exception>
    /// <exception cref="Exceptions.ForbiddenException">The current user may not access it.</exception>
    /// <exception cref="Exceptions.InvalidDatasetPathException">The path is not a dataset path (empty,
    /// NUL byte, absolute, "..", reserved).</exception>
    Task<DatasetAccess> ResolveAsync(string orgSlug, string dsSlug, AccessType access, string? path = null,
        CancellationToken ct = default);

    /// <summary>
    /// The dataset <paramref name="dsSlug"/> of <paramref name="orgSlug"/>, after checking that the current user may do
    /// <paramref name="action"/> to it (a row of the permission matrix whose scope is a dataset); the result is that of
    /// <see cref="ResolveAsync(string, string, AccessType, string?, CancellationToken)"/>.
    /// </summary>
    /// <exception cref="Exceptions.BadRequestException">A slug is missing or invalid.</exception>
    /// <exception cref="Exceptions.NotFoundException">There is no such dataset.</exception>
    /// <exception cref="Exceptions.ForbiddenException">The current user may not do the action.</exception>
    /// <exception cref="Exceptions.InvalidDatasetPathException">The path is not a dataset path.</exception>
    Task<DatasetAccess> ResolveAsync(string orgSlug, string dsSlug, PermissionAction action, string? path = null,
        CancellationToken ct = default);

    /// <summary>
    /// Checks that the current user has <paramref name="access"/> to a dataset the caller already holds
    /// (a tracked entity it is about to change, the dataset of a share batch). Only for a route that is no action of the
    /// permission matrix: a guarded action takes its row through <see cref="EnsureAccessAsync(Dataset, PermissionAction)"/>.
    /// </summary>
    /// <exception cref="Exceptions.ForbiddenException">The current user may not access it.</exception>
    Task EnsureAccessAsync(Dataset dataset, AccessType access);

    /// <summary>
    /// Checks that the current user may do <paramref name="action"/> to a dataset the caller already holds.
    /// </summary>
    /// <exception cref="Exceptions.ForbiddenException">The current user may not do the action.</exception>
    Task EnsureAccessAsync(Dataset dataset, PermissionAction action);

    /// <summary>
    /// The organization <paramref name="orgSlug"/>, after checking that the current user has
    /// <paramref name="access"/> to it. <paramref name="withTracking"/> and <paramref name="withDatasets"/>
    /// are those of <see cref="IDatasetResolver.GetOrganizationAsync"/>. Only for a route that is no action of the
    /// permission matrix: the read of an organization (no row names it), a write no row names.
    /// </summary>
    /// <exception cref="Exceptions.BadRequestException">The slug is missing or invalid.</exception>
    /// <exception cref="Exceptions.NotFoundException">There is no such organization.</exception>
    /// <exception cref="Exceptions.ForbiddenException">The current user may not access it.</exception>
    Task<Organization> ResolveOrganizationAsync(string orgSlug, AccessType access, bool withTracking = false,
        bool withDatasets = false, CancellationToken ct = default);

    /// <summary>
    /// The organization <paramref name="orgSlug"/>, after checking that the current user may do
    /// <paramref name="action"/> to it (a row of the permission matrix whose scope is an organization).
    /// </summary>
    /// <exception cref="Exceptions.BadRequestException">The slug is missing or invalid.</exception>
    /// <exception cref="Exceptions.NotFoundException">There is no such organization.</exception>
    /// <exception cref="Exceptions.ForbiddenException">The current user may not do the action.</exception>
    Task<Organization> ResolveOrganizationAsync(string orgSlug, PermissionAction action, bool withTracking = false,
        bool withDatasets = false, CancellationToken ct = default);

    /// <summary>
    /// Checks that the current user may do <paramref name="action"/> to an organization the caller already holds (a row
    /// of the permission matrix whose scope is an organization).
    /// </summary>
    /// <exception cref="Exceptions.ForbiddenException">The current user may not do the action.</exception>
    Task EnsureAccessAsync(Organization organization, PermissionAction action);
}

/// <summary>
/// A dataset the current user was granted access to (<see cref="IDatasetAccessResolver.ResolveAsync(string, string, AccessType, string?, CancellationToken)"/>).
/// </summary>
public sealed class DatasetAccess
{
    private readonly Lazy<IDDB> _ddb;

    public DatasetAccess(Dataset dataset, Func<IDDB> openDdb, string? path = null, Entry? entry = null)
    {
        Dataset = dataset;
        _ddb = new Lazy<IDDB>(openDdb);
        Path = path;
        Entry = entry;
    }

    /// <summary>The dataset, with its organization (untracked).</summary>
    public Dataset Dataset { get; }

    /// <summary>The dataset's organization and <c>InternalRef</c>: how a background job names it.</summary>
    public DatasetKey Key => new(Dataset.Organization.Slug, Dataset.InternalRef);

    /// <summary>The dataset's index, opened on first use: a caller that never reads the index does not
    /// open (or initialize) it.</summary>
    public IDDB Ddb => _ddb.Value;

    /// <summary>The normalized dataset-relative path; null when no path was resolved.</summary>
    public string? Path { get; }

    /// <summary>The entry at <see cref="Path"/>; null when no path was resolved or nothing is there (the
    /// caller decides whether that is a 400 or a 404).</summary>
    public Entry? Entry { get; }
}
