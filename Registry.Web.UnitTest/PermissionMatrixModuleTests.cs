using System;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using Registry.Common;
using Registry.Web.Models;
using Registry.Web.Services.Managers;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The permission matrix has its fifteen rows, and the Hub module generated from it is the committed file.
/// Regenerate the module after a change of the matrix on purpose:
/// <c>REGISTRY_UPDATE_SNAPSHOTS=1 dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~PermissionMatrixModuleTests"</c>,
/// then commit the file in the Hub repository.
/// </summary>
[TestFixture]
public sealed class PermissionMatrixModuleTests
{
    private static readonly (string Id, PermissionScope Scope, Capability Capability)[] ExpectedRows =
    [
        ("dataset.read", PermissionScope.Dataset, Capability.Read),
        ("entry.copyToDataset", PermissionScope.Dataset, Capability.Read),
        ("task.read", PermissionScope.Organization, Capability.Read),
        ("dataset.create", PermissionScope.Organization, Capability.Write),
        ("entry.upload", PermissionScope.Dataset, Capability.Write),
        ("entry.createFolder", PermissionScope.Dataset, Capability.Write),
        ("entry.edit", PermissionScope.Dataset, Capability.Write),
        ("entry.move", PermissionScope.Dataset, Capability.Write),
        ("entry.build", PermissionScope.Dataset, Capability.Write),
        ("dataset.edit", PermissionScope.Dataset, Capability.Write),
        ("entry.delete", PermissionScope.Dataset, Capability.Delete),
        ("entry.deleteSource", PermissionScope.Dataset, Capability.Delete),
        ("dataset.delete", PermissionScope.Dataset, Capability.Delete),
        ("organization.edit", PermissionScope.Organization, Capability.Admin),
        ("organization.manageMembers", PermissionScope.Organization, Capability.Admin),
        ("organization.delete", PermissionScope.Organization, Capability.Admin)
    ];

    [Test]
    public void TheMatrix_HoldsExactlyTheDocumentedRows()
    {
        PermissionMatrix.All
            .Select(a => (a.Id, a.Scope, a.Capability))
            .ShouldBe(ExpectedRows);
    }

    [Test]
    public void EveryRow_IsFoundByItsId()
    {
        foreach (var row in PermissionMatrix.All)
        {
            PermissionMatrix.Get(row.Id).ShouldBeSameAs(row);
            PermissionMatrix.TryGet(row.Id, out var found).ShouldBeTrue();
            found.ShouldBeSameAs(row);
        }
    }

    [Test]
    public void AnUnknownId_IsRefused()
    {
        PermissionMatrix.TryGet("entry.explode", out _).ShouldBeFalse();
        Should.Throw<ArgumentException>(() => PermissionMatrix.Get("entry.explode"));
    }

    [Test]
    public void TheCapabilities_AreGrantedFromTheLevelsOfTheMatrixRules()
    {
        // The lowest level of every capability, and so the lowest level of every row
        foreach (var (capability, lowest) in new[]
                 {
                     (Capability.Read, OrganizationPermissions.ReadOnly),
                     (Capability.Write, OrganizationPermissions.ReadWrite),
                     (Capability.Delete, OrganizationPermissions.ReadWriteDelete),
                     (Capability.Admin, OrganizationPermissions.Admin)
                 })
        {
            capability.MinimumLevel().ShouldBe(lowest);
            foreach (var level in Enum.GetValues<OrganizationPermissions>())
                capability.IsGrantedBy(level).ShouldBe(level >= lowest, $"{capability} for {level}");
        }
    }

    [Test]
    public void ReadWriteDelete_MapOneToOneToTheAccessTypes_AndAdminHasNone()
    {
        Capability.Read.ToAccessType().ShouldBe(AccessType.Read);
        Capability.Write.ToAccessType().ShouldBe(AccessType.Write);
        Capability.Delete.ToAccessType().ShouldBe(AccessType.Delete);
        Capability.Admin.ToAccessType().ShouldBeNull();

        foreach (var accessType in Enum.GetValues<AccessType>())
            accessType.ToCapability()!.Value.ToAccessType().ShouldBe(accessType);

        ((AccessType)42).ToCapability().ShouldBeNull();
    }

