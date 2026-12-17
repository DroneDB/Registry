using NUnit.Framework;
using Registry.Web.Exceptions;
using Registry.Web.Utilities.Ogc;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// Every spelling of the CRSs the OGC services render becomes the code libddb reads (PROJ does not know <c>CRS:84</c>),
/// with the axis order the reference writes its coordinates in: CRS84 is always longitude first, EPSG:4326 by its URN or
/// URL latitude first, and its short code longitude first except where the protocol follows the axes of the CRS
/// (WMS 1.3.0, WFS 2.0).
/// </summary>
[TestFixture]
public class OgcCrsTests
{
    [TestCase("CRS:84")]
    [TestCase("crs:84")]
    [TestCase("OGC:CRS84")]
    [TestCase("CRS84")]
    [TestCase("urn:ogc:def:crs:OGC:1.3:CRS84")]
    [TestCase("urn:ogc:def:crs:OGC::CRS84")]
    [TestCase("urn:ogc:def:crs:CRS::84")]
    [TestCase("http://www.opengis.net/def/crs/OGC/1.3/CRS84")]
    [TestCase("https://www.opengis.net/def/crs/OGC/1.3/CRS84")]
    [TestCase(" CRS:84 ")]
    public void Crs84_InAnySpelling_IsWgs84LongitudeFirst_InEveryProtocol(string reference)
    {
        OgcCrs.Parse(reference).ShouldBe(new OgcCrs("EPSG:4326", LatitudeFirst: false));
        OgcCrs.Parse(reference, shortCodeInAxisOrder: true).ShouldBe(new OgcCrs("EPSG:4326", LatitudeFirst: false));
        OgcCrs.IsWgs84(reference).ShouldBeTrue();
    }

    [TestCase("urn:ogc:def:crs:EPSG::4326")]
    [TestCase("urn:ogc:def:crs:EPSG:6.6:4326")]
    [TestCase("http://www.opengis.net/def/crs/EPSG/0/4326")]
    public void Epsg4326_ByItsUrnOrUrl_IsLatitudeFirst(string reference)
    {
        OgcCrs.Parse(reference).ShouldBe(new OgcCrs("EPSG:4326", LatitudeFirst: true));
        OgcCrs.Parse(reference, shortCodeInAxisOrder: true).ShouldBe(new OgcCrs("EPSG:4326", LatitudeFirst: true));
    }

    [Test]
    public void Epsg4326_ByItsShortCode_IsLongitudeFirst_UnlessTheProtocolFollowsTheAxesOfTheCrs()
    {
        OgcCrs.Parse("EPSG:4326").ShouldBe(new OgcCrs("EPSG:4326", LatitudeFirst: false));
        OgcCrs.Parse("epsg:4326", shortCodeInAxisOrder: true).ShouldBe(new OgcCrs("EPSG:4326", LatitudeFirst: true));
    }

    [TestCase("EPSG:3857")]
    [TestCase("EPSG:900913")]
    [TestCase("EPSG:3785")]
    [TestCase("urn:ogc:def:crs:EPSG::3857")]
    [TestCase("http://www.opengis.net/def/crs/EPSG/0/3857")]
    public void WebMercator_InAnySpelling_IsEastingFirst(string reference)
    {
        OgcCrs.Parse(reference).ShouldBe(new OgcCrs("EPSG:3857", LatitudeFirst: false));
        OgcCrs.Parse(reference, shortCodeInAxisOrder: true).ShouldBe(new OgcCrs("EPSG:3857", LatitudeFirst: false));
        OgcCrs.IsWgs84(reference).ShouldBeFalse();
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("CRS:83")]
    [TestCase("CRS:")]
    [TestCase("EPSG:")]
    [TestCase("EPSG:32632")]
    [TestCase("OGC:CRS27")]
    [TestCase("urn:ogc:def:crs:EPSG::32632")]
    [TestCase("4326")]
    [TestCase("WGS84")]
    public void AnotherReference_IsNoCrsOfTheServices(string? reference)
    {
        OgcCrs.Parse(reference).ShouldBeNull();
        OgcCrs.Parse(reference, shortCodeInAxisOrder: true).ShouldBeNull();
        OgcCrs.IsWgs84(reference).ShouldBeFalse();
    }

