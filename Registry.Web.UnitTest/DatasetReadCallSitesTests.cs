using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Registry.Web.Models;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.HeavyTasks.Tools;
using Registry.Web.Services.Managers;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The read of a dataset is the dataset.read row of the permission matrix (<see cref="PermissionMatrix.DatasetRead"/>):
/// every check of the access to a dataset that a read makes takes its capability from the row, so that a change of the
/// row reaches every read route as it reaches the Hub through the generated module. The read of an organization has no
/// row and keeps its access type (<c>ResolveOrganizationAsync</c>). A tool whose submit is a guarded action names its
/// row, which grants the access the tool asks for.
/// </summary>
[TestFixture]
public class DatasetReadCallSitesTests
{
    // An access check of a dataset (the resolver, the task authorizer, the auth manager, the access rules) given an
    // AccessType.Read literal; the organization lookups (ResolveOrganizationAsync) are other names
    private static readonly Regex ReadByLiteral = new(
        @"\b(ResolveAsync|EnsureAccessAsync|ResolveDatasetAsync|LoadAsync|RequestAccess|CanAccessDataset)\s*(<[^>(]*>)?\s*\([^;{}]*?\bAccessType\.Read\b",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly string[] Skipped =
    [
        $"{Path.DirectorySeparatorChar}ClientApp{Path.DirectorySeparatorChar}",
        $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
        $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"
    ];

    [Test]
    public void NoCheckOfADatasetRead_NamesTheReadAccessType_InsteadOfTheRow()
    {
        var root = RepositoryFiles.PathOf("Registry.Web");

        var offenders = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(file => !Skipped.Any(file.Contains))
            .SelectMany(file =>
            {
                var text = File.ReadAllText(file);
                return ReadByLiteral.Matches(text).Select(m =>
                    $"{Path.GetRelativePath(root, file)}:{text.AsSpan(0, m.Index).Count('\n') + 1}");
            })
            .ToArray();

        offenders.ShouldBeEmpty("a dataset read takes PermissionMatrix.DatasetRead, never AccessType.Read");
    }

    /// <summary>The scan finds the calls it is for, on one line or several, and leaves the organization reads alone.</summary>
    [TestCase("await _access.ResolveAsync(orgSlug, dsSlug, AccessType.Read, ct: ct);", true)]
    [TestCase("await _access.ResolveAsync(orgSlug, dsSlug,\n    AccessType.Read, path, ct);", true)]
    [TestCase("await _access.EnsureAccessAsync(batch.Dataset, AccessType.Read);", true)]
    [TestCase("_authManager.RequestAccess<Dataset>(ds, AccessType.Read)", true)]
    [TestCase("await _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.DatasetRead, ct: ct);", false)]
    [TestCase("await _access.ResolveOrganizationAsync(orgSlug, AccessType.Read, ct: ct);", false)]
    [TestCase("var a = tool.RequiredAccess == HeavyToolPermission.Write ? AccessType.Write : AccessType.Read;", false)]
    public void TheScan_FindsTheChecksItIsFor(string code, bool found) =>
        ReadByLiteral.IsMatch(code).ShouldBe(found);

    private static IHeavyTool Uninitialized(Type type) => (IHeavyTool)RuntimeHelpers.GetUninitializedObject(type);

    /// <summary>
    /// Only the import from a URL and the clip of a point cloud into the dataset (the upload of a file) and the setting of
    /// the coordinate system of a file (an edit of it) are the surface of a row, and every tool that names a row asks a
    /// dataset row whose capability is the access the tool asks for: the submit asks what it asked before.
    /// </summary>
    [Test]
    public void TheToolsThatNameARow_AreTheUploadsOfAFile_AndTheRowGrantsTheirAccess()
    {
        var tools = typeof(IHeavyTool).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IHeavyTool).IsAssignableFrom(t))
            .Select(Uninitialized)
            .Where(t => t.SubmitAction != null)
            .ToArray();

        tools.ToDictionary(t => t.GetType(), t => t.SubmitAction).ShouldBe(new Dictionary<Type, PermissionAction?>
        {
            [typeof(FileUrlImportTool)] = PermissionMatrix.EntryUpload,
            [typeof(PointCloudClipTool)] = PermissionMatrix.EntryUpload,
            [typeof(SetRasterCrsTool)] = PermissionMatrix.EntryEdit
        }, ignoreOrder: true);
        foreach (var tool in tools)
        {
            tool.SubmitAction!.Scope.ShouldBe(PermissionScope.Dataset);
            tool.SubmitAction.Capability.ToAccessType().ShouldBe(
                tool.RequiredAccess == HeavyToolPermission.Write ? AccessType.Write : AccessType.Read);
        }
    }
}
