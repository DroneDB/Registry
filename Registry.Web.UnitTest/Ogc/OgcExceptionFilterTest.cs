using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Utilities.Ogc;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// Smoke tests for the rewritten OgcExceptionFilter: service-kind discrimination
/// (/wmts vs /wms prefix collision), WMS version negotiation, and the new
/// DdbException mapping (BUILDDEPMISSING / BUILDINPROGRESS → 503).
/// </summary>
[TestFixture]
public class OgcExceptionFilterTest
{
    private static ExceptionContext MakeContext(string path, Exception ex, params (string k, string v)[] q)
    {
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        if (q.Length > 0)
        {
            var dict = new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>();
            foreach (var (k, v) in q) dict[k] = v;
            http.Request.Query = new QueryCollection(dict);
        }
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
        return new ExceptionContext(action, new List<IFilterMetadata>()) { Exception = ex };
    }

    private static OgcExceptionFilter NewFilter() =>
        new(NullLogger<OgcExceptionFilter>.Instance);

    [Test]
    public void DdbException_BuildDepMissing_Maps503ServiceUnavailable()
    {
        var ctx = MakeContext("/orgs/o/ds/d/wms",
            new DdbException("DDB error: BUILDDEPMISSING (cog)"));
        NewFilter().OnException(ctx);
        var r = (ContentResult)ctx.Result!;
        r.StatusCode.ShouldBe(503);
        r.Content.ShouldNotBeNull().ShouldContain("ServiceUnavailable");
    }

    [Test]
    public void DdbException_BuildInProgress_Maps503ServiceUnavailable()
    {
        var ctx = MakeContext("/orgs/o/ds/d/wfs",
            new DdbException("BUILDINPROGRESS: cog under construction"));
        NewFilter().OnException(ctx);
        var r = (ContentResult)ctx.Result!;
        r.StatusCode.ShouldBe(503);
        r.Content.ShouldNotBeNull().ShouldContain("ServiceUnavailable");
    }

    [Test]
    public void DdbException_Generic_Maps500NoApplicableCode()
    {
        var ctx = MakeContext("/orgs/o/ds/d/wms", new DdbException("native crash"));
        NewFilter().OnException(ctx);
        var r = (ContentResult)ctx.Result!;
        r.StatusCode.ShouldBe(500);
        r.Content.ShouldNotBeNull().ShouldContain("NoApplicableCode");
    }

    /// <summary>The typed libddb errors take the API's status in the OGC envelope.</summary>
    [TestCase(typeof(DdbInvalidArgumentsException), 400, "InvalidParameterValue")]
    [TestCase(typeof(DdbNotFoundException), 404, "NotFound")]
    [TestCase(typeof(DdbRetryableException), 503, "ServiceUnavailable")]
    [TestCase(typeof(DdbShutdownException), 503, "ServiceUnavailable")]
    public void TypedDdbException_MapsToItsStatus(Type type, int status, string code)
    {
        var ex = (Exception)Activator.CreateInstance(type, "native message")!;
        var ctx = MakeContext("/orgs/o/ds/d/wms", ex);
        NewFilter().OnException(ctx);
        var r = (ContentResult)ctx.Result!;
        r.StatusCode.ShouldBe(status);
        r.Content.ShouldNotBeNull().ShouldContain(code);
    }

    [Test]
    public void ConflictException_Maps409()
    {
        var ctx = MakeContext("/orgs/o/ds/d/wms", new ConflictException("conflict"));
        NewFilter().OnException(ctx);
        var r = (ContentResult)ctx.Result!;
        r.StatusCode.ShouldBe(409);
    }

    [Test]
    public void WmtsPath_NotMisclassifiedAsWms()
    {
        // A WMTS request must not produce WMS 1.3.0 ServiceExceptionReport XML.
        var ctx = MakeContext("/orgs/o/ds/d/wmts",
            new OgcException("OperationNotSupported", "Unknown op", 400));
        NewFilter().OnException(ctx);
        var r = (ContentResult)ctx.Result!;
        // ows:ExceptionReport is used for WMTS, not ServiceExceptionReport.
        r.Content.ShouldNotBeNull().ShouldNotContain("ServiceExceptionReport");
        r.Content.ShouldContain("ExceptionReport");
    }

    [Test]
    public void WmsPath_VersionNegotiation_DefaultsTo130()
    {
        var ctx = MakeContext("/orgs/o/ds/d/wms",
            new OgcException("InvalidCRS", "bad CRS", 400, "CRS"));
        NewFilter().OnException(ctx);
        var r = (ContentResult)ctx.Result!;
        r.StatusCode.ShouldBe(400);
        r.Content.ShouldNotBeNull().ShouldContain("InvalidCRS");
    }