    [Test]
    public void HasAccess_AndCanManageMembers_FollowTheCapabilities()
    {
        foreach (var level in Enum.GetValues<OrganizationPermissions>())
        {
            foreach (var accessType in Enum.GetValues<AccessType>())
                level.HasAccess(accessType).ShouldBe(accessType.ToCapability()!.Value.IsGrantedBy(level));

            level.CanManageMembers().ShouldBe(Capability.Admin.IsGrantedBy(level));
            level.HasAccess((AccessType)42).ShouldBeFalse();
        }

        OrganizationPermissions.ReadWriteDelete.CanManageMembers().ShouldBeFalse();
        OrganizationPermissions.Admin.CanManageMembers().ShouldBeTrue();
    }

    [Test]
    public void TheLevels_HaveTheirNamesAndRoleTags()
    {
        PermissionLevels.All
            .Select(l => ((int)l.Level, l.Key, l.Name, l.Role))
            .ShouldBe(
            [
                (0, "ReadOnly", "Read Only", "Viewer"),
                (1, "ReadWrite", "Read/Write", "Editor"),
                (2, "ReadWriteDelete", "Read/Write/Delete", "Editor+"),
                (3, "Admin", "Admin", "Admin")
            ]);

        foreach (var level in Enum.GetValues<OrganizationPermissions>())
            PermissionLevels.Of(level).Level.ShouldBe(level);

        Should.Throw<ArgumentOutOfRangeException>(() => PermissionLevels.Of((OrganizationPermissions)9));
    }

    [Test]
    public void TheRenderedModule_IsAGeneratedEsModuleOfTheMatrix()
    {
        var module = PermissionMatrixModule.Render();

        module.ShouldStartWith("// @ts-check\n");
        module.ShouldContain("Generated file: do not edit.");
        module.ShouldContain(PermissionMatrixModule.SourcePath);
        module.ShouldContain(PermissionMatrixModule.RegenerateCommand);
        module.ShouldContain("export const PERMISSION_LEVELS");
        module.ShouldContain("export const CAPABILITIES = Object.freeze(['read', 'write', 'delete', 'admin']);");
        module.ShouldContain("export const PERMISSION_MATRIX");
        module.ShouldContain(
            "'organization.delete': Object.freeze({ scope: 'organization', capability: 'admin', membersOnly: true }),");
        // The Hub evaluates a row for the members only with the isMember of the organization's permissions
        module.ShouldContain("'task.read': Object.freeze({ scope: 'organization', capability: 'read', membersOnly: true }),");
        module.ShouldContain("'dataset.read': Object.freeze({ scope: 'dataset', capability: 'read', membersOnly: false }),");
        module.ShouldContain(
            "Object.freeze({ value: 2, key: 'ReadWriteDelete', name: 'Read/Write/Delete', role: 'Editor+' }),");
        module.ShouldNotContain("\r");
    }

    [Test]
    public void TheRegenerateCommand_RunsThisFixture_AndSetsTheVariableTheSnapshotsUse()
    {
        PermissionMatrixModule.RegenerateCommand.ShouldContain(nameof(PermissionMatrixModuleTests));
        PermissionMatrixModule.UpdateVariable.ShouldBe(SnapshotFile.UpdateVariable);
    }

    [Test]
    public void TheCommittedHubModule_IsTheGeneratorOutput()
    {
        var expected = PermissionMatrixModule.Render();
        var path = RepositoryFiles.PathOf(PermissionMatrixModule.HubPath);

        if (Environment.GetEnvironmentVariable(PermissionMatrixModule.UpdateVariable) == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, expected, new UTF8Encoding(false));
            return;
        }

        var regenerate = $"Regenerate it from the Registry repository root with: {PermissionMatrixModule.RegenerateCommand}, " +
                         "then commit the file in the Hub repository.";

        if (!File.Exists(path))
            Assert.Fail($"{PermissionMatrixModule.HubPath} is missing. {regenerate}");

        // The checkout's line endings do not matter
        var actual = File.ReadAllText(path).ReplaceLineEndings("\n");
        if (string.Equals(actual, expected, StringComparison.Ordinal))
            return;

        var diff = SnapshotFile.OrderedDiff(actual.TrimEnd('\n').Split('\n'), expected.TrimEnd('\n').Split('\n'));
        Assert.Fail($"{PermissionMatrixModule.HubPath} differs from the matrix in {PermissionMatrixModule.SourcePath}. " +
                    $"{regenerate}\n{string.Join('\n', diff)}");
    }
}
