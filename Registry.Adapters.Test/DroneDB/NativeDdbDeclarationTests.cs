using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NUnit.Framework;
using Registry.Adapters.DroneDB;
using Shouldly;

namespace Registry.Adapters.Test.DroneDB;

/// <summary>
/// The native declarations match ddb.h's binary layout (its static assertions) and the
/// marshalling rules, checked by reflection without loading libddb.
/// </summary>
[TestFixture]
public class NativeDdbDeclarationTests
{
    private static readonly MethodInfo[] Imports = typeof(NativeDdb)
        .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
        .Where(m => m.GetCustomAttribute<LibraryImportAttribute>() != null)
        .ToArray();

    [Test]
    public void DdbAddOptions_Is8Bytes_LikeDDBAddOptions()
    {
        Unsafe.SizeOf<DdbAddOptions>().ShouldBe(8);
        Marshal.OffsetOf<DdbAddOptions>(nameof(DdbAddOptions.Recursive)).ShouldBe(0);
        Marshal.OffsetOf<DdbAddOptions>(nameof(DdbAddOptions.StopOnError)).ShouldBe(1);
        Marshal.OffsetOf<DdbAddOptions>(nameof(DdbAddOptions.MaxConflictRetries)).ShouldBe(4);
    }

    [Test]
    public void DdbOverwriteOptions_Is8Bytes_LikeTheAlignMergeAndMaskOptions()
    {
        Unsafe.SizeOf<DdbOverwriteOptions>().ShouldBe(8);
        Marshal.OffsetOf<DdbOverwriteOptions>(nameof(DdbOverwriteOptions.StructSize)).ShouldBe(0);
        Marshal.OffsetOf<DdbOverwriteOptions>(nameof(DdbOverwriteOptions.Overwrite)).ShouldBe(4);
        Marshal.OffsetOf<DdbOverwriteOptions>(nameof(DdbOverwriteOptions.Reserved0)).ShouldBe(5);
        Marshal.OffsetOf<DdbOverwriteOptions>(nameof(DdbOverwriteOptions.Reserved2)).ShouldBe(7);

        var replace = DdbOverwriteOptions.Create(true);
        (replace.StructSize, replace.Overwrite, replace.Reserved0, replace.Reserved1, replace.Reserved2)
            .ShouldBe((8u, (byte)1, (byte)0, (byte)0, (byte)0));
        DdbOverwriteOptions.Create(false).Overwrite.ShouldBe((byte)0);
    }

    [Test]
    public void DdbAddHint_Is32Bytes_LikeDDBAddHint()
    {
        Unsafe.SizeOf<DdbAddHint>().ShouldBe(32);
        Marshal.OffsetOf<DdbAddHint>(nameof(DdbAddHint.Sha256)).ShouldBe(8);
        Marshal.OffsetOf<DdbAddHint>(nameof(DdbAddHint.Size)).ShouldBe(16);
        Marshal.OffsetOf<DdbAddHint>(nameof(DdbAddHint.Mtime)).ShouldBe(24);
    }

    /// <summary>C's bool is 1 byte: a .NET bool marshalled as the 4-byte BOOL works only by chance.</summary>
    [Test]
    public void EveryBoolParameter_IsMarshalledAsOneByte()
    {
        var wrong = Imports
            .SelectMany(m => m.GetParameters().Select(p => (Method: m, Parameter: p)))
            .Where(x => (x.Parameter.ParameterType == typeof(bool) || x.Parameter.ParameterType == typeof(bool).MakeByRefType())
                        && x.Parameter.GetCustomAttribute<MarshalAsAttribute>()?.Value != UnmanagedType.U1)
            .Select(x => $"{x.Method.Name}({x.Parameter.Name})")
            .ToArray();

        wrong.ShouldBeEmpty();
    }