    [Test]
    public void WmsPath_Version111_ProducesServiceExceptionReport()
    {
        var ctx = MakeContext("/orgs/o/ds/d/wms",
            new OgcException("InvalidFormat", "bad format", 400, "FORMAT"),
            ("VERSION", "1.1.1"));
        NewFilter().OnException(ctx);
        var r = (ContentResult)ctx.Result!;
        r.Content.ShouldNotBeNull().ShouldContain("ServiceExceptionReport");
    }

    [TestCase("/orgs/o/ds/d/wms", "1.3.0")]
    [TestCase("/orgs/o/ds/d/wcs", "1.0.0")]
    public void ServiceExceptionReports_NameTheParameterAsLocator(string path, string version)
    {
        // The WMS 1.3.0 and WCS 1.0 reports named the parameter in their text only, without the locator attribute their
        // schemas have (and the OWS reports of the other services carry)
        var ctx = MakeContext(path, new OgcException("InvalidParameterValue", "Parameter 'WIDTH' has an empty value",
            400, "WIDTH"), ("VERSION", version));
        NewFilter().OnException(ctx);

        var r = (ContentResult)ctx.Result!;
        var exception = System.Xml.Linq.XDocument.Parse(r.Content!).Descendants()
            .Single(e => e.Name.LocalName == "ServiceException");
        exception.Attribute("code")!.Value.ShouldBe("InvalidParameterValue");
        exception.Attribute("locator")!.Value.ShouldBe("WIDTH");
        exception.Value.ShouldBe("Parameter 'WIDTH' has an empty value");
    }

    [Test]
    public void OgcApiPath_IsAJsonProblemWithTheOgcCodeAndLocator()
    {
        var ctx = MakeContext("/orgs/o/ds/d/ogcapi/collections/c/items",
            new OgcException("InvalidParameterValue", "limit '0' is not a positive integer", 400, "limit"));
        NewFilter().OnException(ctx);

        var r = (ContentResult)ctx.Result!;
        r.StatusCode.ShouldBe(400);
        r.ContentType.ShouldBe("application/problem+json");
        var problem = System.Text.Json.Nodes.JsonNode.Parse(r.Content!)!;
        ((string)problem["type"]!).ShouldBe("about:blank");
        ((string)problem["title"]!).ShouldBe("Bad Request");
        ((int)problem["status"]!).ShouldBe(400);
        ((string)problem["detail"]!).ShouldBe("limit '0' is not a positive integer");
        ((string)problem["code"]!).ShouldBe("InvalidParameterValue");
        ((string)problem["locator"]!).ShouldBe("limit");
    }

    [Test]
    public void OgcApiPath_AServerFault_IsAJsonProblemWithoutItsMessage()
    {
        var ctx = MakeContext("/orgs/o/ds/d/ogcapi/collections/c/items",
            new InvalidOperationException("internal detail"));
        NewFilter().OnException(ctx);

        var r = (ContentResult)ctx.Result!;
        r.StatusCode.ShouldBe(500);
        r.ContentType.ShouldBe("application/problem+json");
        r.Content.ShouldNotBeNull().ShouldNotContain("internal detail");
        ((string)System.Text.Json.Nodes.JsonNode.Parse(r.Content!)!["code"]!).ShouldBe("NoApplicableCode");
    }

    [TestCase("/orgs/o/ds/ogcapi/wfs", OgcServiceResolver.Service.Wfs)]
    [TestCase("/orgs/o/ds/wfs/ogcapi/collections", OgcServiceResolver.Service.OgcApi)]
    [TestCase("/orgs/wms/ds/wcs/wfs", OgcServiceResolver.Service.Wfs)]
    [TestCase("/orgs/o/ds/wms/wmts/1.0.0/a/default/GoogleMapsCompatible/1/0/0.png", OgcServiceResolver.Service.Wmts)]
    [TestCase("/orgs/o/ds/d/mvt/h/1/0/0.pbf", OgcServiceResolver.Service.Other)]
    public void TheServiceOfAPath_IsTheSegmentAfterTheDataset_WhateverTheSlugs(string path,
        OgcServiceResolver.Service service) =>
        OgcServiceResolver.DetectService(path).ShouldBe(service);

    [Test]
    public void Wms111Report_HasNoLocator_WhichItsDtdDoesNotDeclare()
    {
        // WMS_exception_1_1_1.dtd: <!ATTLIST ServiceException code CDATA #IMPLIED>, nothing else
        var ctx = MakeContext("/orgs/o/ds/d/wms", new OgcException("InvalidParameterValue", "WIDTH must be in [1,4096]",
            400, "WIDTH"), ("VERSION", "1.1.1"));
        NewFilter().OnException(ctx);

        var exception = System.Xml.Linq.XDocument.Parse(((ContentResult)ctx.Result!).Content!).Descendants()
            .Single(e => e.Name.LocalName == "ServiceException");
        exception.Attributes().Select(a => a.Name.LocalName).ShouldBe(["code"]);
    }
}
