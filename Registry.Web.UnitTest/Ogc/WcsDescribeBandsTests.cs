using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// DescribeCoverage of WCS 1.0, 1.1 and 2.0 lists the bands of the GeoTIFF GetCoverage answers, with the names that
/// GetCoverage takes in its band subset. A client such as GDAL's WCS driver counts the bands DescribeCoverage lists and
/// refuses a GeoTIFF that has another number ("Returned tile does not match expected band count").
/// </summary>
/// <remarks>
/// The renderer is libddb: asked for a GeoTIFF without a band list it answers every band of the raster and an alpha
/// band of its own when the raster has none; asked for bands it answers exactly those (<see cref="GeoTiffBands"/>, the
/// rule the tests stand in for it with, checked against a running Registry with GDAL). The tests use only the handlers
/// through the manager, as a client does.
/// </remarks>
[TestFixture]
public class WcsDescribeBandsTests
{
    private const string Layer = OgcContractWorld.Layer;
    private static readonly string[] Versions = ["2.0.1", "1.1.1", "1.0.0"];

    /// <summary>A raster as libddb's raster info describes it, and what a client sees of its GeoTIFF.</summary>
    /// <param name="Name">The case, for the test name.</param>
    /// <param name="Info">The raster info document.</param>
    /// <param name="RasterBands">The bands of the raster (an alpha band of its own among them).</param>
    /// <param name="HasAlpha">The raster has an alpha band of its own.</param>
    /// <param name="Described">The names of the bands of the GeoTIFF of a request without a band subset.</param>
    public sealed record RasterCase(string Name, string Info, int RasterBands, bool HasAlpha, string[] Described)
    {
        public override string ToString() => Name;
    }

    private static string InfoOf(int bandCount, params string[] names) =>
        InfoOf(bandCount, names.Select(n => $"{{\"name\":\"{n}\"}}"));

    // The bands with the colour interpretation libddb writes beside each name
    private static string InfoWithColours(int bandCount, params (string Name, string Colour)[] bands) =>
        InfoOf(bandCount, bands.Select(b => $"{{\"name\":\"{b.Name}\",\"colorInterpretation\":\"{b.Colour}\"}}"));

    private static string InfoOf(int bandCount, IEnumerable<string> bands) =>
        $"{{\"width\":{OgcContractWorld.NativeWidth},\"height\":{OgcContractWorld.NativeHeight},\"bandCount\":{bandCount}," +
        "\"crs\":\"EPSG:32615\",\"bands\":[" + string.Join(",", bands) + "]}";

    // The rasters of a dataset: what the raster info of each says, and what its GeoTIFF has
    private static IEnumerable<RasterCase> Rasters()
    {
        yield return new("DEM", InfoOf(1, "Gray"), 1, false, ["Gray", "alpha"]);
        yield return new("RGB", InfoOf(3, "Red", "Green", "Blue"), 3, false, ["Red", "Green", "Blue", "alpha"]);
        yield return new("RGBA", InfoOf(4, "Red", "Green", "Blue", "Alpha"), 4, true,
            ["Red", "Green", "Blue", "Alpha"]);
        yield return new("Multispectral5", InfoOf(5, "Red", "Green", "Blue", "NIR", "Rededge"), 5, false,
            ["Red", "Green", "Blue", "NIR", "Rededge", "alpha"]);
        // libddb leaves the alpha band of a raster whose sensor it detects out of the list of bands
        yield return new("Multispectral5WithAlpha", InfoOf(6, "Red", "Green", "Blue", "NIR", "Rededge"), 6, true,
            ["Red", "Green", "Blue", "NIR", "Rededge", "Alpha"]);
        // A 16-bit RGB raster with an alpha band matched by the generic 4-band profile: the profile names the alpha band
        // NIR, its colour interpretation says Alpha (the raster info libddb 2.16 gives it)
        yield return new("Uint16RgbWithAlphaNamedByAProfile",
            InfoWithColours(4, ("Blue", "Red"), ("Green", "Green"), ("Red", "Blue"), ("NIR", "Alpha")), 4, true,
            ["Blue", "Green", "Red", "Alpha"]);
        yield return new("TwoGreyBands", InfoOf(2, "Gray", "Gray"), 2, false, ["Gray", "Gray_2", "alpha"]);
        yield return new("NamesThatAreNotNames", InfoOf(2, "Red edge", "NIR (840 nm)"), 2, false,
            ["Red_edge", "NIR__840_nm_", "alpha"]);
    }

