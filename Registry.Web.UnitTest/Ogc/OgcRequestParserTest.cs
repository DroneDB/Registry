using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;
using Registry.Web.Exceptions;
using Registry.Web.Utilities.Ogc;
using Shouldly;

namespace Registry.Web.Test.Ogc;

[TestFixture]
public class OgcRequestParserTest
{
    private static QueryCollection Q(params (string key, string value)[] pairs)
    {
        var dict = new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(System.StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in pairs) dict[k] = v;
        return new QueryCollection(dict);
    }

    [Test]
    public void Get_CaseInsensitive()
    {
        var q = Q(("Service", "WMS"));
        OgcRequestParser.Get(q, "service").ShouldBe("WMS");
        OgcRequestParser.Get(q, "SERVICE").ShouldBe("WMS");
        OgcRequestParser.Get(q, "missing").ShouldBeNull();
    }

    [Test]
    public void GetAny_ReturnsFirstAlias()
    {
        var q = Q(("typeNames", "layer1"));
        OgcRequestParser.GetAny(q, "typeName", "typeNames").ShouldBe("layer1");
        OgcRequestParser.GetAny(q, "typeNames", "typeName").ShouldBe("layer1");
    }

    [Test]
    public void GetRequired_Throws_OnMissing()
    {
        var q = Q();
        Should.Throw<OgcException>(() => OgcRequestParser.GetRequired(q, "VERSION"));
    }

    [Test]
    public void GetInt_Defaults_WhenNotNamed()
    {
        var q = Q(("count", "999"));
        OgcRequestParser.GetInt(q, "count", 100, 1, 1000).ShouldBe(999);
        OgcRequestParser.GetInt(q, "missing", 42, 0, 1000).ShouldBe(42);
    }

    // A value out of the range is another request than the client's: refused, never served as the nearest value
    [TestCase("9999", "Parameter 'count' must be in [1,1000]")]
    [TestCase("0", "Parameter 'count' must be in [1,1000]")]
    public void GetInt_OutOfTheRange_IsRefused(string value, string message)
    {
        var ex = Should.Throw<OgcException>(() => OgcRequestParser.GetInt(Q(("count", value)), "count", 100, 1, 1000));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.Locator.ShouldBe("count");
        ex.Message.ShouldBe(message);
    }

    [Test]
    public void GetInt_BelowAMinimumWithoutMaximum_IsRefused() =>
        Should.Throw<OgcException>(() => OgcRequestParser.GetInt(Q(("STARTINDEX", "-1")), "STARTINDEX", 0, 0))
            .Message.ShouldBe("Parameter 'STARTINDEX' must be at least 0");

    // ---- A parameter named with an empty value is refused, one not named is none ----

    [TestCase("")]
    [TestCase(" ")]
    public void GetValue_AnEmptyValue_IsInvalidParameterValue(string value)
    {
        var ex = Should.Throw<OgcException>(() => OgcRequestParser.GetValue(Q(("width", value)), "WIDTH"));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Locator.ShouldBe("WIDTH");
        ex.Message.ShouldBe("Parameter 'WIDTH' has an empty value");
    }

    [Test]
    public void GetValue_NotNamed_IsNull_AndAValue_IsItself()
    {
        OgcRequestParser.GetValue(Q(), "WIDTH").ShouldBeNull();
        OgcRequestParser.GetValue(Q(("Width", "300")), "WIDTH").ShouldBe("300");
    }

