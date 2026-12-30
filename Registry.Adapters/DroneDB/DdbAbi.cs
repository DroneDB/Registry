using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Registry.Ports.DroneDB;

namespace Registry.Adapters.DroneDB;

/// <summary>
/// The startup handshake with libddb: the loaded library must have the ABI Registry is
/// written for (<see cref="Major"/> equal, minor at least <see cref="Minor"/>) and export every
/// function <see cref="NativeDdb"/> declares. Checked once, with <see cref="NativeLibrary"/> export
/// lookups, never by calling an export and catching <see cref="EntryPointNotFoundException"/>; a
/// mismatch fails with one message that names what is wrong and what to install.
/// </summary>
public static class DdbAbi
{
    /// <summary>
    /// <c>DDB_ABI_MAJOR</c> Registry is written for: another major cannot be used. DroneDB has one
    /// version (package.json) and the ABI follows it: libddb 2.x is ABI 2.y, a removed export is a
    /// new major.
    /// </summary>
    public const int Major = 2;

    /// <summary>
    /// <c>DDB_ABI_MINOR</c> Registry needs at least: 22 (DroneDB 2.22.0). ABI 2.4 brought the output options of align,
    /// merge multispectral and mask borders (<c>DDBAlignRasterEx</c>, <c>DDBMergeMultispectralEx</c>,
    /// <c>DDBMaskBordersEx</c>), the raster value exports with a <c>DDBRasterOptions</c> (with the unit of the rescale,
    /// <c>rescaleUnit</c>), the build key (<c>key</c>, <c>buildKey</c>, <c>buildKeyChanged</c>, the key argument of
    /// <c>DDBResolveBuildFile</c>), the build and the contours with progress (<c>DDBBuildEx2</c>,
    /// <c>DDBGenerateContoursEx2</c>) and the window of <c>DDBExportRaster3</c>; ABI 2.5 adds <c>DDBMemoryTileEx3</c>,
    /// the visualization tile encoded once by libddb in the format asked for (PNG, JPEG or WebP), and
    /// <c>DDBRenderRasterRegionEx2</c> and <c>DDBRenderRasterIndexEx</c>, the renders over an opaque background and in
    /// the format <c>rgba</c>, so Registry never decodes an image to encode it again; ABI 2.6 adds no export but the
    /// <c>DDBConfigure</c> setting <c>artefactCacheMb</c> (<c>Ddb:ArtefactCacheMb</c>), which an older libddb refuses;
    /// ABI 2.9 adds <c>DDBRescanEx2</c>, the rescan of the entries a list of paths selects (the one rescan export Registry
    /// calls, with or without paths); ABI 2.10 adds <c>DDBFindCoverage</c>, the images whose footprint intersects a
    /// geometry; ABI 2.11 adds <c>DDBBuildRasterStatistics</c>, the statistics of a built COG written next to it (and
    /// the <c>statistics</c> member of its artifact, the formulas of <c>DDBGetRasterInfo</c>); ABI 2.12 adds
    /// <c>DDBGetRasterValueInfoEx2</c>, the value info of the file of an entry with the statistics its COG build counted
    /// in it (and the <c>sourceStatistics</c> member of the artifact of the COG, which
    /// <c>DDBBuildRasterStatistics</c> writes too); ABI 2.13 adds <c>DDBCleanupCache</c>, the removal of what the cache
    /// and the temporary folder kept past an age, which the Registry runs once a day (libddb keeps no artefact cache from
    /// 2.13: the setting <c>artefactCacheMb</c> is still accepted and has no effect); ABI 2.14, 2.15 and 2.16 add no export;
    /// ABI 2.17 adds <c>DDBClipPointCloud</c>, the LAZ file of the points of a built point cloud that clip volumes select;
    /// ABI 2.18 adds no export; ABI 2.19 adds no export either, but gives an entry two more values of
    /// <c>properties.warningCode</c>, <c>xmp-damaged</c> and <c>metadata-unreadable</c>, which the check of the image
    /// metadata (<c>POST /sys/check-image-metadata</c>) looks for: with an older libddb it would report no problem;
    /// ABI 2.20 adds no export; ABI 2.21 adds <c>DDBPreviewRasterCrs</c>, <c>DDBSuggestRasterCrs</c> and
    /// <c>DDBSetRasterCrs</c>, the three exports of the coordinate system of a GeoTIFF (what a file would have, what it may
    /// have, and the change of the file), all cancellable; ABI 2.22 adds no export, but reads the flight data of videos: an
    /// older libddb gives a video no position, no flight track and no thumbnail.
    /// Every export <see cref="NativeDdb"/> declares is in ABI 2.22; an older libddb is refused, so no code path depends
    /// on the ABI minor.
    /// </summary>
    public const int Minor = 22;

