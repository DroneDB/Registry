using System;
using System.Collections.Generic;
using System.Linq;
using Registry.Common;
using Registry.Web.Services.Managers;

namespace Registry.Web.Models;

/// <summary>
/// What an action asks of a member: the lowest organization level that grants it is
/// <see cref="CapabilityExtensions.MinimumLevel"/>. <see cref="Admin"/> has no <see cref="AccessType"/>.
/// </summary>
public enum Capability
{
    /// <summary>View and download.</summary>
    Read,

    /// <summary>Upload, edit, move, build and change settings.</summary>
    Write,

    /// <summary>Delete entries, datasets and the source of a transfer.</summary>
    Delete,

    /// <summary>Edit and delete the organization, manage its members.</summary>
    Admin
}

/// <summary>The thing an action is done on, and so the permissions the Hub checks it against.</summary>
public enum PermissionScope
{
    /// <summary>The organization: its permissions are the member's level there.</summary>
    Organization,

    /// <summary>A dataset: its permissions are those of the member on the dataset.</summary>
    Dataset
}

/// <summary>One row of the permission matrix: an action, what it is done on and the capability it needs.</summary>
/// <param name="Id">The action id, the key of the row on the wire and in the Hub.</param>
/// <param name="Scope">What the action is done on.</param>
/// <param name="Capability">What the action asks of the member.</param>
/// <param name="Refused">The action in plain words, as its refusal names it: "The current user is not allowed to
/// {Refused}" (an action of the administrators has the one message of the administrator rule).</param>
public sealed record PermissionAction(string Id, PermissionScope Scope, Capability Capability, string Refused)
{
    /// <summary>
    /// Whether only the members of the organization (any level), its owner and the server administrators may do the
    /// action: every action of the organization scope. The public read of a public organization (the read of the
    /// organization and of its public datasets) grants none of them.
    /// </summary>
    public bool MembersOnly => Scope == PermissionScope.Organization;
}

/// <summary>
/// The one permission matrix: every guarded action, what it is done on and the capability it needs.
/// A call site names its action here and takes the capability from the row, never an <see cref="AccessType"/>
/// of its own. The Hub reads the same rows from the module generated from this class
/// (<see cref="PermissionMatrixModule"/>). Access rules that are not levels (a deactivated account, a public
/// organization, a server admin, the owner) stay in the access resolver and apply to every row, except the public read
/// of an organization, which is the read of the organization and its public datasets and grants no row of the
/// organization scope: those are for its members.
/// </summary>
public static class PermissionMatrix
{
    /// <summary>Open, view and download the contents of a dataset.</summary>
    public static readonly PermissionAction DatasetRead = new("dataset.read", PermissionScope.Dataset, Capability.Read,
        "read this dataset");

    /// <summary>Copy entries to another dataset (the source is only read).</summary>
    public static readonly PermissionAction EntryCopyToDataset = new("entry.copyToDataset", PermissionScope.Dataset, Capability.Read,
        "copy files from this dataset");

    /// <summary>
    /// Read the tasks of a dataset of the organization: their list, a task, its log and the stream of their changes. The
    /// members of the organization only (any level), its owner and the server administrators: a task names the users who
    /// started and cancelled it, which a reader of a public dataset does not see. A caller still reads the task it started
    /// itself (the status and the result of its own export).
    /// </summary>
    public static readonly PermissionAction TaskRead = new("task.read", PermissionScope.Organization, Capability.Read,
        "read the tasks of the datasets of this organization: only its members can");

    /// <summary>Create a dataset in the organization, or import one.</summary>
    public static readonly PermissionAction DatasetCreate = new("dataset.create", PermissionScope.Organization, Capability.Write,
        "create datasets in this organization");

    /// <summary>Upload files, import from a URL.</summary>
    public static readonly PermissionAction EntryUpload = new("entry.upload", PermissionScope.Dataset, Capability.Write,
        "add files to this dataset");

    /// <summary>Create a folder.</summary>
    public static readonly PermissionAction EntryCreateFolder = new("entry.createFolder", PermissionScope.Dataset, Capability.Write,
        "create folders in this dataset");

    /// <summary>Edit a text file, save measurements.</summary>
    public static readonly PermissionAction EntryEdit = new("entry.edit", PermissionScope.Dataset, Capability.Write,
        "edit files and metadata in this dataset");

    /// <summary>Move or rename entries.</summary>
    public static readonly PermissionAction EntryMove = new("entry.move", PermissionScope.Dataset, Capability.Write,
        "move or rename files in this dataset");

    /// <summary>Build or rebuild the artifacts of an entry.</summary>
    public static readonly PermissionAction EntryBuild = new("entry.build", PermissionScope.Dataset, Capability.Write,
        "build files in this dataset");

    /// <summary>Change the settings of a dataset.</summary>
    public static readonly PermissionAction DatasetEdit = new("dataset.edit", PermissionScope.Dataset, Capability.Write,
        "change the settings of this dataset");

    /// <summary>Delete entries of a dataset.</summary>
    public static readonly PermissionAction EntryDelete = new("entry.delete", PermissionScope.Dataset, Capability.Delete,
        "delete files in this dataset");

    /// <summary>Delete the source of a transfer to another dataset.</summary>
    public static readonly PermissionAction EntryDeleteSource = new("entry.deleteSource", PermissionScope.Dataset, Capability.Delete,
        "move files out of this dataset: moving files to another dataset needs the right to delete files in this one");

