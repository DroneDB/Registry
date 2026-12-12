using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;
using Registry.Web.Controllers.Ogc;
using Registry.Web.Exceptions;
using Registry.Web.Utilities.Ogc;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// A WMTS GetTile names a tile of the matrix set GetCapabilities lists (GoogleMapsCompatible, matrices 0 to 18, a matrix
/// of 2^z by 2^z tiles), or it is refused with the exception OGC 07-057r7 gives: a TileMatrix that is not one of the set
/// is InvalidParameterValue, a TileRow or TileCol outside its matrix TileOutOfRange, each with its locator. A TileMatrix
/// of 19, 25 or 99 was served as a transparent tile (200). A tile of the matrix without data stays a transparent tile.
/// The matrix is checked before the row and the column, whose range is the matrix's: a KVP GetTile of a TileMatrix of 99
/// with the row and the column of a tile of that matrix (numbers above any integer) was refused for its TILEROW.
/// </summary>
[TestFixture]
public class WmtsTileRangeTests
{
    private const string Org = OgcContractWorld.Org;
    private const string Ds = OgcContractWorld.Ds;
    private const string Layer = OgcContractWorld.Layer;

    private static Task<byte[]> TileAsync(OgcContractWorld world, int z, int x, int y) =>
        world.Wmts().GetTileAsync(Org, Ds, Layer, "default", WmtsConformance.DefaultTileMatrixSet, z, x, y,
            "image/png");

    [TestCase(19)]
    [TestCase(25)]
    [TestCase(99)]
    [TestCase(-1)]
    public async Task ATileMatrixOutsideTheSet_IsInvalidParameterValue(int z)
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => TileAsync(world, z, 0, 0));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Locator.ShouldBe("tileMatrix");
        world.Ddb.Invocations.ShouldNotContain(i => i.Method.Name == "GenerateTile");
    }

    // A GetTile in KVP through the controller, as a client sends it
    private static async Task<IActionResult> KvpTileAsync(OgcContractWorld world, string z, string row, string col)
    {
        world.Http.Request.QueryString = new QueryString(
            $"?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER={Uri.EscapeDataString(Layer)}&STYLE=default" +
            $"&FORMAT=image/png&TILEMATRIXSET={WmtsConformance.DefaultTileMatrixSet}&TILEMATRIX={z}&TILEROW={row}&TILECOL={col}");
        var controller = new WmtsController(world.Wmts())
        {
            ControllerContext = new ControllerContext { HttpContext = world.Http }
        };
        return await controller.Kvp(Org, Ds, CancellationToken.None);
    }

    // The row and the column of the tile over 46.84 N, 91.99 W in the matrix of 99 (2^99 tiles a side), and in that of 25
    [TestCase("99", "223338721202826064362635001856", "154945813178813317404239593472")]
    [TestCase("99", "0", "0")]
    [TestCase("25", "11823453", "8202763")]
    [TestCase("19", "-1", "0")]
    [TestCase("-1", "0", "0")]
    public async Task AKvpTileMatrixOutsideTheSet_IsRefusedForTheMatrix_WhateverItsRowAndColumn(string z, string row,
        string col)
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => KvpTileAsync(world, z, row, col));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Locator.ShouldBe("tileMatrix");
        world.Ddb.Invocations.ShouldNotContain(i => i.Method.Name == "GenerateTile");
    }

    [TestCase("3", "8", "0", "TileOutOfRange", "tileRow")]
    [TestCase("3", "0", "8", "TileOutOfRange", "tileCol")]
    [TestCase("3", "223338721202826064362635001856", "0", "InvalidParameterValue", "tileRow")]
    public async Task AKvpRowOrColumnOfAMatrixOfTheSet_IsRefusedForItself(string z, string row, string col, string code,
        string locator)
    {
        var ex = await Should.ThrowAsync<OgcException>(() => KvpTileAsync(new OgcContractWorld(), z, row, col));

        ex.Code.ShouldBe(code);
        ex.Locator.ShouldBe(locator);
    }

    [Test]
    public async Task AKvpTileOfTheSet_IsServed()
    {
        var file = (await KvpTileAsync(new OgcContractWorld(), "3", "2", "1")).ShouldBeOfType<FileContentResult>();

        file.ContentType.ShouldBe("image/png");
    }

    // A RESTful GetTile checks the matrix first too; its route takes integers, so a row of 2^98 names no tile at all (404)
    [Test]
    public async Task ARestfulTileMatrixOutsideTheSet_IsRefusedForTheMatrix_WithARowOfThatMatrix()
    {
        var world = new OgcContractWorld();
        var controller = new WmtsController(world.Wmts());

        var ex = await Should.ThrowAsync<OgcException>(() => controller.Restful(Org, Ds, Layer, "default",
            WmtsConformance.DefaultTileMatrixSet, 31, int.MaxValue, int.MaxValue, "png", CancellationToken.None));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.Locator.ShouldBe("tileMatrix");
    }

    [TestCase(3, 8, 0, "tileCol")]
    [TestCase(3, 0, 8, "tileRow")]
    [TestCase(0, 1, 0, "tileCol")]
    [TestCase(18, 262144, 0, "tileCol")]
    [TestCase(5, 0, -1, "tileRow")]
    public async Task ARowOrColumnOutsideItsMatrix_IsTileOutOfRange(int z, int x, int y, string locator)
    {
        var world = new OgcContractWorld();

        var ex = await Should.ThrowAsync<OgcException>(() => TileAsync(world, z, x, y));

        ex.Code.ShouldBe("TileOutOfRange");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Locator.ShouldBe(locator);
    }

    [TestCase(0, 0, 0)]
    [TestCase(3, 7, 7)]
    [TestCase(18, 262143, 262143)]
    public async Task ATileOfTheSet_IsServed(int z, int x, int y)
    {
        var world = new OgcContractWorld();

        (await TileAsync(world, z, x, y)).ShouldNotBeEmpty();
    }

    [Test]
    public async Task TheMatricesOfGetCapabilities_AreTheOnesGetTileTakes()
    {
        var caps = XDocument.Parse(await new OgcContractWorld().Wmts().GetCapabilitiesAsync(Org, Ds, null, null));

        var matrices = caps.Descendants().Where(e => e.Name.LocalName == "TileMatrix" && e.HasElements)
            .Select(m => m.Elements().First(e => e.Name.LocalName == "Identifier").Value).ToList();
        matrices.First().ShouldBe("0");
        matrices.Last().ShouldBe(WmtsConformance.MaxTileMatrix.ToString(System.Globalization.CultureInfo.InvariantCulture));
        matrices.Count.ShouldBe(19);
    }
}