    private const string Library = "ddb";

    private static readonly Lazy<DdbCapabilities> Verified = new(VerifyLoadedLibrary);

    /// <summary>
    /// Every export Registry calls: the entry points of the <see cref="LibraryImportAttribute"/>
    /// declarations of <see cref="NativeDdb"/>, sorted. Derived from the declarations, so a new
    /// import is checked at startup without a second list.
    /// </summary>
    public static IReadOnlyList<string> RequiredSymbols { get; } = typeof(NativeDdb)
        .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
        .Select(m => (Method: m, Import: m.GetCustomAttribute<LibraryImportAttribute>()))
        .Where(x => x.Import != null)
        .Select(x => x.Import!.EntryPoint ?? x.Method.Name)
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();

    /// <summary>Splits a <c>DDBGetAbiVersion()</c> value.</summary>
    public static (int Major, int Minor) Decode(uint version) => ((int)(version >> 16), (int)(version & 0xFFFF));

    /// <summary>
    /// Checks the loaded libddb once per process and returns its capabilities.
    /// </summary>
    /// <exception cref="DdbAbiMismatchException">
    /// The library cannot be loaded, is older than libddb 2.x, has another ABI major or lacks an export.
    /// </exception>
    public static DdbCapabilities Verify() => Verified.Value;

    private static unsafe DdbCapabilities VerifyLoadedLibrary()
    {
        // Load libddb the way every call does (a P/Invoke honours the assembly's DllImportResolver and
        // the platform probing), through an export every libddb version has; the module handle used
        // for the export lookups below is then that already-loaded library
        string version;
        try
        {
            version = Marshal.PtrToStringUTF8(NativeDdb.DDBGetVersion()) ?? "(unknown version)";
        }
        catch (DllNotFoundException ex)
        {
            throw new DdbAbiMismatchException($"libddb cannot be loaded: {ex.Message} {Requirement}", ex);
        }

        if (!NativeLibrary.TryLoad(Library, typeof(NativeDdb).Assembly, null, out var handle))
            throw new DdbAbiMismatchException($"libddb {version} is loaded but its module cannot be opened. {Requirement}");

        if (!NativeLibrary.TryGetExport(handle, nameof(NativeDdb.DDBGetAbiVersion), out var abiExport))
            throw new DdbAbiMismatchException(
                $"libddb {version} predates ABI {Major}.{Minor} (it has no DDBGetAbiVersion); Registry needs libddb {Major}.x. {Requirement}");

        var (major, minor) = RequireAbi(version, ((delegate* unmanaged<uint>)abiExport)());

        var missing = RequiredSymbols.Where(s => !NativeLibrary.TryGetExport(handle, s, out _)).ToArray();
        if (missing.Length > 0)
            throw new DdbAbiMismatchException(
                $"libddb {version} (ABI {major}.{minor}) lacks {missing.Length} export(s) Registry calls: " +
                $"{string.Join(", ", missing)}. {Requirement}");

        var json = Marshal.PtrToStringUTF8(NativeDdb.DDBGetCapabilities());
        if (string.IsNullOrEmpty(json))
            throw new DdbAbiMismatchException($"libddb {version} returned no DDBGetCapabilities() JSON (out of memory?)");

        try
        {
            return DdbCapabilities.Parse(json);
        }
        catch (FormatException ex)
        {
            throw new DdbAbiMismatchException($"libddb {version}: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The ABI rule of the handshake on a <c>DDBGetAbiVersion()</c> value: the major must be
    /// <see cref="Major"/> and the minor at least <see cref="Minor"/>.
    /// </summary>
    /// <param name="version">The library version, for the message.</param>
    /// <param name="abiVersion">The <c>DDBGetAbiVersion()</c> value.</param>
    /// <exception cref="DdbAbiMismatchException">The ABI is not one Registry is written for.</exception>
    internal static (int Major, int Minor) RequireAbi(string version, uint abiVersion)
    {
        var (major, minor) = Decode(abiVersion);
        if (major != Major || minor < Minor)
            throw new DdbAbiMismatchException(
                $"libddb {version} has ABI {major}.{minor}; Registry needs libddb {Major}.x (ABI {Major}.x with x >= {Minor}). {Requirement}");
        return (major, minor);
    }

    private static string Requirement =>
        $"Install the DroneDB build Registry is pinned to (DdbVersion in Directory.Build.props; libddb {Major}.x, ABI {Major}.{Minor} or later).";
}

/// <summary>The loaded libddb cannot be used by this Registry (<see cref="DdbAbi.Verify"/>).</summary>
public sealed class DdbAbiMismatchException : Exception
{
    public DdbAbiMismatchException(string message) : base(message)
    {
    }

    public DdbAbiMismatchException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