    /// <summary>One native-methods home: every import is a source-generated LibraryImport named after its export.</summary>
    [Test]
    public void RequiredSymbols_AreTheImports()
    {
        DdbAbi.RequiredSymbols.ShouldBe(Imports.Select(m => m.Name).Order(StringComparer.Ordinal).ToArray());
        DdbAbi.RequiredSymbols.ShouldContain("DDBGetAbiVersion");
        DdbAbi.RequiredSymbols.ShouldContain("DDBShutdown");
        // The splat exports are imports like the rest: a libddb without them fails the startup handshake
        DdbAbi.RequiredSymbols.ShouldContain("DDBExportSplatSpz");
        DdbAbi.RequiredSymbols.ShouldContain("DDBExportSplatTrainingData");
        // Align, merge and mask write through the Ex variants that take overwrite (FR-PRC-01), never the old ones
        DdbAbi.RequiredSymbols.ShouldContain("DDBAlignRasterEx");
        DdbAbi.RequiredSymbols.ShouldContain("DDBMergeMultispectralEx");
        DdbAbi.RequiredSymbols.ShouldContain("DDBMaskBordersEx");
        DdbAbi.RequiredSymbols.ShouldNotContain("DDBAlignRaster");
        DdbAbi.RequiredSymbols.ShouldNotContain("DDBMergeMultispectral");
        DdbAbi.RequiredSymbols.ShouldNotContain("DDBMaskBorders");
        // The pixel values of an R-JPEG with the options of the values
        DdbAbi.RequiredSymbols.ShouldContain("DDBGetRasterPointValuePixelEx");
        DdbAbi.RequiredSymbols.ShouldContain("DDBGetRasterAreaStatsPixelEx");
        DdbAbi.RequiredSymbols.ShouldAllBe(s => s.StartsWith("DDB"));
        Imports.ShouldAllBe(m => m.GetCustomAttribute<LibraryImportAttribute>()!.EntryPoint == null);
    }

