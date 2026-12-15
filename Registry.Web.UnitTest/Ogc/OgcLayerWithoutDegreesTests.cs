using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Managers.Wfs;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// A shapefile whose .prj is gone is built as WGS 84 with its projected coordinates, so its layer says its extent is
/// 503358 5026278 521531 5042562 degrees. No capabilities document or collection gives such a layer a WGS84 box in
/// metres (QGIS zoomed to a box that is 500,000 degrees wide): the layer is still served, without a box, in every
/// service.
/// </summary>
[TestFixture]
public class OgcLayerWithoutDegreesTests
{
    private const string Vector = "A010101.shp";

    // The entry has no footprint in the index either, as after the .prj is deleted
    private static OgcContractWorld World(string extent)
    {
        var world = new OgcContractWorld(null, [Vector], footprint: false);
        world.Wrapper.Setup(w => w.DescribeVector($"/data/hash-{Vector}.gpkg")).Returns(
            "{\"layers\":[{\"name\":\"A010101\",\"geometryType\":\"Polygon\",\"srs\":\"EPSG:4326\"," +
            $"\"extent\":{extent}}}]}}");
        return world;
    }

    private static XDocument WfsCapabilities(OgcContractWorld world)
    {
        var wfs = new WfsManager(world.Scopes.Add(new WfsCapabilities(world.Dependencies)), null!, null!);
        return XDocument.Parse(wfs.GetCapabilitiesAsync(OgcContractWorld.Org, OgcContractWorld.Ds).GetAwaiter().GetResult());
    }

    [Test]
    public void WfsCapabilities_ListTheLayerWithoutAWgs84BoundingBox_WhenItsExtentIsInMetres()
    {
        var caps = WfsCapabilities(World("[503358.69,5026278.45,521531.92,5042562.07]"));

        caps.Descendants().Where(e => e.Name.LocalName == "FeatureType").ShouldHaveSingleItem()
            .Elements().Single(e => e.Name.LocalName == "Name").Value.ShouldContain("A010101");
        caps.Descendants().ShouldNotContain(e => e.Name.LocalName == "WGS84BoundingBox");
    }

    [Test]
    public void WfsCapabilities_KeepTheBoxOfALayerInDegrees()
    {
        var world = World("[9.1,45.4,9.2,45.5]");
        var caps = WfsCapabilities(world);

        var box = caps.Descendants().Single(e => e.Name.LocalName == "WGS84BoundingBox");
        box.Elements().Single(e => e.Name.LocalName == "LowerCorner").Value.ShouldBe("9.1 45.4");
        box.Elements().Single(e => e.Name.LocalName == "UpperCorner").Value.ShouldBe("9.2 45.5");
    }

    [Test]
    public async Task OgcApiCollection_OfTheLayer_HasNoSpatialExtent()
    {
        var world = World("[503358.69,5026278.45,521531.92,5042562.07]");
        var features = new OgcApiFeaturesManager(world.Dependencies, NullLogger<OgcApiFeaturesManager>.Instance);

        var collections = await features.GetCollectionsAsync(OgcContractWorld.Org, OgcContractWorld.Ds,
            "https://registry.test/orgs/org/ds/ds/ogcapi");

        var collection = collections.Collections.ShouldHaveSingleItem();
        collection.Extent.ShouldBeNull();
        collection.Title.ShouldBe($"{Vector}:A010101");
    }
}
