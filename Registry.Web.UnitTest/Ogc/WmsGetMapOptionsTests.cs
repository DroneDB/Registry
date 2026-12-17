using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;
using Registry.Web.Controllers.Ogc;
using Registry.Web.Exceptions;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// The TRANSPARENT and BGCOLOR of a GetMap are read as WMS 1.3.0 defines them: TRUE or FALSE in any case, and a colour as
/// 0xRRGGBB. A value that is neither is refused with InvalidParameterValue naming the parameter, before anything is
/// drawn: <c>TRANSPARENT=maybe</c> and <c>BGCOLOR=zz</c> were answered with a map, as if the parameter had been left out.
/// </summary>
[TestFixture]
public class WmsGetMapOptionsTests
{
    private const string Layer = OgcContractWorld.Layer;

    private const string GetMap =
        "?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&LAYERS=" + Layer + "&STYLES=&FORMAT=image/png&CRS=EPSG:4326" +
        "&BBOX=40.3,10.4,40.45,10.6&WIDTH=64&HEIGHT=64";

    private static async Task<IActionResult> Wms(OgcContractWorld world, string query)
    {
        world.Http.Request.QueryString = new QueryString(query);
        var controller = new WmsController(world.Wms())
        {
            ControllerContext = new ControllerContext { HttpContext = world.Http }
        };
        return await controller.Kvp(OgcContractWorld.Org, OgcContractWorld.Ds, CancellationToken.None);
    }

    private static void ShouldHaveDrawnNothing(OgcContractWorld world) =>
        world.Wrapper.Invocations.ShouldNotContain(i => i.Method.Name.StartsWith("Render", StringComparison.Ordinal));

    [TestCase("TRANSPARENT=maybe", "TRANSPARENT")]
    [TestCase("TRANSPARENT=1", "TRANSPARENT")]
    [TestCase("TRANSPARENT=yes", "TRANSPARENT")]
    [TestCase("BGCOLOR=zz", "BGCOLOR")]
    [TestCase("BGCOLOR=FFFFFF", "BGCOLOR")]
    [TestCase("BGCOLOR=0xFFF", "BGCOLOR")]
    [TestCase("BGCOLOR=0xGGGGGG", "BGCOLOR")]
    [TestCase("TRANSPARENT=", "TRANSPARENT")]
    [TestCase("BGCOLOR=", "BGCOLOR")]
    public async Task AValueThatIsNotOneOfTheParameter_IsRefusedNamingIt_AndNothingIsDrawn(string option, string locator)
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => Wms(world, GetMap + "&" + option));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Locator.ShouldBe(locator);
        ShouldHaveDrawnNothing(world);
    }

    [TestCase("TRANSPARENT=TRUE")]
    [TestCase("TRANSPARENT=true")]
    [TestCase("TRANSPARENT=False")]
    [TestCase("BGCOLOR=0xFF0000")]
    [TestCase("BGCOLOR=0x00ff7f&TRANSPARENT=FALSE")]
    [TestCase("")]
    public async Task AValidValue_IsDrawn(string option)
    {
        var world = new OgcContractWorld();

        (await Wms(world, GetMap + (option.Length > 0 ? "&" + option : ""))).ShouldBeOfType<FileContentResult>();

        world.Wrapper.Invocations.Count(i => i.Method.Name == "RenderRasterRegion").ShouldBe(1);
    }
}
