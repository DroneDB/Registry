using System.IO;
using NUnit.Framework;
using Registry.Adapters.DroneDB;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Utilities.Ogc;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// On the real libddb: every CRS the WMS lists in GetCapabilities renders, as the code the WMS hands libddb
/// (<see cref="WmsValidator.ResolveCrs"/>) with the box the WMS parser gives (<see cref="OgcRequestParser.ParseBbox"/>):
/// a GetMap in <c>CRS:84</c> draws the same pixels as the same area in EPSG:4326. PROJ does not read <c>CRS:84</c> as
/// written, which drew the layer transparent.
/// Run: dotnet test Registry.Web.IntegrationTest --filter "FullyQualifiedName~WmsCrsNativeTests"
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(TestCategories.Native)]
public class WmsCrsNativeTests
{
    private static readonly string GeoRasterUrl = TestData.Url("testdata/raster/byte.tif");

    private const int Width = 64;
    private const int Height = 48;

    private readonly NativeDdbWrapper _wrapper = new();
    private string _raster = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp() =>
        _raster = TestDownloadCache.GetOrDownload(GeoRasterUrl,
            Path.Combine(Path.GetTempPath(), nameof(WmsCrsNativeTests)));

    // What a WMS GetMap renders: the BBOX as the client wrote it in that CRS and version
    private byte[] GetMap(string crs, string bbox, string version)
    {
        var (box, written) = OgcRequestParser.ParseBbox(bbox, crs, version);
        return _wrapper.RenderRasterRegion(_raster, box, WmsValidator.ResolveCrs(written).Code, Width, Height,
            "image/png");
    }

    [Test]
    public void AGetMapInCrs84_DrawsThePixelsOfTheSameAreaInEpsg4326()
    {
        // Inside the 20 x 20 pixels of byte.tif
        var crs84 = GetMap("CRS:84", "-117.640,33.893,-117.630,33.901", "1.3.0");
        var epsg4326 = GetMap("EPSG:4326", "33.893,-117.640,33.901,-117.630", "1.3.0");
        var crs84In111 = GetMap("CRS:84", "-117.640,33.893,-117.630,33.901", "1.1.1");

        crs84.ShouldNotBeEmpty();
        crs84.ShouldBe(epsg4326);
        crs84In111.ShouldBe(epsg4326);
    }

    [Test]
    public void EveryCrsTheWmsLists_Renders()
    {
        double[] wgs84 = [-117.640, 33.893, -117.630, 33.901];
        foreach (var crs in WmsValidator.SupportedCrs)
        {
            var target = WmsValidator.ResolveCrs(crs);
            var box = OgcCrs.Crs84.Project(wgs84, target);
            _wrapper.RenderRasterRegion(_raster, box, target.Code, Width, Height, "image/png").ShouldNotBeEmpty(crs);
        }
    }

    // Why the WMS does not hand libddb a reference as written
    [Test]
    public void Crs84AsWritten_IsNotACodeLibddbReads()
    {
        var ex = Should.Throw<DdbInvalidArgumentsException>(() => _wrapper.RenderRasterRegion(_raster,
            [-117.640, 33.893, -117.630, 33.901], "CRS:84", Width, Height, "image/png"));
        ex.Message.ShouldContain("CRS:84");
    }
}
