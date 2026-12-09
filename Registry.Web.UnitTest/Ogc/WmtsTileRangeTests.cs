using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using NUnit.Framework;
using Registry.Web.Exceptions;
using Registry.Web.Utilities.Ogc;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// A WMTS GetTile names a tile of the matrix set GetCapabilities lists (GoogleMapsCompatible, matrices 0 to 18, a matrix
/// of 2^z by 2^z tiles), or it is refused with the exception OGC 07-057r7 gives: a TileMatrix that is not one of the set
/// is InvalidParameterValue, a TileRow or TileCol outside its matrix TileOutOfRange, each with its locator. A TileMatrix
/// of 19, 25 or 99 was served as a transparent tile (200). A tile of the matrix without data stays a transparent tile.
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