    /// <summary>
    /// libddb 2.21 is the only libddb the Registry runs: every export it calls since 2.0 is required by the startup
    /// handshake (ABI 2.21), with no optional export and no fallback for an older library: the Ex variants of align, merge
    /// and mask, the raster value exports with a <c>DDBRasterOptions</c>, the renders and the export with options
    /// (U-202, U-406), the build and the contours with progress (FR-PRC-42, U-413), the visualization tile encoded
    /// by libddb in the format asked for (<c>DDBMemoryTileEx3</c>, ABI 2.5), the only tile-ex export Registry calls, and
    /// the region and index renders with options (<c>DDBRenderRasterRegionEx2</c>, <c>DDBRenderRasterIndexEx</c>).
    /// </summary>
    [Test]
    public void TheExportsOfLibddb_AreRequired_WithTheRequiredAbi221()
    {
        DdbAbi.Minor.ShouldBe(21);
        DdbAbi.RequiredSymbols.ShouldContain("DDBBuildEx2");
        DdbAbi.RequiredSymbols.ShouldContain("DDBGenerateContoursEx2");
        DdbAbi.RequiredSymbols.ShouldContain("DDBExportRaster3");
        DdbAbi.RequiredSymbols.ShouldContain("DDBGenerateMemoryThumbnailEx2");
        DdbAbi.RequiredSymbols.ShouldContain("DDBMemoryTileEx3");
        // Registry no longer calls the tile-ex exports that render a PNG only: it would decode and encode it again
        DdbAbi.RequiredSymbols.ShouldNotContain("DDBMemoryTileEx");
        DdbAbi.RequiredSymbols.ShouldNotContain("DDBMemoryTileEx2");
        // The region and index renders with a background or as their pixels (ABI 2.5), the only render exports Registry
        // calls: a render it composited in managed code was a PNG it decoded
        DdbAbi.RequiredSymbols.ShouldContain("DDBRenderRasterRegionEx2");
        DdbAbi.RequiredSymbols.ShouldContain("DDBRenderRasterIndexEx");
        DdbAbi.RequiredSymbols.ShouldNotContain("DDBRenderRasterRegionEx");
        DdbAbi.RequiredSymbols.ShouldNotContain("DDBRenderRasterIndex");
        DdbAbi.RequiredSymbols.ShouldContain("DDBGetRasterValueInfoEx");
        DdbAbi.RequiredSymbols.ShouldContain("DDBResolveBuildFile");
        // ABI 2.9: one rescan export for the whole index and for the entries a list of paths selects
        DdbAbi.RequiredSymbols.ShouldContain("DDBRescanEx2");
        DdbAbi.RequiredSymbols.ShouldNotContain("DDBRescan");
        DdbAbi.RequiredSymbols.ShouldNotContain("DDBRescanEx");
        // ABI 2.10: the images whose footprint intersects a geometry
        DdbAbi.RequiredSymbols.ShouldContain("DDBFindCoverage");
        // ABI 2.11: the statistics of a built COG written next to it
        DdbAbi.RequiredSymbols.ShouldContain("DDBBuildRasterStatistics");
        // ABI 2.12: the value info of the file of an entry, with the statistics its COG build counted in it
        DdbAbi.RequiredSymbols.ShouldContain("DDBGetRasterValueInfoEx2");
        // ABI 2.13: the removal of what the cache and the temporary folder kept past an age
        DdbAbi.RequiredSymbols.ShouldContain("DDBCleanupCache");
        // ABI 2.17: the LAZ file of the points that clip volumes select
        DdbAbi.RequiredSymbols.ShouldContain("DDBClipPointCloud");
        // ABI 2.21: the coordinate system of a GeoTIFF, what a file would have, what it may have, and the change
        DdbAbi.RequiredSymbols.ShouldContain("DDBPreviewRasterCrs");
        DdbAbi.RequiredSymbols.ShouldContain("DDBSuggestRasterCrs");
        DdbAbi.RequiredSymbols.ShouldContain("DDBSetRasterCrs");
        typeof(NativeDdb).Assembly.GetType("Registry.Adapters.DroneDB.NativeDdbOptional").ShouldBeNull();
        typeof(NativeDdbWrapper).GetProperty("BuildProgressSupported",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).ShouldBeNull();
        typeof(NativeDdbWrapper).GetProperty("ContourProgressSupported",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public).ShouldBeNull();
    }

