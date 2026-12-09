using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using NUnit.Framework;
using Registry.Web.Exceptions;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// The size of a WCS 1.0 GetCoverage as OGC 03-065r6 §9.2.2 defines it: WIDTH and HEIGHT, or RESX and RESY, the size of
/// a pixel in the units of the CRS of the reply (RESPONSE_CRS, else CRS), never both; and the INTERPOLATION
/// DescribeCoverage lists. RESX and RESY were not read (any value gave the native grid: 2459 x 2290 for 0.00001 and for
/// 0.0001), and INTERPOLATION was not read either (any value answered the coverage).
/// </summary>
[TestFixture]
public class Wcs10GridSizeTests
{
    private const string Org = OgcContractWorld.Org;
    private const string Ds = OgcContractWorld.Ds;

    // Half a degree of longitude by a quarter of latitude, inside the coverage [10, 40, 11, 41]
    private static readonly (string, string)[] Base =
    [
        ("COVERAGE", OgcContractWorld.Layer), ("FORMAT", "GeoTIFF"), ("CRS", "EPSG:4326"),
        ("BBOX", "10.25,40.5,10.75,40.75")
    ];

    private static QueryCollection Query(params (string Key, string Value)[] more)
    {
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in Base.Concat(more))
            values[key] = value;
        return new QueryCollection(values);
    }

    private static (int Width, int Height) RenderedSize(OgcContractWorld world)
    {
        var call = world.Wrapper.Invocations.Single(i => i.Method.Name == "RenderRasterRegion");
        return (call.Arguments[3].ShouldBeOfType<int>(), call.Arguments[4].ShouldBeOfType<int>());
    }

    private static void ShouldHaveDrawnNothing(OgcContractWorld world) =>
        world.Wrapper.Invocations.ShouldNotContain(i => i.Method.Name.StartsWith("Render", StringComparison.Ordinal));

    [TestCase("0.001", "0.001", 500, 250)]
    [TestCase("0.0001", "0.0005", 5000, 500)]
    [TestCase("0.003", "0.003", 167, 83)]
    [TestCase("1", "1", 1, 1)]
    public async Task ResxAndResy_AreTheSizeOfAPixelInTheUnitsOfTheCrs(string resX, string resY, int width, int height)
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync(Org, Ds, "1.0.0", Query(("RESX", resX), ("RESY", resY)));

        RenderedSize(world).ShouldBe((width, height));
    }

    [Test]
    public async Task ResxAndResy_AreInTheUnitsOfTheResponseCrs()
    {
        var world = new OgcContractWorld();

        // The box in degrees, the reply in Web Mercator metres: 0.5 degree of longitude is 55,660 m, and the quarter
        // degree of latitude from 40.5 to 40.75 is 36,667 m north
        await world.Wcs().GetCoverageAsync(Org, Ds, "1.0.0",
            Query(("RESPONSE_CRS", "EPSG:3857"), ("RESX", "100"), ("RESY", "100")));

        const double r = 6378137.0;
        static double North(double lat) => r * Math.Log(Math.Tan(Math.PI / 4 + lat * Math.PI / 360));
        var expectedWidth = (int)Math.Round(r * 0.5 * Math.PI / 180 / 100, MidpointRounding.AwayFromZero);
        var expectedHeight = (int)Math.Round((North(40.75) - North(40.5)) / 100, MidpointRounding.AwayFromZero);
        RenderedSize(world).ShouldBe((expectedWidth, expectedHeight));
        (expectedWidth, expectedHeight).ShouldBe((557, 367));
    }

    [TestCase("WIDTH")]
    [TestCase("HEIGHT")]
    public async Task ResxAndResy_WithWidthOrHeight_IsRefused(string size)
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => world.Wcs().GetCoverageAsync(Org, Ds, "1.0.0",
            Query((size, "100"), ("RESX", "0.001"), ("RESY", "0.001"))));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.Locator.ShouldBe("RESX");
        ex.HttpStatusCode.ShouldBe(400);
        ShouldHaveDrawnNothing(world);
    }

    [TestCase("RESX", "RESY")]
    [TestCase("RESY", "RESX")]
    public async Task OneResolutionWithoutTheOther_IsMissingTheOther(string given, string missing)
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() =>
            world.Wcs().GetCoverageAsync(Org, Ds, "1.0.0", Query((given, "0.001"))));

        ex.Code.ShouldBe("MissingParameterValue");
        ex.Locator.ShouldBe(missing);
        ShouldHaveDrawnNothing(world);
    }

    [TestCase("0", "RESX '0' is not a positive number")]
    [TestCase("-0.1", "RESX '-0.1' is not a positive number")]
    [TestCase("abc", "RESX 'abc' is not a positive number")]
    [TestCase("NaN", "RESX 'NaN' is not a positive number")]
    [TestCase("", "Parameter 'RESX' has an empty value")]
    public async Task AResolutionThatIsNotAPositiveNumber_IsRefused(string resX, string message)
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() =>
            world.Wcs().GetCoverageAsync(Org, Ds, "1.0.0", Query(("RESX", resX), ("RESY", "0.001"))));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.Locator.ShouldBe("RESX");
        ex.Message.ShouldBe(message);
        ShouldHaveDrawnNothing(world);
    }

    [Test]
    public async Task AResolutionTooFineForTheLimit_IsRefusedWithTheLimit_NotDrawnSmaller()
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() =>
            world.Wcs().GetCoverageAsync(Org, Ds, "1.0.0", Query(("RESX", "1e-9"), ("RESY", "1e-9"))));

        ex.Code.ShouldBe("InvalidParameterValue");
        ShouldHaveDrawnNothing(world);
    }

    [Test]
    public async Task ResxAndResy_InAResponseCrsWhoseBoxIsNotComputed_AreRefused()
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => world.Wcs().GetCoverageAsync(Org, Ds, "1.0.0",
            Query(("RESPONSE_CRS", "EPSG:32632"), ("RESX", "10"), ("RESY", "10"))));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.Locator.ShouldBe("RESX");
        ex.Message.ShouldContain("WIDTH and HEIGHT");
        ShouldHaveDrawnNothing(world);
    }

    [TestCase("nearest neighbor")]
    [TestCase("Nearest Neighbor")]
    public async Task TheInterpolationOfDescribeCoverage_IsServed(string interpolation)
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync(Org, Ds, "1.0.0",
            Query(("WIDTH", "10"), ("HEIGHT", "10"), ("INTERPOLATION", interpolation)));

        RenderedSize(world).ShouldBe((10, 10));
    }

    [TestCase("bilinear", "InvalidParameterValue")]
    [TestCase("bicubic", "InvalidParameterValue")]
    [TestCase("", "InvalidParameterValue")]
    public async Task AnotherInterpolation_IsRefused(string interpolation, string code)
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => world.Wcs().GetCoverageAsync(Org, Ds, "1.0.0",
            Query(("WIDTH", "10"), ("HEIGHT", "10"), ("INTERPOLATION", interpolation))));

        ex.Code.ShouldBe(code);
        ex.Locator.ShouldBe("INTERPOLATION");
        ShouldHaveDrawnNothing(world);
    }

    [Test]
    public async Task WithoutASize_TheNativeGridOfTheAreaIsServed()
    {
        var world = new OgcContractWorld();

        await world.Wcs().GetCoverageAsync(Org, Ds, "1.0.0", Query());

        // Half the width and a quarter of the height of the 6272 x 5120 coverage
        RenderedSize(world).ShouldBe((OgcContractWorld.NativeWidth / 2, OgcContractWorld.NativeHeight / 4));
    }
}