    [Test]
    public void EveryCrsTheWmsLists_IsOneItRenders()
    {
        WmsValidator.SupportedCrs.ShouldBe(["EPSG:4326", "EPSG:3857", "CRS:84"]);
        foreach (var crs in WmsValidator.SupportedCrs)
            WmsValidator.ResolveCrs(crs).Code.ShouldBeOneOf("EPSG:4326", "EPSG:3857");
        WmsValidator.ResolveCrs("CRS:84").Code.ShouldBe("EPSG:4326");
    }

    // The order the BBOX of WMS 1.3.0 and WFS 2.0 is written in, which the parser turns into longitude first
    [TestCase("EPSG:4326", "1.3.0", true)]
    [TestCase("urn:ogc:def:crs:EPSG::4326", "1.3.0", true)]
    [TestCase("http://www.opengis.net/def/crs/EPSG/0/4326", "2.0.0", true)]
    [TestCase("CRS:84", "1.3.0", false)]
    [TestCase("OGC:CRS84", "1.3.0", false)]
    [TestCase("http://www.opengis.net/def/crs/OGC/1.3/CRS84", "2.0.0", false)]
    [TestCase("urn:ogc:def:crs:OGC:1.3:CRS84", "2.0.0", false)]
    [TestCase("EPSG:3857", "1.3.0", false)]
    [TestCase("EPSG:4269", "1.3.0", true)]
    [TestCase("EPSG:4326", "1.1.1", false)]
    [TestCase("urn:ogc:def:crs:EPSG::4326", "1.1.1", false)]
    public void TheAxisOrderOfABbox_IsTheOneOfItsCrs(string crs, string version, bool latitudeFirst)
    {
        OgcRequestParser.IsLatLonOrder(crs, version).ShouldBe(latitudeFirst);

        var (bbox, _) = OgcRequestParser.ParseBbox("1,2,3,4", crs, version);
        bbox.ShouldBe(latitudeFirst ? [2.0, 1.0, 4.0, 3.0] : [1.0, 2.0, 3.0, 4.0]);
    }

    [TestCase("CRS:84", "EPSG:4326")]
    [TestCase("OGC:CRS84", "EPSG:4326")]
    [TestCase("http://www.opengis.net/def/crs/OGC/1.3/CRS84", "EPSG:4326")]
    [TestCase("urn:ogc:def:crs:EPSG::4326", "EPSG:4326")]
    [TestCase("EPSG:3857", "EPSG:3857")]
    // Any other EPSG code is rendered by libddb as PROJ knows it (a UTM zone)
    [TestCase("EPSG:32615", "EPSG:32615")]
    [TestCase("urn:ogc:def:crs:EPSG::32615", "EPSG:32615")]
    [TestCase("http://www.opengis.net/def/crs/EPSG/0/32615", "EPSG:32615")]
    public void AnOutputCrs_IsTheCodeLibddbRenders(string reference, string code)
    {
        var output = OgcCrs.ParseOutput(reference, "OUTPUTCRS").ShouldNotBeNull();

        output.Code.ShouldBe(code);
        output.Reference.ShouldBe(reference);
        output.Parameter.ShouldBe("OUTPUTCRS");
    }

    [TestCase(null)]
    [TestCase(" ")]
    public void NoOutputCrs_IsNone(string? reference) => OgcCrs.ParseOutput(reference, "OUTPUTCRS").ShouldBeNull();

    [TestCase("CRS:83")]
    [TestCase("EPSG:abc")]
    [TestCase("OGC:CRS27")]
    [TestCase("WGS84")]
    public void AnOutputCrsThatNamesNoneTheServerRenders_IsRefusedWithTheList(string reference)
    {
        var ex = Should.Throw<OgcException>(() => OgcCrs.ParseOutput(reference, "RESPONSE_CRS"));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.HttpStatusCode.ShouldBe(400);
        ex.Locator.ShouldBe("RESPONSE_CRS");
        ex.Message.ShouldBe($"The CRS '{reference}' of RESPONSE_CRS is not supported; use one of EPSG:4326, EPSG:3857, " +
                            "CRS:84 or another EPSG code");
    }
}