    /// <summary>Delete a dataset.</summary>
    public static readonly PermissionAction DatasetDelete = new("dataset.delete", PermissionScope.Dataset, Capability.Delete,
        "delete this dataset");

    /// <summary>Edit the organization.</summary>
    public static readonly PermissionAction OrganizationEdit = new("organization.edit", PermissionScope.Organization, Capability.Admin,
        "edit this organization");

    /// <summary>See and manage the members of the organization.</summary>
    public static readonly PermissionAction OrganizationManageMembers = new("organization.manageMembers", PermissionScope.Organization, Capability.Admin,
        "manage the members of this organization");

    /// <summary>Delete the organization.</summary>
    public static readonly PermissionAction OrganizationDelete = new("organization.delete", PermissionScope.Organization, Capability.Admin,
        "delete this organization");

    /// <summary>Every row, in the order the Hub module lists them.</summary>
    public static IReadOnlyList<PermissionAction> All { get; } =
    [
        DatasetRead, EntryCopyToDataset, TaskRead, DatasetCreate, EntryUpload, EntryCreateFolder, EntryEdit, EntryMove, EntryBuild,
        DatasetEdit, EntryDelete, EntryDeleteSource, DatasetDelete, OrganizationEdit, OrganizationManageMembers,
        OrganizationDelete
    ];

    private static readonly Dictionary<string, PermissionAction> ById = All.ToDictionary(a => a.Id, StringComparer.Ordinal);

    /// <summary>The row of an action id (an id received from outside the code, such as a route value).</summary>
    /// <exception cref="ArgumentException">No row has this id.</exception>
    public static PermissionAction Get(string id) =>
        ById.TryGetValue(id, out var action)
            ? action
            : throw new ArgumentException($"'{id}' is not an action of the permission matrix", nameof(id));

    /// <summary>The row of an action id, false when no row has it.</summary>
    public static bool TryGet(string id, out PermissionAction action) => ById.TryGetValue(id, out action!);
}

/// <summary>A level of an organization member, with the names the interfaces show for it.</summary>
/// <param name="Level">The level, as stored.</param>
/// <param name="Name">What the level is called: the permission a member has.</param>
/// <param name="Role">The short role tag shown beside a member or a dataset.</param>
public sealed record PermissionLevelInfo(OrganizationPermissions Level, string Name, string Role)
{
    /// <summary>The name of the level in the code, the key the Hub module uses.</summary>
    public string Key => Level.ToString();
}

/// <summary>The one source of the display names and role tags of the organization levels.</summary>
public static class PermissionLevels
{
    /// <summary>Every level, lowest first.</summary>
    public static IReadOnlyList<PermissionLevelInfo> All { get; } =
    [
        new(OrganizationPermissions.ReadOnly, "Read Only", "Viewer"),
        new(OrganizationPermissions.ReadWrite, "Read/Write", "Editor"),
        new(OrganizationPermissions.ReadWriteDelete, "Read/Write/Delete", "Editor+"),
        new(OrganizationPermissions.Admin, "Admin", "Admin")
    ];

    /// <summary>The names of a level.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a level.</exception>
    public static PermissionLevelInfo Of(OrganizationPermissions level) =>
        All.FirstOrDefault(l => l.Level == level)
        ?? throw new ArgumentOutOfRangeException(nameof(level), level, "Not an organization permission level");
}

/// <summary>What a <see cref="Capability"/> asks of the access resolver.</summary>
public static class CapabilityExtensions
{
    /// <summary>The lowest organization level that grants the capability.</summary>
    public static OrganizationPermissions MinimumLevel(this Capability capability) =>
        capability switch
        {
            Capability.Read => OrganizationPermissions.ReadOnly,
            Capability.Write => OrganizationPermissions.ReadWrite,
            Capability.Delete => OrganizationPermissions.ReadWriteDelete,
            Capability.Admin => OrganizationPermissions.Admin,
            _ => throw new ArgumentOutOfRangeException(nameof(capability), capability, "Not a capability")
        };

    /// <summary>Whether a member of <paramref name="level"/> has the capability.</summary>
    public static bool IsGrantedBy(this Capability capability, OrganizationPermissions level) =>
        level >= capability.MinimumLevel();

    /// <summary>The access type the resolver checks for the capability; null for <see cref="Capability.Admin"/>, which has none.</summary>
    public static AccessType? ToAccessType(this Capability capability) =>
        capability switch
        {
            Capability.Read => AccessType.Read,
            Capability.Write => AccessType.Write,
            Capability.Delete => AccessType.Delete,
            _ => null
        };

    /// <summary>The capability of an access type; null for a value that is no access type.</summary>
    public static Capability? ToCapability(this AccessType accessType) =>
        accessType switch
        {
            AccessType.Read => Capability.Read,
            AccessType.Write => Capability.Write,
            AccessType.Delete => Capability.Delete,
            _ => null
        };
}

/// <summary>
/// Extension methods for OrganizationPermissions
/// </summary>
public static class OrganizationPermissionsExtensions
{
    /// <summary>
    /// Checks if the permission level allows the specified access type
    /// </summary>
    public static bool HasAccess(this OrganizationPermissions permission, AccessType accessType)
    {
        return accessType.ToCapability() is { } capability && capability.IsGrantedBy(permission);
    }

    /// <summary>
    /// Checks if the permission level allows member management: the level of the admin capability
    /// </summary>
    public static bool CanManageMembers(this OrganizationPermissions permission)
    {
        return Capability.Admin.IsGrantedBy(permission);
    }
}