    private static WcsRaster NewWorld(RasterCase raster)
    {
        var world = new OgcContractWorld();
        world.Wrapper.Setup(w => w.GetRasterInfo(It.IsAny<string>())).Returns(raster.Info);
        return new WcsRaster(world, raster);
    }

    private sealed record WcsRaster(OgcContractWorld World, RasterCase Raster)
    {
        public Registry.Web.Services.Managers.WcsManager Wcs => World.Wcs(maxPixels: 16384);
    }

    private static QueryCollection Query(params (string Key, string Value)[] pairs) =>
        new(pairs.GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new StringValues(g.Select(p => p.Value).ToArray()),
                StringComparer.OrdinalIgnoreCase));

    // A GetCoverage of the whole coverage in GeoTIFF, with the band subset of the version when there are names
    private static QueryCollection GetCoverage(string version, params string[] subset)
    {
        var names = string.Join(",", subset);
        return version switch
        {
            "2.0.1" => Query([("COVERAGEID", Layer), ("FORMAT", "image/tiff"), .. Pairs("RANGESUBSET", names)]),
            "1.1.1" => Query([("Identifier", Layer), ("FORMAT", "image/tiff"),
                ("BoundingBox", "10,40,11,41,urn:ogc:def:crs:EPSG::4326"),
                .. Pairs("RangeSubset", subset.Length == 0 ? "" : $"bands[band[{names}]]")]),
            _ => Query([("COVERAGE", Layer), ("FORMAT", "GeoTIFF"), ("CRS", "EPSG:4326"), ("BBOX", "10,40,11,41"),
                .. Pairs("BANDS", names)])
        };
    }

    private static (string, string)[] Pairs(string key, string value) => value.Length == 0 ? [] : [(key, value)];

    // The names the DescribeCoverage of the version gives the bands of the coverage, in order
    private static IReadOnlyList<string> DescribedBands(string version, string xml)
    {
        var document = XDocument.Parse(xml);
        IEnumerable<XElement> Elements(string name) => document.Descendants().Where(e => e.Name.LocalName == name);
        return version switch
        {
            "2.0.1" => [.. Elements("field").Select(e => (string)e.Attribute("name")!)],
            "1.1.1" => [.. Elements("Axis").Single().Descendants().Where(e => e.Name.LocalName == "Key")
                .Select(e => e.Value)],
            _ => [.. Elements("axisDescription").Single().Descendants().Where(e => e.Name.LocalName == "singleValue")
                .Select(e => e.Value)]
        };
    }

    // The bands libddb gives the GeoTIFF of a region: the bands asked for, else every band and an alpha band of its own
    // when the raster has none
    private static int GeoTiffBands(RasterCase raster, int[]? requested) =>
        requested?.Length ?? raster.RasterBands + (raster.HasAlpha ? 0 : 1);

    private static int[]? RenderedBands(OgcContractWorld world) =>
        world.Wrapper.Invocations.Single(i => i.Method.Name == "RenderRasterRegion").Arguments[6] as int[];

    // ---- DescribeCoverage and GetCoverage agree on the bands ----

    [Test]
    public async Task DescribeCoverage_ListsTheBandsOfTheGeoTiffGetCoverageAnswers(
        [ValueSource(nameof(Rasters))] RasterCase raster, [ValueSource(nameof(Versions))] string version)
    {
        var w = NewWorld(raster);

        var described = DescribedBands(version, await w.Wcs.DescribeCoverageAsync("org", "ds", version, Layer));
        await w.Wcs.GetCoverageAsync("org", "ds", version, GetCoverage(version));

        described.Count.ShouldBe(GeoTiffBands(raster, RenderedBands(w.World)),
            "a client counts the bands it was told, and refuses an answer with another number");
        described.ShouldBe(raster.Described);
    }

    [Test]
    public async Task EveryNameDescribeCoverageGives_IsAcceptedByTheBandSubsetOfTheSameVersion(
        [ValueSource(nameof(Rasters))] RasterCase raster, [ValueSource(nameof(Versions))] string version)
    {
        var w = NewWorld(raster);
        var described = DescribedBands(version, await w.Wcs.DescribeCoverageAsync("org", "ds", version, Layer));

        for (var i = 0; i < described.Count; i++)
        {
            var isAddedAlpha = !raster.HasAlpha && i == raster.RasterBands;
            var world = NewWorld(raster);
            var request = world.Wcs.GetCoverageAsync("org", "ds", version, GetCoverage(version, described[i]));

            if (isAddedAlpha)
            {
                // The render cannot give the alpha band it adds on its own: it comes with the other bands
                var ex = await Should.ThrowAsync<OgcException>(() => request);
                ex.Code.ShouldBe("InvalidParameterValue");
                ex.Message.ShouldContain("alpha");
                continue;
            }

            await request;
            RenderedBands(world.World).ShouldBe([i + 1], $"'{described[i]}' is band {i + 1}");
        }
    }

    [Test]
    public async Task AllTheNamesDescribeCoverageGives_AreTheWholeCoverage(
        [ValueSource(nameof(Rasters))] RasterCase raster, [ValueSource(nameof(Versions))] string version)
    {
        var w = NewWorld(raster);
        var described = DescribedBands(version, await w.Wcs.DescribeCoverageAsync("org", "ds", version, Layer));

        await w.Wcs.GetCoverageAsync("org", "ds", version, GetCoverage(version, [.. described]));

        // The alpha band that is added comes with a request without a band list; the others are the bands asked for
        var bands = RenderedBands(w.World);
        if (raster.HasAlpha) bands.ShouldBe(Enumerable.Range(1, raster.RasterBands).ToArray());
        else bands.ShouldBeNull();
        GeoTiffBands(raster, bands).ShouldBe(described.Count);
    }

    [Test]
    public async Task ABandSubsetWithTheAddedAlphaBandAndNotEveryBand_IsRefused([ValueSource(nameof(Versions))] string version)
    {
        var raster = Rasters().Single(r => r.Name == "RGB");
        var w = NewWorld(raster);

        var ex = await Should.ThrowAsync<OgcException>(() =>
            w.Wcs.GetCoverageAsync("org", "ds", version, GetCoverage(version, "Blue", "alpha")));

        ex.Code.ShouldBe("InvalidParameterValue");
        w.World.Wrapper.Verify(x => x.RenderRasterRegion(It.IsAny<string>(), It.IsAny<double[]>(), It.IsAny<string>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int[]?>(), It.IsAny<string?>(),
            It.IsAny<uint?>()), Times.Never);
    }

    [Test]
    public async Task ABandIsStillFoundByTheNameOfTheRaster_AndInAnyCase([ValueSource(nameof(Versions))] string version)
    {
        var raster = Rasters().Single(r => r.Name == "NamesThatAreNotNames");
        var w = NewWorld(raster);

        await w.Wcs.GetCoverageAsync("org", "ds", version, GetCoverage(version, "nir (840 nm)", "RED_EDGE"));

        RenderedBands(w.World).ShouldBe([2, 1]);
    }

    // ---- WCS 1.1 RangeSubset: the field DescribeCoverage gives, with the axis of the bands ----

    [TestCase("bands")]
    [TestCase("bands:nearest")]
    public async Task Wcs11_TheFieldAlone_IsTheWholeCoverage(string subset)
    {
        var w = NewWorld(Rasters().Single(r => r.Name == "RGB"));
        var query = Query(("Identifier", Layer), ("FORMAT", "image/tiff"),
            ("BoundingBox", "10,40,11,41,urn:ogc:def:crs:OGC:1.3:CRS84"), ("RangeSubset", subset));

        await w.Wcs.GetCoverageAsync("org", "ds", "1.1.1", query);

        RenderedBands(w.World).ShouldBeNull("the render answers every band and its own alpha band");
    }

    [TestCase("bands:nearest[band[Red,Blue]]", new[] { 1, 3 })]
    [TestCase("bands[band[2]]", new[] { 2 })]
    [TestCase("Blue:nearest", new[] { 3 })]
    [TestCase("Red;Blue", new[] { 1, 3 })]
    public async Task Wcs11_TheKeysOfTheAxis_AndTheNamesOfTheBands_PickBands(string subset, int[] expected)
    {
        var w = NewWorld(Rasters().Single(r => r.Name == "RGB"));
        var query = Query(("Identifier", Layer), ("FORMAT", "image/tiff"),
            ("BoundingBox", "10,40,11,41,urn:ogc:def:crs:OGC:1.3:CRS84"), ("RangeSubset", subset));

        await w.Wcs.GetCoverageAsync("org", "ds", "1.1.1", query);

        RenderedBands(w.World).ShouldBe(expected);
    }

    [TestCase("bands[color[Red]]")]
    [TestCase("bands[band[Red]")]
    [TestCase("bands[Red]")]
    public async Task Wcs11_AnAxisThatIsNotOfTheCoverage_OrAMalformedSubset_IsRefused(string subset)
    {
        var w = NewWorld(Rasters().Single(r => r.Name == "RGB"));
        var query = Query(("Identifier", Layer), ("FORMAT", "image/tiff"),
            ("BoundingBox", "10,40,11,41,urn:ogc:def:crs:OGC:1.3:CRS84"), ("RangeSubset", subset));

        var ex = await Should.ThrowAsync<OgcException>(() => w.Wcs.GetCoverageAsync("org", "ds", "1.1.1", query));

        ex.Code.ShouldBe("InvalidParameterValue");
    }

    [Test]
    public async Task ANameThatIsNotABand_IsStillNoSuchField([ValueSource(nameof(Versions))] string version)
    {
        var w = NewWorld(Rasters().Single(r => r.Name == "RGB"));

        var ex = await Should.ThrowAsync<OgcException>(() =>
            w.Wcs.GetCoverageAsync("org", "ds", version, GetCoverage(version, "Thermal")));

        ex.Code.ShouldBe("NoSuchField");
        ex.HttpStatusCode.ShouldBe(404);
    }

    // ---- A raster that cannot be read is not described with a guess ----

    [Test]
    public async Task DescribeCoverage_OfARasterThatCannotBeRead_Fails_AsTheReadDoes([ValueSource(nameof(Versions))] string version)
    {
        var world = new OgcContractWorld();
        world.Wrapper.Setup(w => w.GetRasterInfo(It.IsAny<string>())).Throws(new DdbException("not a raster"));

        await Should.ThrowAsync<DdbException>(() => world.Wcs().DescribeCoverageAsync("org", "ds", version, Layer));
    }

    [TestCase("{}")]
    [TestCase("{\"width\":100,\"height\":100,\"bandCount\":3}")]
    [TestCase("{\"bandCount\":3,\"bands\":[{\"name\":\"Red\"}]}")]
    public async Task DescribeCoverage_OfARasterWhoseReadSaysNoBands_IsRefused_NotGuessed(string info)
    {
        foreach (var version in Versions)
        {
            var world = new OgcContractWorld();
            world.Wrapper.Setup(w => w.GetRasterInfo(It.IsAny<string>())).Returns(info);

            var ex = await Should.ThrowAsync<OgcException>(() =>
                world.Wcs().DescribeCoverageAsync("org", "ds", version, Layer));

            ex.Code.ShouldBe("NoApplicableCode", version);
            ex.HttpStatusCode.ShouldBe(503, version);
        }
    }

    [Test]
    public async Task GetCoverage_OfARasterWhoseReadFails_StillRenders_AsItAlwaysDid([ValueSource(nameof(Versions))] string version)
    {
        var world = new OgcContractWorld();
        world.Wrapper.Setup(w => w.GetRasterInfo(It.IsAny<string>())).Throws(new DdbException("not a raster"));

        await world.Wcs().GetCoverageAsync("org", "ds", version, GetCoverage(version));

        RenderedBands(world).ShouldBeNull();
    }
}
