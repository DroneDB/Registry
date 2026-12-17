using System.IO;
using System.Linq;
using NUnit.Framework;
using Registry.Adapters.DroneDB;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Models.Configuration;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// On the real libddb: a region render (WCS GetCoverage) takes up to <see cref="DownloadOptions.WcsCoverageSizePixelsLimit"/>
/// pixels a side (the side the Registry lets a WCS client ask for), and refuses more than 2 GiB of raster data in its
/// warp before it reads anything, as an invalid argument with the size and the limit: the API answers that 400 with the
/// text, never a 500.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~RegionRenderLimitsNativeTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
public class RegionRenderLimitsNativeTests
{
    private static readonly string GeoRasterUrl = TestData.Url("testdata/raster/byte.tif");

    // Inside the 20 x 20 pixels of the raster, in WGS 84
    private static readonly double[] Region = [-117.640, 33.893, -117.630, 33.901];

    private readonly NativeDdbWrapper _wrapper = new();
    private string _raster = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp() =>
        _raster = TestDownloadCache.GetOrDownload(GeoRasterUrl,
            Path.Combine(Path.GetTempPath(), nameof(RegionRenderLimitsNativeTests)));

    [Test]
    public void ARenderOfMoreThan2GiB_IsAnInvalidArgumentWithTheLimit_ThatTheApiAnswers400()
    {
        // 40 bands of one byte asked for over 8192 x 8192 pixels (the default WCS budget): 2.5 GiB of warp
        var bands = Enumerable.Repeat(1, 40).ToArray();
        var side = DownloadOptions.DefaultMaxWcsCoverageSizePixels;

        var ex = Should.Throw<DdbInvalidArgumentsException>(() =>
            _wrapper.RenderRasterRegion(_raster, Region, "EPSG:4326", side, side, "image/tiff", bands));

        ex.Message.ShouldContain("more than the 2.00 GiB limit");
        var answer = ApiExceptionClassifier.Classify(ex, authenticated: true);
        answer.StatusCode.ShouldBe(400);
        answer.Message.ShouldContain("more than the 2.00 GiB limit");

        // A WCS client reads it in the words of the Registry, with the numbers of libddb
        var wcs = Registry.Web.Utilities.Ogc.WcsRenderRefusal.ToOgcException(ex);
        wcs.HttpStatusCode.ShouldBe(400);
        wcs.Message.ShouldBe($"The coverage would need 2.5 GiB of raster data ({side} x {side} pixels, 40 bands of 1 byte), " +
                             "above the 2 GiB limit of one request. Ask for a subset or a smaller size (SCALESIZE, " +
                             "SCALEFACTOR, WIDTH, HEIGHT).");
    }

    [Test]
    public void TheLargestSide_IsTheLimitOfTheRegistry()
    {
        var side = DownloadOptions.WcsCoverageSizePixelsLimit;

        _wrapper.RenderRasterRegion(_raster, Region, "EPSG:4326", side, 16, "image/tiff", [1]).ShouldNotBeEmpty();
        Should.Throw<DdbInvalidArgumentsException>(() =>
            _wrapper.RenderRasterRegion(_raster, Region, "EPSG:4326", side + 1, 16, "image/tiff", [1]));
    }
}
