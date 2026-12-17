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
/// Every refusal of a WCS 1.0 request names the parameter of the request in its locator, in the case WCS 1.0 spells it
/// (COVERAGE, FORMAT, WIDTH, ...): the unknown coverage of a GetCoverage had none, the unknown format was <c>format</c>,
/// the refusal of a size above the limit was <c>size</c>, which is no parameter. A side above the limit is refused for
/// the parameter of that side, the width's when both are (a height of 40000 by a width of 100 was refused for WIDTH, a
/// RESY that alone made the size too large for RESX); a size above the pixel budget that no side makes alone names the
/// first size parameter of the request. WCS 1.1 names its coverage Identifier and WCS 2.0 CoverageId, in the same
/// refusals.
/// </summary>
[TestFixture]
public class Wcs10LocatorTests
{
    private const string Layer = OgcContractWorld.Layer;

    // The coverage is [10, 40, 11, 41] over 6272 x 5120 pixels
    private static readonly (string, string)[] Valid =
    [
        ("COVERAGE", Layer), ("FORMAT", "GeoTIFF"), ("CRS", "EPSG:4326"), ("BBOX", "10.25,40.5,10.75,40.75")
    ];

    private static QueryCollection Query(params (string Key, string Value)[] pairs)
    {
        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in pairs)
            values[key] = value;
        return new QueryCollection(values);
    }

    private static (string, string)[] Valid10With(params (string, string)[] changes) =>
        [.. Valid.Where(v => changes.All(c => !string.Equals(c.Item1, v.Item1, StringComparison.OrdinalIgnoreCase))), .. changes];

    private static async Task<OgcException> Refused10(OgcContractWorld world, params (string, string)[] changes) =>
        await Should.ThrowAsync<OgcException>(() =>
            world.Wcs().GetCoverageAsync(OgcContractWorld.Org, OgcContractWorld.Ds, "1.0.0", Query(Valid10With(changes))));

    [Test]
    public async Task GetCoverage_OfAnUnknownCoverage_NamesCoverage()
    {
        var ex = await Refused10(new OgcContractWorld(), ("COVERAGE", "nothing.tif"));

        ex.Code.ShouldBe("NoSuchCoverage");
        ex.HttpStatusCode.ShouldBe(404);
        ex.Locator.ShouldBe("COVERAGE");
    }

    [Test]
    public async Task DescribeCoverage_OfAnUnknownCoverage_NamesCoverage()
    {
        var ex = await Should.ThrowAsync<OgcException>(() => new OgcContractWorld().Wcs()
            .DescribeCoverageAsync(OgcContractWorld.Org, OgcContractWorld.Ds, "1.0.0", "nothing.tif"));

        ex.Code.ShouldBe("NoSuchCoverage");
        ex.Locator.ShouldBe("COVERAGE");
    }

    [Test]
    public async Task AFormatThatIsNotServed_NamesFormatInCapitals()
    {
        var ex = await Refused10(new OgcContractWorld(), ("FORMAT", "nope"));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.Locator.ShouldBe("FORMAT");
    }

    [TestCase("WIDTH", "9000", "HEIGHT", "9000", "WIDTH")]
    [TestCase("HEIGHT", "20000", "HEIGHT", "20000", "HEIGHT")]
    [TestCase("RESX", "0.00000001", "RESY", "0.00000001", "RESX")]
    [TestCase("WIDTH", "40000", "HEIGHT", "100", "WIDTH")]
    [TestCase("WIDTH", "100", "HEIGHT", "40000", "HEIGHT")]
    [TestCase("WIDTH", "40000", "HEIGHT", "40000", "WIDTH")]
    [TestCase("RESX", "0.001", "RESY", "0.000000001", "RESY")]
    [TestCase("RESX", "0.000000001", "RESY", "0.001", "RESX")]
    public async Task ASizeAboveTheLimit_NamesTheParameterThatSetsIt(string a, string av, string b, string bv, string locator)
    {
        var world = new OgcContractWorld();

        // The whole coverage, so that the native size of the other axis does not keep the size within the budget
        var ex = await Refused10(world, (a, av), (b, bv), ("BBOX", "10,40,11,41"));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.Locator.ShouldBe(locator);
        ex.Message.ShouldContain("above the WCS limit");
    }

    [Test]
    public async Task TheNativeSizeOfAnAreaAboveTheLimit_NamesTheBbox()
    {
        var world = new OgcContractWorld();

        // The whole coverage at its native 6272 x 5120 pixels is above a budget of 1,000,000
        var ex = await Should.ThrowAsync<OgcException>(() => world.Wcs(maxPixels: 1000).GetCoverageAsync(
            OgcContractWorld.Org, OgcContractWorld.Ds, "1.0.0", Query(Valid10With(("BBOX", "10,40,11,41")))));

        ex.Locator.ShouldBe("BBOX");
        ex.Message.ShouldContain("above the WCS limit");
    }

    [Test]
    public async Task Wcs11_NamesItsCoverageParameter_Identifier()
    {
        var ex = await Should.ThrowAsync<OgcException>(() => new OgcContractWorld().Wcs().GetCoverageAsync(
            OgcContractWorld.Org, OgcContractWorld.Ds, "1.1.1",
            Query(("Identifier", "nothing.tif"), ("FORMAT", "image/tiff"),
                ("BoundingBox", "40.5,10.25,40.75,10.75,urn:ogc:def:crs:EPSG::4326"))));

        ex.Code.ShouldBe("NoSuchCoverage");
        ex.Locator.ShouldBe("Identifier");
    }

    [Test]
    public async Task Wcs20_KeepsItsCoverageParameter_CoverageId()
    {
        var ex = await Should.ThrowAsync<OgcException>(() => new OgcContractWorld().Wcs().GetCoverageAsync(
            OgcContractWorld.Org, OgcContractWorld.Ds, "2.0.1", Query(("COVERAGEID", "nothing.tif"))));

        ex.Code.ShouldBe("NoSuchCoverage");
        ex.Locator.ShouldBe("CoverageId");
    }
}
