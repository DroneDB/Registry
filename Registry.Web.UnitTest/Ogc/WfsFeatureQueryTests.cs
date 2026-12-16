using Registry.Web.Test.Support;
using System;
using System.Threading;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Newtonsoft.Json.Linq;
using Registry.Web.Services.Adapters;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO.Ogc;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Managers.Wfs;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities.Ogc;
using Shouldly;
using Registry.Web.Services.Caching;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// WFS GetFeatureById and RESOURCEID read the requested features by id (one primary-key
/// query, no scan of every layer at 10 000 features), plain GetFeature reports the real
/// numberMatched, and OGC API Features /items/{id} reads one feature. A WFS client reads every feature: GetCapabilities
/// says that results are paged and how many features a page without COUNT has, each page names the next one, and
/// RESULTTYPE=hits counts without reading features. Before, a client that followed GetCapabilities (QGIS, GDAL) read
/// the first 1,000 features of a layer and stopped there.
/// </summary>
[TestFixture]
public class WfsFeatureQueryTests
{
    private const string Org = "org";
    private const string Ds = "ds";
    private const string Gpkg = "/data/build/h1/vec/source.gpkg";
    private const string Gml = "application/gml+xml; version=3.2";

    private static readonly OgcLayerDto Layer = new()
    {
        Name = "A010101.shp", Title = "A010101.shp", EntryType = EntryType.Vector, EntryPath = "A010101.shp",
        EntryHash = "h1", InnerLayerName = "A010101"
    };

    private Mock<IDdbWrapper> _wrapper = null!;
    private Mock<IOgcLayerCatalog> _catalog = null!;
    private Mock<IDatasetResolver> _utils = null!;
    private Mock<IAuthManager> _auth = null!;
    private Mock<IDdbManager> _ddbManager = null!;
    private Mock<IBuildArtifactResolver> _artifacts = null!;
    private string _polygons = null!;

