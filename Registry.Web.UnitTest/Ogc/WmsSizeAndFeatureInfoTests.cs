using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Web.Controllers.Ogc;
using Registry.Web.Exceptions;
using Registry.Web.Utilities.Ogc;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// A WMS image has the size the client asks or none: a WIDTH or HEIGHT below 1 or above the limit is refused (400),
/// and GetCapabilities states the limit (MaxWidth, MaxHeight). Before, WIDTH=0 drew a 1-pixel image and WIDTH=100000
/// one of 4096 pixels, with a 200. GetFeatureInfo answers the formats GetCapabilities lists, and an XML format as XML
/// that GIS clients read as a feature of the point (it was the JSON text escaped inside one element).
/// </summary>
[TestFixture]
public class WmsSizeAndFeatureInfoTests
{
    private const string Layer = OgcContractWorld.Layer;

    // libddb's answer at a point: three bands, the last without data there
    private const string PointJson =
        "{\"bands\":[{\"value\":115.0},{\"value\":133.5,\"nodata\":0.0},{\"value\":null}],\"lat\":40.495,\"lon\":10.505,\"pixel\":[3200,2534]}";

    private static async Task<IActionResult> Wms(OgcContractWorld world, string query)
    {
        world.Http.Request.QueryString = new QueryString(query);
        var controller = new WmsController(world.Wms())
        {
            ControllerContext = new ControllerContext { HttpContext = world.Http }
        };
        return await controller.Kvp(OgcContractWorld.Org, OgcContractWorld.Ds, CancellationToken.None);
    }

    private static string GetMap(string width, string height) =>
        $"?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&LAYERS={Layer}&STYLES=&FORMAT=image/png&CRS=EPSG:4326" +
        $"&BBOX=40.3,10.4,40.45,10.6&WIDTH={width}&HEIGHT={height}";

    private static string GetFeatureInfo(string infoFormat, string width = "100") =>
        $"?SERVICE=WMS&REQUEST=GetFeatureInfo&VERSION=1.3.0&QUERY_LAYERS={Layer}&LAYERS={Layer}&CRS=CRS:84" +
        $"&BBOX=10,40,11,41&WIDTH={width}&HEIGHT=100&I=50&J=50&INFO_FORMAT={Uri.EscapeDataString(infoFormat)}";