    [Test]
    public void NoClassOfTheAdapter_DeclaresADllImport()
    {
        var dllImports = typeof(NativeDdb).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public |
                                          BindingFlags.DeclaredOnly))
            // The source generator's output: a compiler-generated local stub, or for a blittable
            // signature the LibraryImport method itself
            .Where(m => m.GetCustomAttribute<DllImportAttribute>() != null && !m.Name.Contains('<') &&
                        m.GetCustomAttribute<LibraryImportAttribute>() == null)
            .Where(m => m.GetCustomAttribute<DllImportAttribute>()!.Value is "ddb")
            .Select(m => $"{m.DeclaringType!.Name}.{m.Name}")
            .ToArray();

        dllImports.ShouldBeEmpty();
    }

    [Test]
    public void BuildJson_SendsOnlyTheLimitsThatAreSet()
    {
        NativeDdbWrapper.ToBuildJson(null).ShouldBeNull();
        NativeDdbWrapper.ToBuildJson(new Ports.DroneDB.BuildOptions()).ShouldBeNull();
        NativeDdbWrapper.ToBuildJson(Ports.DroneDB.BuildOptions.Capped(2)).ShouldBe("""{"threads":2}""");
    }

    [Test]
    public void TrainingJson_SendsOnlyTheOptionsThatAreSet()
    {
        NativeDdbWrapper.ToTrainingJson(null).ShouldBeNull();
        NativeDdbWrapper.ToTrainingJson(new Ports.DroneDB.SplatTrainingOptions()).ShouldBeNull();
        NativeDdbWrapper.ToTrainingJson(new Ports.DroneDB.SplatTrainingOptions(MaxPoints: 0)).ShouldBe("""{"maxPoints":0}""");
        NativeDdbWrapper.ToTrainingJson(new Ports.DroneDB.SplatTrainingOptions(1600, 50000))
            .ShouldBe("""{"maxImageSize":1600,"maxPoints":50000}""");
    }

    [Test]
    public void ClipJson_SendsTheVolumes_AndTheLimitOnlyWhenThereIsOne()
    {
        var box = new Ports.DroneDB.ClipBox([1.5, 2, 3], [[4, 0, 0], [0, 5, 0], [0, 0, 6.25]]);

        NativeDdbWrapper.ToClipJson(new Ports.DroneDB.PointCloudClipOptions("inside", "any", [box]))
            .ShouldBe("""{"keep":"inside","match":"any","boxes":[{"center":[1.5,2,3],"axes":[[4,0,0],[0,5,0],[0,0,6.25]]}],"overwrite":false}""");
        NativeDdbWrapper.ToClipJson(new Ports.DroneDB.PointCloudClipOptions("outside", "all", [box, box], true, 1024))
            .ShouldBe("""{"keep":"outside","match":"all","boxes":[{"center":[1.5,2,3],"axes":[[4,0,0],[0,5,0],[0,0,6.25]]},{"center":[1.5,2,3],"axes":[[4,0,0],[0,5,0],[0,0,6.25]]}],"overwrite":true,"maxBytes":1024}""");
    }

    [Test]
    public void CacheCleanupJson_SendsOnlyTheOptionsThatAreSet()
    {
        NativeDdbWrapper.ToCacheCleanupJson(null).ShouldBeNull();
        NativeDdbWrapper.ToCacheCleanupJson(new Ports.DroneDB.CacheCleanupOptions()).ShouldBeNull();
        // 0 is an age (every entry goes), not "unset"; libddb refuses a null, so an unset age is left out
        NativeDdbWrapper.ToCacheCleanupJson(new Ports.DroneDB.CacheCleanupOptions(TileDays: 0))
            .ShouldBe("""{"tileDays":0}""");
        NativeDdbWrapper.ToCacheCleanupJson(new Ports.DroneDB.CacheCleanupOptions(DryRun: true))
            .ShouldBe("""{"dryRun":true}""");
        NativeDdbWrapper.ToCacheCleanupJson(new Ports.DroneDB.CacheCleanupOptions(5, 7, 30, 2, true))
            .ShouldBe("""{"tileDays":5,"downloadDays":7,"dsmDays":30,"tempDays":2,"dryRun":true}""");
    }

    [Test]
    public void ConfigureJson_SendsOnlyTheSettingsThatAreSet()
    {
        NativeDdbRuntime.ToConfigureJson(new Ports.DroneDB.DdbProcessSettings()).ShouldBe("{}");
        NativeDdbRuntime.ToConfigureJson(new Ports.DroneDB.DdbProcessSettings(3, 2, 256, "/data/temp/ddb-cache"))
            .ShouldBe("""{"cpuPoolSize":3,"ioThreads":2,"minFreeDiskMb":256,"cacheDir":"/data/temp/ddb-cache"}""");
        NativeDdbRuntime.ToConfigureJson(new Ports.DroneDB.DdbProcessSettings(GdalCacheMb: 512))
            .ShouldBe("""{"gdalCacheMb":512}""");
        NativeDdbRuntime.ToConfigureJson(new Ports.DroneDB.DdbProcessSettings(ArtefactCacheMb: 0))
            .ShouldBe("""{"artefactCacheMb":0}""");
        NativeDdbRuntime.ToConfigureJson(new Ports.DroneDB.DdbProcessSettings(IoThreads: 8)).ShouldBe("""{"ioThreads":8}""");
    }
}