    [SetUp]
    public void SetUp()
    {
        _polygons = File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Data", "Wfs",
            "polygons.input.gml"));

        var dataset = new Dataset { Slug = Ds, InternalRef = Guid.NewGuid() };
        _utils = new Mock<IDatasetResolver>();
        _utils.Setup(u => u.GetDatasetAsync(Org, Ds, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(dataset);
        _auth = new Mock<IAuthManager>();
        _auth.Setup(a => a.RequestAccess(dataset, AccessType.Read)).ReturnsAsync(true);
        _ddbManager = new Mock<IDdbManager>();
        _ddbManager.Setup(m => m.Get(Org, dataset.InternalRef)).Returns(Mock.Of<IDDB>());
        _artifacts = new Mock<IBuildArtifactResolver>();
        _artifacts.Setup(a => a.FindArtifactFile(It.IsAny<IDDB>(), "h1", ArtifactRoles.VectorGpkg, null, It.IsAny<string?>()))
            .Returns(Gpkg);

        _catalog = new Mock<IOgcLayerCatalog>();
        _catalog.Setup(c => c.GetLayersAsync(Org, Ds, It.IsAny<string?>(), It.IsAny<bool>())).ReturnsAsync([Layer]);
        _catalog.Setup(c => c.ResolveAsync(Org, Ds, Layer.Name, It.IsAny<string?>(), It.IsAny<bool>()))
            .ReturnsAsync(Layer);

        _wrapper = new Mock<IDdbWrapper>(MockBehavior.Strict);
        _wrapper.Setup(w => w.QueryVector(Gpkg, It.IsAny<VectorQuery>())).Returns(_polygons);
        _wrapper.Setup(w => w.CountVector(Gpkg, It.IsAny<VectorQuery>())).Returns(25036);
        _wrapper.Setup(w => w.DescribeVector(Gpkg, "A010101")).Returns(
            "{\"layers\":[{\"name\":\"A010101\",\"fields\":[{\"name\":\"FEATURE_ID\",\"type\":\"String\"}," +
            "{\"name\":\"STRATO\",\"type\":\"String\"},{\"name\":\"CLASSE\",\"type\":\"String\"}]}]}");
    }

    private const string Json = "application/json";

    private static string Filter(string predicate) =>
        "<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\" xmlns:gml=\"http://www.opengis.net/gml/3.2\">" +
        predicate + "</fes:Filter>";

    private static string EqualTo(string property, string literal) =>
        $"<fes:PropertyIsEqualTo><fes:ValueReference>{property}</fes:ValueReference>" +
        $"<fes:Literal>{literal}</fes:Literal></fes:PropertyIsEqualTo>";

    private static RecordCache Cache() => TestCaches.Records();

    private WfsManager CreateWfs(HttpContext? http = null)
    {
        var access = new DatasetAccessResolver(_utils.Object, _auth.Object, _ddbManager.Object, TestPaths.Policy);
        var scopes = new TestScopes();
        var records = TestCaches.Records(scopes: scopes);
        var context = new HttpContextAccessor { HttpContext = http ?? new DefaultHttpContext() };
        var dependencies = new OgcManagerDependencies(access, _artifacts.Object, _wrapper.Object, _catalog.Object,
            records, context, TestPorts.Urls(accessor: context));
        return new WfsManager(
            scopes.Add(new WfsCapabilities(dependencies)),
            new WfsSchema(dependencies, NullLogger<WfsSchema>.Instance),
            new WfsFeatureQuery(dependencies, NullLogger<WfsFeatureQuery>.Instance));
    }

    private OgcApiFeaturesManager CreateFeatures()
    {
        var context = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        return new(
            new OgcManagerDependencies(new DatasetAccessResolver(_utils.Object, _auth.Object, _ddbManager.Object, TestPaths.Policy),
                _artifacts.Object, _wrapper.Object, _catalog.Object, Cache(), context, TestPorts.Urls(accessor: context)),
            NullLogger<OgcApiFeaturesManager>.Instance);
    }

    private static bool Fids(VectorQuery q, params long[] fids) => q.Fids != null && q.Fids.SequenceEqual(fids);

    [Test]
    public async Task GetFeatureById_ReadsOneFeatureByItsFid()
    {
        var feature = await CreateWfs().GetFeatureByIdAsync(Org, Ds, "A010101.shp.2", Gml);

        var root = XDocument.Parse(feature).Root!;
        root.Name.ShouldBe(XName.Get("A010101.shp", OgcNamespaces.Ddb));
        _wrapper.Verify(w => w.QueryVector(Gpkg, It.Is<VectorQuery>(q =>
            q.LayerName == "A010101" && Fids(q, 2) && q.MaxFeatures == 1 && q.Bbox == null)), Times.Once);
        _wrapper.VerifyNoOtherCalls();
    }

    [TestCase("other_layer.2")]
    [TestCase("A010101.shp")]
    [TestCase("A010101.shp.x")]
    public async Task GetFeatureById_UnknownId_Is404WithoutReadingFeatures(string id)
    {
        var ex = await Should.ThrowAsync<OgcException>(() => CreateWfs().GetFeatureByIdAsync(Org, Ds, id, Gml));

        ex.HttpStatusCode.ShouldBe(404);
        _wrapper.VerifyNoOtherCalls();
    }

    [Test]
    public async Task GetFeatureById_MissingFeature_Is404()
    {
        _wrapper.Setup(w => w.QueryVector(Gpkg, It.IsAny<VectorQuery>()))
            .Returns(File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Data", "Wfs", "empty.input.gml")));

        var ex = await Should.ThrowAsync<OgcException>(() =>
            CreateWfs().GetFeatureByIdAsync(Org, Ds, "A010101.shp.999999", Gml));

        ex.HttpStatusCode.ShouldBe(404);
    }

    [Test]
    public async Task GetFeature_ResourceId_ReadsOnlyThoseFeatures()
    {
        await CreateWfs().GetFeatureAsync(Org, Ds, Layer.Name, null, null, 10, 0, Gml,
            resourceId: "A010101.shp.7, A010101.shp.9,other.3,A010101.shp.7");

        _wrapper.Verify(w => w.QueryVector(Gpkg, It.Is<VectorQuery>(q =>
            Fids(q, 7, 9) && q.MaxFeatures == 10 && q.StartIndex == 0)), Times.Once);
        _wrapper.Verify(w => w.QueryVector(Gpkg, It.Is<VectorQuery>(q => q.MaxFeatures == 10000)), Times.Never);
    }

    [Test]
    public async Task GetFeature_ResourceIdOfAnotherType_IsEmptyWithoutAQuery()
    {
        var fc = await CreateWfs().GetFeatureAsync(Org, Ds, Layer.Name, null, null, 10, 0, Gml,
            resourceId: "other.3");

        var root = XDocument.Parse(fc).Root!;
        root.Name.ShouldBe(XName.Get("FeatureCollection", OgcNamespaces.Wfs));
        root.Attribute("numberReturned")!.Value.ShouldBe("0");
        _wrapper.VerifyNoOtherCalls();
    }

    [Test]
    public async Task GetFeature_Page_ReportsTheTotalAsNumberMatched()
    {
        double[] bbox = [9.15, 45.40, 9.16, 45.41];
        var fc = await CreateWfs().GetFeatureAsync(Org, Ds, Layer.Name, bbox, "EPSG:4326", 2, 4, Gml);

        var root = XDocument.Parse(fc).Root!;
        root.Attribute("numberReturned")!.Value.ShouldBe("2");
        root.Attribute("numberMatched")!.Value.ShouldBe("25036");
        _wrapper.Verify(w => w.QueryVector(Gpkg, It.Is<VectorQuery>(q =>
            q.Bbox == bbox && q.MaxFeatures == 2 && q.StartIndex == 4 && q.Fids == null)), Times.Once);
        _wrapper.Verify(w => w.CountVector(Gpkg, It.Is<VectorQuery>(q => q.Bbox == bbox && q.Fids == null)), Times.Once);
    }

    [Test]
    public async Task GetFeature_TranslatedFilter_IsEvaluatedPagedAndCountedByDroneDb()
    {
        var fc = await CreateWfs().GetFeatureAsync(Org, Ds, Layer.Name, null, null, 5, 10, Gml,
            filterXml: Filter(EqualTo("ddb:FEATURE_ID", "000000000002")));

        const string where = "\"FEATURE_ID\" = '000000000002'";
        XDocument.Parse(fc).Root!.Attribute("numberMatched")!.Value.ShouldBe("25036");
        _wrapper.Verify(w => w.QueryVector(Gpkg, It.Is<VectorQuery>(q =>
            q.Where == where && q.MaxFeatures == 5 && q.StartIndex == 10 && q.OutputFormat == "gml")), Times.Once);
        _wrapper.Verify(w => w.CountVector(Gpkg, It.Is<VectorQuery>(q => q.Where == where)), Times.Once);
        _wrapper.Verify(w => w.QueryVector(Gpkg, It.Is<VectorQuery>(q => q.MaxFeatures == 10000)), Times.Never);
    }

    [Test]
    public async Task GetFeature_TranslatedFilter_AppliesToGeoJson()
    {
        await CreateWfs().GetFeatureAsync(Org, Ds, Layer.Name, null, null, 5, 0, Json,
            filterXml: Filter(EqualTo("STRATO", "01")));

        _wrapper.Verify(w => w.QueryVector(Gpkg, It.Is<VectorQuery>(q =>
            q.Where == "\"STRATO\" = '01'" && q.OutputFormat == "geojson")), Times.Once);
    }

    [Test]
    public async Task GetFeature_BboxInFilter_BecomesTheQueryBbox()
    {
        const string bbox = "<fes:BBOX><fes:ValueReference>geom</fes:ValueReference>" +
                            "<gml:Envelope srsName=\"urn:ogc:def:crs:EPSG::4326\"><gml:lowerCorner>45.4 9.15</gml:lowerCorner>" +
                            "<gml:upperCorner>45.42 9.16</gml:upperCorner></gml:Envelope></fes:BBOX>";

        await CreateWfs().GetFeatureAsync(Org, Ds, Layer.Name, null, null, 5, 0, Gml,
            filterXml: Filter("<fes:And>" + bbox + EqualTo("CLASSE", "01") + "</fes:And>"));

        _wrapper.Verify(w => w.QueryVector(Gpkg, It.Is<VectorQuery>(q =>
            q.Bbox != null && q.Bbox.SequenceEqual(new[] { 9.15, 45.4, 9.16, 45.42 }) &&
            q.Where == "\"CLASSE\" = '01'")), Times.Once);
    }

    [Test]
    public async Task GetFeature_UntranslatableFilter_IsEvaluatedHereOnAllSelectedFeatures()
    {
        var fc = await CreateWfs().GetFeatureAsync(Org, Ds, Layer.Name, null, null, 1, 0, Gml,
            filterXml: Filter(EqualTo("ddbSeq", "1")));

        var root = XDocument.Parse(fc).Root!;
        root.Attribute("numberReturned")!.Value.ShouldBe("1");
        root.Attribute("numberMatched")!.Value.ShouldBe("1");
        _wrapper.Verify(w => w.QueryVector(Gpkg, It.Is<VectorQuery>(q =>
            q.MaxFeatures == 10000 && q.StartIndex == 0 && q.Where == null)), Times.Once);
        _wrapper.Verify(w => w.CountVector(It.IsAny<string>(), It.IsAny<VectorQuery>()), Times.Never);
    }

    // The filter used to be ignored for every format but GML, and count/startIndex with it
    [Test]
    public async Task GetFeature_UntranslatableFilter_IsPagedAndKeepsDdbSeq()
    {
        var fc = await CreateWfs().GetFeatureAsync(Org, Ds, Layer.Name, null, null, 1, 1, Gml,
            filterXml: Filter("<fes:PropertyIsGreaterThanOrEqualTo><fes:ValueReference>ddbSeq</fes:ValueReference>" +
                              "<fes:Literal>0</fes:Literal></fes:PropertyIsGreaterThanOrEqualTo>"));

        var root = XDocument.Parse(fc).Root!;
        root.Attribute("numberMatched")!.Value.ShouldBe("2");
        root.Attribute("numberReturned")!.Value.ShouldBe("1");
        var seq = root.Descendants(XName.Get("ddbSeq", OgcNamespaces.Ddb)).Single();
        seq.Value.ShouldBe("1", "the second feature keeps its position in the unfiltered collection");
    }

    [Test]
    public async Task GetFeature_UntranslatableFilter_AppliesToGeoJson()
    {
        var geoJson = await CreateWfs().GetFeatureAsync(Org, Ds, Layer.Name, null, null, 10, 0, Json,
            filterXml: Filter(EqualTo("ddbSeq", "1")));

        geoJson.ShouldBe(_polygons, "the page of matches is read again in the requested format");
        _wrapper.Verify(w => w.QueryVector(Gpkg, It.Is<VectorQuery>(q =>
            q.MaxFeatures == 10000 && q.OutputFormat == "gml")), Times.Once);
        _wrapper.Verify(w => w.QueryVector(Gpkg, It.Is<VectorQuery>(q =>
            Fids(q, 2) && q.OutputFormat == "geojson" && q.StartIndex == 0)), Times.Once);
    }

    [Test]
    public async Task GetFeature_FilterDroneDbRejects_IsEvaluatedHere()
    {
        _wrapper.Setup(w => w.QueryVector(Gpkg, It.Is<VectorQuery>(q => q.Where != null)))
            .Throws(new Registry.Ports.DroneDB.DdbException("no such column"));

        var fc = await CreateWfs().GetFeatureAsync(Org, Ds, Layer.Name, null, null, 10, 0, Gml,
            filterXml: Filter(EqualTo("FEATURE_ID", "000000000001")));

        var root = XDocument.Parse(fc).Root!;
        root.Attribute("numberMatched")!.Value.ShouldBe("1");
        _wrapper.Verify(w => w.QueryVector(Gpkg, It.Is<VectorQuery>(q => q.MaxFeatures == 10000)), Times.Once);
    }

    [Test]
    public async Task OgcApiItem_ReadsOneFeatureByItsFid()
    {
        _wrapper.Setup(w => w.QueryVector(Gpkg, It.IsAny<VectorQuery>()))
            .Returns("{\"type\":\"FeatureCollection\",\"features\":[{\"type\":\"Feature\",\"id\":42,\"properties\":{},\"geometry\":null}]}");

        var item = await CreateFeatures().GetItemAsync(Org, Ds, Layer.Name, "42");

        JObject.Parse(item)["id"]!.Value<long>().ShouldBe(42);
        _wrapper.Verify(w => w.QueryVector(Gpkg, It.Is<VectorQuery>(q =>
            Fids(q, 42) && q.MaxFeatures == 1 && q.OutputFormat == "application/json")), Times.Once);

        // An id that is no feature id is a feature the collection does not have: 404 (it was an empty object)
        (await Should.ThrowAsync<OgcException>(() => CreateFeatures().GetItemAsync(Org, Ds, Layer.Name, "not-a-fid")))
            .HttpStatusCode.ShouldBe(404);
    }

    [TestCase("application/x-shapefile")]
    [TestCase("GML3")]
    [TestCase("text/csv")]
    public async Task GetFeature_AnOutputFormatThatIsNotAdvertised_IsInvalidParameterValue(string format)
    {
        var ex = await Should.ThrowAsync<OgcException>(() =>
            CreateWfs().GetFeatureAsync(Org, Ds, Layer.Name, null, null, 10, 0, format));

        AssertOutputFormatRefused(ex);
        _wrapper.Verify(w => w.QueryVector(It.IsAny<string>(), It.IsAny<VectorQuery>()), Times.Never);
    }

    [Test]
    public async Task GetFeatureById_AnOutputFormatThatIsNotAdvertised_IsInvalidParameterValue()
    {
        var ex = await Should.ThrowAsync<OgcException>(() =>
            CreateWfs().GetFeatureByIdAsync(Org, Ds, "A010101.shp.2", "application/x-shapefile"));

        AssertOutputFormatRefused(ex);
    }

    [Test]
    public async Task GetPropertyValue_GeoJson_IsNotAdvertisedForIt_AndRefused()
    {
        // GetFeature advertises GeoJSON, GetPropertyValue (a wfs:ValueCollection) only GML 3.2
        var ex = await Should.ThrowAsync<OgcException>(() =>
            CreateWfs().GetPropertyValueAsync(Org, Ds, Layer.Name, "FEATURE_ID", 10, 0, "application/json"));

        AssertOutputFormatRefused(ex);
    }

    [Test]
    public async Task EveryOutputFormatTheCapabilitiesAdvertise_IsTheOneTheRequestsAccept()
    {
        _catalog.Setup(c => c.CacheKeyAsync(Org, Ds, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("capabilities-key");
        _catalog.Setup(c => c.GetLayersAsync(Org, Ds, It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Layer]);
        var wfs = CreateWfs();
        var capabilities = XDocument.Parse(await wfs.GetCapabilitiesAsync(Org, Ds));
        XNamespace ows = "http://www.opengis.net/ows/1.1";

        string[] Advertised(string operation) => capabilities.Descendants(ows + "Operation")
            .Single(o => (string?)o.Attribute("name") == operation)
            .Elements(ows + "Parameter").Single(p => (string?)p.Attribute("name") == "outputFormat")
            .Descendants(ows + "Value").Select(v => v.Value).ToArray();

        Advertised("GetFeature").ShouldBe(WfsConformance.FeatureFormats);
        Advertised("GetPropertyValue").ShouldBe(WfsConformance.GmlFormats);
        Advertised("DescribeFeatureType").ShouldBe(WfsConformance.GmlFormats);

        foreach (var format in Advertised("GetFeature"))
            (await wfs.GetFeatureAsync(Org, Ds, Layer.Name, null, null, 10, 0, format)).ShouldNotBeNullOrEmpty(format);
    }

    // ---- Result paging ----

    private const string TypeName = "A010101.shp";

    // A key-value request to the WFS of the dataset, through its controller, on https://registry.test
    private async Task<string> Kvp(string query)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "GET";
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("registry.test");
        http.Request.Path = $"/orgs/{Org}/ds/{Ds}/wfs";
        http.Request.QueryString = new QueryString(query);
        var controller = new Registry.Web.Controllers.Ogc.WfsController(CreateWfs(http))
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = http }
        };
        var result = await controller.Kvp(Org, Ds, CancellationToken.None);
        return result.ShouldBeOfType<Microsoft.AspNetCore.Mvc.ContentResult>().Content!;
    }

    private static string GetFeature(string more = "") =>
        $"?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={TypeName}{more}";

    private static System.Collections.Generic.Dictionary<string, string> QueryOf(string url)
    {
        var uri = new Uri(url);
        uri.GetLeftPart(UriPartial.Path).ShouldBe($"https://registry.test/orgs/{Org}/ds/{Ds}/wfs");
        return Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query)
            .ToDictionary(p => p.Key, p => p.Value.ToString(), StringComparer.OrdinalIgnoreCase);
    }

    [Test]
    public async Task Capabilities_SayThatResultsArePaged_AndTheCountOfAPageWithoutCount()
    {
        _catalog.Setup(c => c.CacheKeyAsync(Org, Ds, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("capabilities-key");
        _catalog.Setup(c => c.GetLayersAsync(Org, Ds, It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Layer]);
        XNamespace ows = "http://www.opengis.net/ows/1.1";

        var capabilities = XDocument.Parse(await CreateWfs().GetCapabilitiesAsync(Org, Ds));

        var metadata = capabilities.Descendants(ows + "OperationsMetadata").Single();
        // Where GDAL reads them: the service constraint, and CountDefault in the GetFeature operation
        metadata.Elements(ows + "Constraint").Single(c => (string?)c.Attribute("name") == "ImplementsResultPaging")
            .Element(ows + "DefaultValue")!.Value.ShouldBe("TRUE");
        metadata.Elements(ows + "Operation").Single(o => (string?)o.Attribute("name") == "GetFeature")
            .Elements(ows + "Constraint").Single(c => (string?)c.Attribute("name") == "CountDefault")
            .Element(ows + "DefaultValue")!.Value.ShouldBe("1000");
    }

    [Test]
    public async Task APageWithoutCount_IsTheDefaultCount_AndNamesTheNextPage()
    {
        var root = XDocument.Parse(await Kvp(GetFeature("&BBOX=45.40,9.15,45.41,9.16"))).Root!;

        root.Attribute("numberMatched")!.Value.ShouldBe("25036");
        root.Attribute("previous").ShouldBeNull();
        var next = QueryOf(root.Attribute("next")!.Value);
        next["STARTINDEX"].ShouldBe("1000");
        next["COUNT"].ShouldBe("1000");
        next["BBOX"].ShouldBe("45.40,9.15,45.41,9.16");
        next["TYPENAMES"].ShouldBe(TypeName);
        _wrapper.Verify(w => w.QueryVector(Gpkg, It.Is<VectorQuery>(q => q.MaxFeatures == 1000 && q.StartIndex == 0)),
            Times.Once);
    }

    [Test]
    public async Task APage_NamesTheNextAndThePreviousPage_WithItsOwnCountAndIndexReplaced()
    {
        var root = XDocument.Parse(await Kvp(GetFeature("&count=500&startIndex=1000"))).Root!;

        var next = QueryOf(root.Attribute("next")!.Value);
        var previous = QueryOf(root.Attribute("previous")!.Value);
        (next["STARTINDEX"], next["COUNT"]).ShouldBe(("1500", "500"));
        (previous["STARTINDEX"], previous["COUNT"]).ShouldBe(("500", "500"));
        next.Keys.Count(k => string.Equals(k, "count", StringComparison.OrdinalIgnoreCase)).ShouldBe(1);
        next.Keys.Count(k => string.Equals(k, "startIndex", StringComparison.OrdinalIgnoreCase)).ShouldBe(1);
    }

    [Test]
    public async Task TheLastPage_NamesNoNextPage()
    {
        var root = XDocument.Parse(await Kvp(GetFeature("&COUNT=500&STARTINDEX=25000"))).Root!;

        root.Attribute("next").ShouldBeNull();
        QueryOf(root.Attribute("previous")!.Value)["STARTINDEX"].ShouldBe("24500");
    }

    // A page past the last feature: its previous page is the last page that has features, not the page just before it,
    // which would be past the end too (25,036 features: the last 2 from 25,034)
    [Test]
    public async Task APagePastTheEnd_NamesTheLastPageWithFeaturesAsPrevious()
    {
        var root = XDocument.Parse(await Kvp(GetFeature("&COUNT=2&STARTINDEX=30000"))).Root!;

        root.Attribute("next").ShouldBeNull();
        var previous = QueryOf(root.Attribute("previous")!.Value);
        (previous["STARTINDEX"], previous["COUNT"]).ShouldBe(("25034", "2"));
    }

    [Test]
    public async Task APagePastTheEnd_OfNoMatch_NamesNoPage()
    {
        _wrapper.Setup(w => w.CountVector(Gpkg, It.IsAny<VectorQuery>())).Returns(0);

        var root = XDocument.Parse(await Kvp(GetFeature("&COUNT=2&STARTINDEX=10"))).Root!;

        root.Attribute("next").ShouldBeNull();
        root.Attribute("previous").ShouldBeNull();
    }

    // The XML request reads its paging by the same rule: a negative startIndex was served from 0
    [TestCase("startIndex=\"-1\"", "STARTINDEX")]
    [TestCase("startIndex=\"\"", "STARTINDEX")]
    [TestCase("count=\"\"", "COUNT")]
    [TestCase("resultType=\"\"", "resultType")]
    public async Task AnXmlRequest_AWrongOrEmptyPagingValue_IsInvalidParameterValue(string attribute, string locator)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Path = $"/orgs/{Org}/ds/{Ds}/wfs";
        http.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            $"<wfs:GetFeature service=\"WFS\" version=\"2.0.0\" {attribute} xmlns:wfs=\"http://www.opengis.net/wfs/2.0\">" +
            $"<wfs:Query typeNames=\"{TypeName}\"/></wfs:GetFeature>"));
        var controller = new Registry.Web.Controllers.Ogc.WfsController(CreateWfs(http))
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = http }
        };

        var ex = await Should.ThrowAsync<OgcException>(() => controller.PostXml(Org, Ds, CancellationToken.None));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.Locator.ShouldBe(locator);
        _wrapper.Verify(w => w.QueryVector(It.IsAny<string>(), It.IsAny<VectorQuery>()), Times.Never);
    }

    private static readonly double[] TheBoxLongitudeFirst = [9.15, 45.40, 9.16, 45.41];

    // The pages a client follows from a request without COUNT add up to numberMatched, each feature on one page
    [Test]
    public async Task FollowingTheNextPages_ReadsEveryMatchOnce()
    {
        _wrapper.Setup(w => w.CountVector(Gpkg, It.IsAny<VectorQuery>())).Returns(2500);
        var url = $"https://registry.test/orgs/{Org}/ds/{Ds}/wfs" + GetFeature("&BBOX=45.40,9.15,45.41,9.16");
        var pages = new System.Collections.Generic.List<(int Start, int Count)>();

        while (url != null)
        {
            var root = XDocument.Parse(await Kvp(new Uri(url).Query)).Root!;
            var query = _wrapper.Invocations.Last(i => i.Method.Name == nameof(IDdbWrapper.QueryVector))
                .Arguments[1].ShouldBeOfType<VectorQuery>();
            query.Bbox.ShouldBe(TheBoxLongitudeFirst);
            pages.Add((query.StartIndex, query.MaxFeatures));
            url = root.Attribute("next")?.Value;
            pages.Count.ShouldBeLessThan(10);
        }

        pages.ShouldBe(new[] { (0, 1000), (1000, 1000), (2000, 1000) });
    }

    [TestCase("&MAXFEATURES=50", 50)]
    [TestCase("&maxFeatures=50&count=20", 20)]
    [TestCase("&COUNT=20000", 10000)]
    public async Task TheCount_IsCountElseMaxFeatures_AtMostTheLargestPage(string parameters, int count)
    {
        await Kvp(GetFeature(parameters));

        _wrapper.Verify(w => w.QueryVector(Gpkg, It.Is<VectorQuery>(q => q.MaxFeatures == count)), Times.Once);
    }

    [TestCase("&COUNT=0", "COUNT")]
    [TestCase("&MAXFEATURES=-5", "MAXFEATURES")]
    [TestCase("&RESULTTYPE=everything", "resultType")]
    [TestCase("&STARTINDEX=-1", "STARTINDEX")]
    [TestCase("&STARTINDEX=first", "STARTINDEX")]
    [TestCase("&RESULTTYPE=", "resultType")]
    [TestCase("&COUNT=", "COUNT")]
    [TestCase("&MAXFEATURES=", "MAXFEATURES")]
    [TestCase("&STARTINDEX=", "STARTINDEX")]
    [TestCase("&OUTPUTFORMAT=", "outputFormat")]
    [TestCase("&SRSNAME=", "srsName")]
    [TestCase("&BBOX=", "BBOX")]
    [TestCase("&STOREDQUERY_ID=", "STOREDQUERY_ID")]
    public async Task AWrongOrEmptyValue_IsInvalidParameterValue(string parameters, string locator)
    {
        var ex = await Should.ThrowAsync<OgcException>(() => Kvp(GetFeature(parameters)));

        ex.Code.ShouldBe("InvalidParameterValue");
        ex.Locator.ShouldBe(locator);
        _wrapper.Verify(w => w.QueryVector(It.IsAny<string>(), It.IsAny<VectorQuery>()), Times.Never);
    }

    [Test]
    public async Task Hits_IsTheNumberOfMatches_WithoutAFeature()
    {
        var root = XDocument.Parse(await Kvp(GetFeature("&RESULTTYPE=hits&BBOX=45.40,9.15,45.41,9.16"))).Root!;

        root.Name.ShouldBe(XName.Get("FeatureCollection", OgcNamespaces.Wfs));
        root.Attribute("numberMatched")!.Value.ShouldBe("25036");
        root.Attribute("numberReturned")!.Value.ShouldBe("0");
        root.Elements().ShouldBeEmpty();
        _wrapper.Verify(w => w.CountVector(Gpkg, It.Is<VectorQuery>(q => q.Bbox != null)), Times.Once);
        _wrapper.Verify(w => w.QueryVector(It.IsAny<string>(), It.IsAny<VectorQuery>()), Times.Never);
    }

    [Test]
    public async Task Hits_InGeoJson_IsAnEmptyCollectionWithTheNumbers()
    {
        var json = JObject.Parse(await Kvp(GetFeature("&RESULTTYPE=hits&OUTPUTFORMAT=application/json")));

        json["type"]!.Value<string>().ShouldBe("FeatureCollection");
        json["numberMatched"]!.Value<long>().ShouldBe(25036);
        json["numberReturned"]!.Value<long>().ShouldBe(0);
        json["features"]!.ShouldBeOfType<JArray>().ShouldBeEmpty();
        _wrapper.Verify(w => w.QueryVector(It.IsAny<string>(), It.IsAny<VectorQuery>()), Times.Never);
    }

    [Test]
    public async Task Hits_OfAFilterDroneDbEvaluates_IsItsCount()
    {
        var fc = await CreateWfs().GetFeatureAsync(Org, Ds, Layer.Name, null, null, 10, 0, Gml,
            filterXml: Filter(EqualTo("STRATO", "01")), hits: true);

        XDocument.Parse(fc).Root!.Attribute("numberReturned")!.Value.ShouldBe("0");
        _wrapper.Verify(w => w.CountVector(Gpkg, It.Is<VectorQuery>(q => q.Where == "\"STRATO\" = '01'")), Times.Once);
        _wrapper.Verify(w => w.QueryVector(It.IsAny<string>(), It.IsAny<VectorQuery>()), Times.Never);
    }

    [Test]
    public async Task Hits_OfAFilterEvaluatedHere_CountsItsMatches()
    {
        var fc = await CreateWfs().GetFeatureAsync(Org, Ds, Layer.Name, null, null, 10, 0, Gml,
            filterXml: Filter(EqualTo("ddbSeq", "1")), hits: true);

        var root = XDocument.Parse(fc).Root!;
        root.Attribute("numberMatched")!.Value.ShouldBe("1");
        root.Attribute("numberReturned")!.Value.ShouldBe("0");
        root.Elements(XName.Get("member", OgcNamespaces.Wfs)).ShouldBeEmpty();
    }

    [Test]
    public async Task GetPropertyValue_HasTheNumberMatchedOfTheFeatures_AndHits()
    {
        var page = XDocument.Parse(await Kvp(
            $"?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&TYPENAMES={TypeName}&VALUEREFERENCE=STRATO&COUNT=2")).Root!;
        var hits = XDocument.Parse(await Kvp(
            $"?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&TYPENAMES={TypeName}&VALUEREFERENCE=STRATO&RESULTTYPE=hits")).Root!;

        page.Attribute("numberMatched")!.Value.ShouldBe("25036");
        QueryOf(page.Attribute("next")!.Value)["STARTINDEX"].ShouldBe("2");
        hits.Attribute("numberMatched")!.Value.ShouldBe("25036");
        hits.Attribute("numberReturned")!.Value.ShouldBe("0");
    }

    [Test]
    public async Task AnXmlRequest_TakesItsResultTypeAndMaxFeatures()
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            "<wfs:GetFeature xmlns:wfs=\"http://www.opengis.net/wfs/2.0\" service=\"WFS\" version=\"2.0.0\" " +
            $"resultType=\"hits\"><wfs:Query typeNames=\"{TypeName}\"/></wfs:GetFeature>"));
        var controller = new Registry.Web.Controllers.Ogc.WfsController(CreateWfs(http))
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = http }
        };

        var result = await controller.PostXml(Org, Ds, CancellationToken.None);

        var root = XDocument.Parse(result.ShouldBeOfType<Microsoft.AspNetCore.Mvc.ContentResult>().Content!).Root!;
        root.Attribute("numberReturned")!.Value.ShouldBe("0");
        root.Attribute("numberMatched")!.Value.ShouldBe("25036");
        root.Attribute("next").ShouldBeNull("an XML request has no URL to repeat");
        _wrapper.Verify(w => w.QueryVector(It.IsAny<string>(), It.IsAny<VectorQuery>()), Times.Never);
    }

    private static void AssertOutputFormatRefused(OgcException ex)
    {
        ex.Code.ShouldBe("InvalidParameterValue");
        ex.Locator.ShouldBe("outputFormat");
        ex.HttpStatusCode.ShouldBe(400);
    }
}