    [TestCase("0", "256", "WIDTH")]
    [TestCase("-5", "256", "WIDTH")]
    [TestCase("4097", "256", "WIDTH")]
    [TestCase("100000", "256", "WIDTH")]
    [TestCase("256", "0", "HEIGHT")]
    [TestCase("256", "5000", "HEIGHT")]
    public async Task ASizeOutsideTheLimit_IsRefused_NotDrawnAtAnotherSize(string width, string height, string locator)
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => Wms(world, GetMap(width, height)));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Locator.ShouldBe(locator);
        ex.Message.ShouldBe($"{locator} must be in [1,4096]");
        world.Wrapper.Invocations.ShouldNotContain(i => i.Method.Name.StartsWith("Render", StringComparison.Ordinal));
    }

    [TestCase("1", "1")]
    [TestCase("4096", "4096")]
    public async Task ASizeAtTheLimit_IsDrawn(string width, string height)
    {
        var world = new OgcContractWorld();

        var image = await Wms(world, GetMap(width, height));

        image.ShouldBeOfType<FileContentResult>();
        var call = world.Wrapper.Invocations.Single(i => i.Method.Name == nameof(IDdbWrapper.RenderRasterRegion));
        call.Arguments[3].ShouldBe(int.Parse(width, System.Globalization.CultureInfo.InvariantCulture));
        call.Arguments[4].ShouldBe(int.Parse(height, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Test]
    public async Task AGetFeatureInfoOfASizeOutsideTheLimit_IsRefused()
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => Wms(world, GetFeatureInfo("application/json", "0")));

        ex.Locator.ShouldBe("WIDTH");
        world.Wrapper.Verify(w => w.QueryRasterPoint(It.IsAny<string>(), It.IsAny<double>(), It.IsAny<double>(),
            It.IsAny<string?>()), Times.Never);
    }

    [Test]
    public async Task Capabilities130_StateTheLargestImage_And111HasNoElementForIt()
    {
        var world = new OgcContractWorld();

        var v130 = XDocument.Parse(await world.Wms().GetCapabilitiesAsync(OgcContractWorld.Org, OgcContractWorld.Ds, "1.3.0"));
        var v111 = XDocument.Parse(await world.Wms().GetCapabilitiesAsync(OgcContractWorld.Org, OgcContractWorld.Ds, "1.1.1"));

        XNamespace wms = OgcNamespaces.Wms;
        var service = v130.Root!.Element(wms + "Service")!;
        service.Element(wms + "MaxWidth")!.Value.ShouldBe("4096");
        service.Element(wms + "MaxHeight")!.Value.ShouldBe("4096");
        v111.Descendants().ShouldNotContain(e => e.Name.LocalName == "MaxWidth" || e.Name.LocalName == "MaxHeight");
    }

    [Test]
    public async Task Capabilities_ListEveryFeatureInfoFormat_AndEachIsAnswered()
    {
        var world = new OgcContractWorld();
        world.Wrapper.Setup(w => w.QueryRasterPoint(It.IsAny<string>(), It.IsAny<double>(), It.IsAny<double>(),
            It.IsAny<string?>())).Returns(PointJson);

        var caps = XDocument.Parse(await world.Wms().GetCapabilitiesAsync(OgcContractWorld.Org, OgcContractWorld.Ds, "1.3.0"));
        var listed = caps.Descendants().Single(e => e.Name.LocalName == "GetFeatureInfo")
            .Elements().Where(e => e.Name.LocalName == "Format").Select(e => e.Value).ToArray();

        listed.ShouldBe(WmsValidator.SupportedInfoFormats);
        foreach (var format in listed)
        {
            var answer = (await Wms(world, GetFeatureInfo(format))).ShouldBeOfType<ContentResult>();
            answer.ContentType.ShouldBe(format);
            answer.Content.ShouldNotBeNullOrEmpty(format);
        }
    }

    [TestCase("text/xml")]
    [TestCase("application/xml")]
    [SetCulture("it-IT")]
    public async Task AFeatureInfoInXml_IsAGmlFeatureOfThePoint(string format)
    {
        var world = new OgcContractWorld();
        world.Wrapper.Setup(w => w.QueryRasterPoint(It.IsAny<string>(), It.IsAny<double>(), It.IsAny<double>(),
            It.IsAny<string?>())).Returns(PointJson);

        var answer = (await Wms(world, GetFeatureInfo(format))).ShouldBeOfType<ContentResult>().Content!;

        var root = XDocument.Parse(answer).Root!;
        root.Name.ShouldBe(XName.Get("FeatureCollection", "http://www.opengis.net/wfs"));
        var feature = root.Element(XName.Get("featureMember", "http://www.opengis.net/gml"))!.Elements().Single();
        feature.Name.ShouldBe(XName.Get("pixel", OgcNamespaces.Ddb));
        feature.Elements().Select(e => (e.Name.LocalName, e.Value)).ShouldBe(new[]
        {
            ("layer", Layer), ("lon", "10.505"), ("lat", "40.495"), ("pixelX", "3200"), ("pixelY", "2534"),
            ("band_1", "115"), ("band_2", "133.5")
        });
        answer.ShouldNotContain("&quot;");
    }

    [Test]
    public async Task AFeatureInfoInJson_IsLibddbsAnswer()
    {
        var world = new OgcContractWorld();
        world.Wrapper.Setup(w => w.QueryRasterPoint(It.IsAny<string>(), It.IsAny<double>(), It.IsAny<double>(),
            It.IsAny<string?>())).Returns(PointJson);

        var answer = (await Wms(world, GetFeatureInfo("application/json"))).ShouldBeOfType<ContentResult>();

        answer.Content.ShouldBe(PointJson);
    }
}