    // A key repeated with a value and without one (as the CITE suites send it) is the value
    [Test]
    public void GetValue_RepeatedWithAValue_IsTheValue()
    {
        var q = new QueryCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["WIDTH"] = new(["", "300"]),
            ["width"] = ""
        });

        OgcRequestParser.GetValue(q, "WIDTH").ShouldBe("300");
    }

    [Test]
    public void GetValue_TheLocatorOfTheRefusal_IsTheOneGiven() =>
        Should.Throw<OgcException>(() => OgcRequestParser.GetValue(Q(("RESULTTYPE", "")), "RESULTTYPE", "resultType"))
            .Locator.ShouldBe("resultType");

    [Test]
    public void GetRequiredValue_NotNamedIsMissing_AndEmptyIsInvalid()
    {
        Should.Throw<OgcException>(() => OgcRequestParser.GetRequiredValue(Q(), "BBOX")).Code
            .ShouldBe("MissingParameterValue");
        Should.Throw<OgcException>(() => OgcRequestParser.GetRequiredValue(Q(("BBOX", "")), "BBOX")).Code
            .ShouldBe("InvalidParameterValue");
    }

    [TestCase("")]
    [TestCase(" ")]
    public void GetInt_AnEmptyValue_IsRefused_NotTheDefault(string value) =>
        Should.Throw<OgcException>(() => OgcRequestParser.GetInt(Q(("WIDTH", value)), "WIDTH", 256)).Code
            .ShouldBe("InvalidParameterValue");

    // The keys of the operation keep their reading: without a value there is no operation (MissingParameterValue)
    [Test]
    public void GetRequired_OfAnEmptyRequest_IsMissing() =>
        Should.Throw<OgcException>(() => OgcRequestParser.GetRequired(Q(("REQUEST", "")), "REQUEST")).Code
            .ShouldBe("MissingParameterValue");

    [Test]
    public void GetInt_Invalid_Throws()
    {
        var q = Q(("count", "abc"));
        Should.Throw<OgcException>(() => OgcRequestParser.GetInt(q, "count", 0));
    }

    [Test]
    public void ParseBbox_Wms130_Geographic_SwapsAxes()
    {
        // WMS 1.3.0 EPSG:4326 = lat,lon
        var (bbox, crs) = OgcRequestParser.ParseBbox("44.0,9.0,45.0,10.0", "EPSG:4326", "1.3.0");
        crs.ShouldBe("EPSG:4326");
        bbox[0].ShouldBe(9.0);
        bbox[1].ShouldBe(44.0);
        bbox[2].ShouldBe(10.0);
        bbox[3].ShouldBe(45.0);
    }

    [Test]
    public void ParseBbox_Wms111_NoSwap()
    {
        var (bbox, _) = OgcRequestParser.ParseBbox("9.0,44.0,10.0,45.0", "EPSG:4326", "1.1.1");
        bbox[0].ShouldBe(9.0);
        bbox[1].ShouldBe(44.0);
    }

    [Test]
    public void ParseBbox_Crs84_NeverSwapped()
    {
        var (bbox, crs) = OgcRequestParser.ParseBbox("9.0,44.0,10.0,45.0", "CRS:84", "1.3.0");
        crs.ShouldBe("CRS:84");
        bbox[0].ShouldBe(9.0);
        bbox[1].ShouldBe(44.0);
    }

    [Test]
    public void ParseBbox_FifthValueIsCrs()
    {
        var (_, crs) = OgcRequestParser.ParseBbox("9,44,10,45,EPSG:3857", null, "1.3.0");
        crs.ShouldBe("EPSG:3857");
    }

    [Test]
    public void ParseBbox_Invalid_Throws()
    {
        Should.Throw<OgcException>(() => OgcRequestParser.ParseBbox("9,44,10", null, "1.3.0"));
        Should.Throw<OgcException>(() => OgcRequestParser.ParseBbox("a,b,c,d", null, "1.3.0"));
        Should.Throw<OgcException>(() => OgcRequestParser.ParseBbox("10,45,9,44", null, "1.1.1"));
    }

    [TestCase("NaN,0,1,1")]
    [TestCase("0,NaN,1,1")]
    [TestCase("-Infinity,0,Infinity,1")]
    [TestCase("0,0,1,Infinity")]
    public void ParseBbox_NonFiniteValue_IsRefused(string bbox)
    {
        // "NaN" and "Infinity" parse as numbers, and no min/max comparison with them fails
        var error = Should.Throw<OgcException>(() => OgcRequestParser.ParseBbox(bbox, "EPSG:3857", "1.3.0"));
        error.Code.ShouldBe("InvalidParameterValue");
        error.Locator.ShouldBe("BBOX");
    }

    // The bbox of OGC API - Features: four numbers, or six with heights that are ignored (the features have none)
    [TestCase("10,40,11,41", new[] { 10.0, 40, 11, 41 })]
    [TestCase(" 10 , 40 , 11 , 41 ", new[] { 10.0, 40, 11, 41 })]
    [TestCase("10,40,-5,11,41,500", new[] { 10.0, 40, 11, 41 })]
    [TestCase("-180,-90,180,90", new[] { -180.0, -90, 180, 90 })]
    public void ParseApiBbox_FourOrSixNumbers_IsTheBoxWithoutHeights(string bbox, double[] expected) =>
        OgcRequestParser.ParseApiBbox(bbox).ShouldBe(expected);

    [TestCase("10,40,11", "4 or 6")]
    [TestCase("10,40,11,41,12", "4 or 6")]
    [TestCase("10,40,1,11,41", "4 or 6")]
    [TestCase("10,40,1,11,41,5,7", "4 or 6")]
    [TestCase("a,40,11,41", "'a' is not a finite number")]
    [TestCase("10,40,NaN,41", "'NaN' is not a finite number")]
    [TestCase("10,40,11,41,x,5", "'x' is not a finite number")]
    [TestCase("10,40,0,11,41,Infinity", "'Infinity' is not a finite number")]
    [TestCase("10,41,11,40", "minimum must be below its maximum")]
    [TestCase("10,40,10,41", "minimum must be below its maximum")]
    public void ParseApiBbox_Refused_NamesTheParameter(string bbox, string reason)
    {
        var error = Should.Throw<OgcException>(() => OgcRequestParser.ParseApiBbox(bbox));

        error.Code.ShouldBe("InvalidParameterValue");
        error.HttpStatusCode.ShouldBe(400);
        error.Locator.ShouldBe("bbox");
        error.Message.ShouldContain(reason);
    }

    // A box over the antimeridian is valid in the standard; one feature query selects one box, so it is refused with the
    // two boxes that ask for it
    [Test]
    public void ParseApiBbox_OverTheAntimeridian_IsRefusedWithTheTwoHalves()
    {
        var error = Should.Throw<OgcException>(() => OgcRequestParser.ParseApiBbox("170,-10,-170,10"));

        error.Code.ShouldBe("InvalidParameterValue");
        error.Locator.ShouldBe("bbox");
        error.Message.ShouldContain("crosses the antimeridian");
        error.Message.ShouldContain("170,-10,180,10 and -180,-10,-170,10");
        Should.Throw<OgcException>(() => OgcRequestParser.ParseApiBbox("170,-10,5,-170,10,7")).Message
            .ShouldContain("170,-10,180,10 and -180,-10,-170,10");
    }

    [Test]
    public void NegotiateWmsVersion()
    {
        OgcRequestParser.NegotiateWmsVersion(null).ShouldBe("1.3.0");
        OgcRequestParser.NegotiateWmsVersion("").ShouldBe("1.3.0");
        OgcRequestParser.NegotiateWmsVersion("1.1.1").ShouldBe("1.1.1");
        OgcRequestParser.NegotiateWmsVersion("1.3.0").ShouldBe("1.3.0");
        OgcRequestParser.NegotiateWmsVersion("2.0.0").ShouldBe("1.3.0");
    }

    [Test]
    public void IsGeographicCrs_Cases()
    {
        OgcRequestParser.IsGeographicCrs("EPSG:4326").ShouldBeTrue();
        OgcRequestParser.IsGeographicCrs("urn:ogc:def:crs:EPSG::4326").ShouldBeTrue();
        OgcRequestParser.IsGeographicCrs("CRS:84").ShouldBeFalse();
        OgcRequestParser.IsGeographicCrs("EPSG:3857").ShouldBeFalse();
        OgcRequestParser.IsGeographicCrs("").ShouldBeFalse();
    }

    [Test]
    public void GetList_Cases()
    {
        var q = Q(("layers", " a , b , ,c "));
        var l = OgcRequestParser.GetList(q, "layers");
        l.ShouldNotBeNull();
        l!.Length.ShouldBe(3);
        l[0].ShouldBe("a");
        l[1].ShouldBe("b");
        l[2].ShouldBe("c");
    }
}
