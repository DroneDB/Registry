using System;
using System.Collections.Generic;
using Registry.Common;
using Registry.Web.Models;

namespace Registry.Web.Test.Support;

/// <summary>
/// The lowest organization level of every row of the permission matrix, written out from the table of the matrix (the
/// document of the rules), not read from <see cref="PermissionMatrix"/>: the tests that compare the code with it fail
/// when a row changes without the table. Read Only is 0, Read/Write 1, Read/Write/Delete 2 and Admin 3.
/// </summary>
public static class PermissionMatrixTable
{
    /// <summary>The lowest level that may do each action, by action id.</summary>
    public static readonly IReadOnlyDictionary<string, OrganizationPermissions> LowestLevel =
        new Dictionary<string, OrganizationPermissions>(StringComparer.Ordinal)
        {
            ["dataset.read"] = OrganizationPermissions.ReadOnly,
            ["entry.copyToDataset"] = OrganizationPermissions.ReadOnly,
            ["task.read"] = OrganizationPermissions.ReadOnly,
            ["dataset.create"] = OrganizationPermissions.ReadWrite,
            ["entry.upload"] = OrganizationPermissions.ReadWrite,
            ["entry.createFolder"] = OrganizationPermissions.ReadWrite,
            ["entry.edit"] = OrganizationPermissions.ReadWrite,
            ["entry.move"] = OrganizationPermissions.ReadWrite,
            ["entry.build"] = OrganizationPermissions.ReadWrite,
            ["dataset.edit"] = OrganizationPermissions.ReadWrite,
            ["entry.delete"] = OrganizationPermissions.ReadWriteDelete,
            ["entry.deleteSource"] = OrganizationPermissions.ReadWriteDelete,
            ["dataset.delete"] = OrganizationPermissions.ReadWriteDelete,
            ["organization.edit"] = OrganizationPermissions.Admin,
            ["organization.manageMembers"] = OrganizationPermissions.Admin,
            ["organization.delete"] = OrganizationPermissions.Admin
        };
}
