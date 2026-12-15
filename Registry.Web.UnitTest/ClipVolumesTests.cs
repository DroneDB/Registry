using System;
using System.Linq;
using System.Text.Json;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.HeavyTasks.Tools;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The clip volumes of a point cloud clip request, which both clip tools read through <see cref="ClipVolumes"/>: what is
/// accepted, and, for what is not, the member of <c>params</c> the 400 names (the box index counted from 0).
/// </summary>
[TestFixture]
public class ClipVolumesTests
{
    private const string Box = """{"center":[1.5,2,3],"axes":[[4,0,0],[0,5,0],[0,0,6]]}""";

    private static ClipVolumes Parse(string json) => ClipVolumes.Parse(new ToolParameters(JsonDocument.Parse(json).RootElement));

    private static string Boxes(params string[] boxes) => "[" + string.Join(",", boxes) + "]";

    [Test]
    public void ABox_IsReadAsSent_AndMatchDefaultsToAny()
    {
        var volumes = Parse($$"""{"keep":"outside","boxes":[{{Box}}]}""");

        volumes.Keep.ShouldBe("outside");
        volumes.Match.ShouldBe("any");
        var box = volumes.Boxes.ShouldHaveSingleItem();
        box.Center.ShouldBe([1.5, 2, 3]);
        box.Axes.Select(a => a.ToArray()).ToArray().ShouldBe([[4, 0, 0], [0, 5, 0], [0, 0, 6]]);
        volumes.ToOptions(overwrite: true, maxBytes: 7).ShouldBe(
            new PointCloudClipOptions("outside", "any", volumes.Boxes, true, 7));
    }

    // A box turned by 30 degrees, and one whose edges are at a right angle within the tolerance
    [TestCase("[[3.4641016151377544,2,0],[-1,1.7320508075688772,0],[0,0,3]]")]
    [TestCase("[[1000000,0,0],[0.5,2000000,0],[0,0,1]]")]
    [TestCase("[[1e-6,0,0],[0,1e-6,0],[0,0,1e-6]]")]
    public void ABoxWhoseEdgesAreAtRightAngles_IsAccepted(string axes)
    {
        Parse($$"""{"keep":"inside","match":"all","boxes":[{"center":[0,0,0],"axes":{{axes}}}]}""")
            .Match.ShouldBe("all");
    }

    [Test]
    public void SixtyFourBoxes_AreAccepted()
    {
        Parse($$"""{"keep":"inside","boxes":{{Boxes(Enumerable.Repeat(Box, 64).ToArray())}}}""").Boxes.Count.ShouldBe(64);
    }

    // The key of the 400 is the path of the member in params
    [TestCase("""{"boxes":[BOX]}""", "keep")]
    [TestCase("""{"keep":"sideways","boxes":[BOX]}""", "keep")]
    [TestCase("""{"keep":5,"boxes":[BOX]}""", "keep")]
    [TestCase("""{"keep":"inside","match":"some","boxes":[BOX]}""", "match")]
    [TestCase("""{"keep":"inside","match":true,"boxes":[BOX]}""", "match")]
    [TestCase("""{"keep":"inside"}""", "boxes")]
    [TestCase("""{"keep":"inside","boxes":null}""", "boxes")]
    [TestCase("""{"keep":"inside","boxes":[]}""", "boxes")]
    [TestCase("""{"keep":"inside","boxes":{}}""", "boxes")]
    [TestCase("""{"keep":"inside","boxes":[5]}""", "boxes[0]")]
    [TestCase("""{"keep":"inside","boxes":[BOX,{"axes":[[4,0,0],[0,5,0],[0,0,6]]}]}""", "boxes[1].center")]
    [TestCase("""{"keep":"inside","boxes":[{"center":[1,2],"axes":[[4,0,0],[0,5,0],[0,0,6]]}]}""", "boxes[0].center")]
    [TestCase("""{"keep":"inside","boxes":[{"center":[1,"2",3],"axes":[[4,0,0],[0,5,0],[0,0,6]]}]}""", "boxes[0].center")]
    [TestCase("""{"keep":"inside","boxes":[{"center":[1,2,1e999],"axes":[[4,0,0],[0,5,0],[0,0,6]]}]}""", "boxes[0].center")]
    [TestCase("""{"keep":"inside","boxes":[{"center":[1,2,3]}]}""", "boxes[0].axes")]
    [TestCase("""{"keep":"inside","boxes":[{"center":[1,2,3],"axes":[[4,0,0],[0,5,0]]}]}""", "boxes[0].axes")]
    [TestCase("""{"keep":"inside","boxes":[{"center":[1,2,3],"axes":[[4,0,0],[0,5,0],[0,0,null]]}]}""", "boxes[0].axes")]
    [TestCase("""{"keep":"inside","boxes":[{"center":[1,2,3],"axes":[[4,0,0],[0,5,0],[0,0,0]]}]}""", "boxes[0].axes")]
    [TestCase("""{"keep":"inside","boxes":[{"center":[1,2,3],"axes":[[4,0,0],[1,5,0],[0,0,6]]}]}""", "boxes[0].axes")]
    [TestCase("""{"keep":"inside","boxes":[{"center":[1,2,3],"axes":[[1e200,0,0],[0,5,0],[0,0,6]]}]}""", "boxes[0].axes")]
    [TestCase("""{"keep":"inside","boxes":[BOX,{"center":[1,2,3],"axes":[[4,0,0],[0,0,0],[0,0,6]]}]}""", "boxes[1].axes")]
    public void ARuleThatIsBroken_Is400AtItsMember(string json, string key)
    {
        var ex = Should.Throw<InvalidFieldException>(() => Parse(json.Replace("BOX", Box)));

        ex.StatusCode.ShouldBe(400);
        ex.Field.ShouldBe(key);
        ex.FieldErrors!.Keys.ShouldBe([key]);
    }

    [Test]
    public void MoreThanSixtyFourBoxes_Are400AtBoxes()
    {
        var json = $$"""{"keep":"inside","boxes":{{Boxes(Enumerable.Repeat(Box, 65).ToArray())}}}""";

        Should.Throw<InvalidFieldException>(() => Parse(json)).Field.ShouldBe("boxes");
    }
}
