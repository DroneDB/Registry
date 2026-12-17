using System;
using System.Linq;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.HeavyTasks.Tools;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The catalog of the heavy tools that add files to a dataset (FR-XC-26): only these record what they create in the
/// write record of their task and are rolled back from it when the task is cancelled, fails or is lost (FR-XC-27).
/// </summary>
[TestFixture]
public class HeavyToolAddsDatasetFilesTests
{
    // The flag is a constant of each tool: no instance (and none of its services) is needed to read it
    private static IHeavyTool Uninitialized(Type type) => (IHeavyTool)RuntimeHelpers.GetUninitializedObject(type);

    private static Type[] AllTools() =>
    [
        .. typeof(IHeavyTool).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IHeavyTool).IsAssignableFrom(t))
    ];

    /// <remarks>Mask Borders is a heavy tool (FR-PRC-12, D-013), so the quota gate and the write record apply to it.</remarks>
    [Test]
    public void ExactlyThePhotogrammetryTheImportsTheExtractionMergeAlignMaskAndTheClipAddDatasetFiles()
    {
        var adding = AllTools().Where(t => Uninitialized(t).AddsDatasetFiles).Select(t => t.Name).Order().ToArray();

        adding.ShouldBe(
        [
            nameof(AlignRasterTool), nameof(ArchiveExtractTool), nameof(FileUrlImportTool), nameof(ImportDatasetTool),
            nameof(MaskBordersTool), nameof(MergeMultispectralTool), nameof(PhotogrammetryTool), nameof(PointCloudClipTool)
        ]);
    }

    /// <summary>
    /// The rescans commit their task themselves at the end of the scan, and a build when libddb publishes its output;
    /// with the tools that add dataset files, they are the tools whose task is queued with a write record, so that a
    /// cancel always finds one.
    /// </summary>
    [Test]
    public void TheRescansAndTheBuildCommitTheirResult_AndTheirTasksHaveAWriteRecord_AsThoseOfTheToolsThatAddFiles()
    {
        AllTools().Where(t => Uninitialized(t).CommitsItsResult).Select(t => t.Name).Order().ToArray()
            .ShouldBe([nameof(BuildTool), nameof(RescanEntriesTool), nameof(RescanIndexTool)]);

        AllTools().Where(t => Uninitialized(t).HasWriteRecord).Select(t => t.Name).Order().ToArray().ShouldBe(
        [
            nameof(AlignRasterTool), nameof(ArchiveExtractTool), nameof(BuildTool), nameof(FileUrlImportTool),
            nameof(ImportDatasetTool), nameof(MaskBordersTool), nameof(MergeMultispectralTool), nameof(PhotogrammetryTool),
            nameof(PointCloudClipTool), nameof(RescanEntriesTool), nameof(RescanIndexTool)
        ]);
    }

    /// <summary>
    /// The tasks retried after their commit are those of the rescans and the build, which repeat their whole run; a
    /// tool that adds files or deletes sources keeps its output and is never retried after its commit.
    /// </summary>
    [Test]
    public void TheToolsThatRunAgainAfterTheirCommit_AreTheRescansAndTheBuild_WhichCommitTheirResultAndAddNoFiles()
    {
        var again = AllTools().Where(t => Uninitialized(t).RunsAgainAfterItsCommit).ToArray();

        again.Select(t => t.Name).Order().ToArray()
            .ShouldBe([nameof(BuildTool), nameof(RescanEntriesTool), nameof(RescanIndexTool)]);
        again.ShouldAllBe(t => Uninitialized(t).CommitsItsResult && !Uninitialized(t).AddsDatasetFiles);
    }

    [Test]
    public void ATool_ByDefault_AddsNoDatasetFiles()
    {
        var others = AllTools().Where(t => !Uninitialized(t).AddsDatasetFiles).ToArray();

        others.ShouldNotBeEmpty();
        others.ShouldContain(typeof(BuildTool));
        others.ShouldContain(typeof(RasterExportTool));
        others.ShouldContain(typeof(RescanIndexTool));
    }
}
