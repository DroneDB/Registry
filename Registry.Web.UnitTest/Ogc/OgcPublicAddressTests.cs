using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Managers.Wfs;
using Shouldly;

namespace Registry.Web.Test.Ogc;

/// <summary>
/// Every absolute link of an OGC document starts with the public address of the Registry: the external URL override
/// when it is set, else the scheme and host the request came to. A cached capabilities document is kept per address,
/// so a caller never gets the links of another caller's address (a LAN address, a public name, http and https).
/// </summary>
[TestFixture]
public class OgcPublicAddressTests
{
    private const string Org = OgcContractWorld.Org;
    private const string Ds = OgcContractWorld.Ds;
    private const string Vector = "roads.fgb";

    private static readonly Regex Link = new(@"(https?://[^/""<\s]+)/orgs/", RegexOptions.Compiled);

    // Every document of the services whose links are absolute: the capabilities documents (cached) and the documents
    // of the OGC API (the landing page, a page of items with its page links)
    private static readonly string[] Documents =
        ["WMS 1.3.0", "WMTS 1.0.0", "WFS 2.0.0", "WCS 1.0.0", "WCS 1.1.1", "WCS 2.0.1", "OGC API landing", "OGC API items"];

    private static async Task<string> AskAsync(OgcContractWorld w, string document)
    {
        switch (document)
        {
            case "WMS 1.3.0": return await w.Wms().GetCapabilitiesAsync(Org, Ds, "1.3.0");
            case "WMTS 1.0.0": return await w.Wmts().GetCapabilitiesAsync(Org, Ds);
            case "WFS 2.0.0": return await w.Scopes.Add(new WfsCapabilities(w.Dependencies)).GetCapabilitiesAsync(Org, Ds);
            case "OGC API landing":
                var features = Features(w);
                return JsonSerializer.Serialize(await features.GetLandingAsync(Org, Ds, features.ApiUrl(Org, Ds)));
            case "OGC API items":
                w.Http.Request.Method = HttpMethods.Get;
                w.Http.Request.Path = $"/orgs/{Org}/ds/{Ds}/ogcapi/collections/{Vector}/items";
                w.Http.Request.QueryString = new QueryString("?limit=5&offset=10");
                return await Features(w).GetItemsAsync(Org, Ds, Vector, null, 5, 10);
            default: return await w.Wcs().GetCapabilitiesAsync(Org, Ds, document["WCS ".Length..]);
        }
    }

    [TestCaseSource(nameof(Documents))]
    public async Task TheLinks_AreAtTheAddressOfTheCaller_OrAtTheExternalUrl(string document)
    {
        var world = new OgcContractWorld([OgcContractWorld.Layer], [Vector]);

        Origins(await AskAsync(world, document)).ShouldBe(["https://registry.test"]);

        // The same document asked at another address, while the first one is cached
        world.Http.Request.Scheme = "http";
        world.Http.Request.Host = new HostString("10.0.0.5:5000");
        Origins(await AskAsync(world, document)).ShouldBe(["http://10.0.0.5:5000"]);

        world.Host.ExternalUrlOverride = "https://hub.example";
        Origins(await AskAsync(world, document)).ShouldBe(["https://hub.example"]);
    }

    private static OgcApiFeaturesManager Features(OgcContractWorld world) =>
        new(world.Dependencies, NullLogger<OgcApiFeaturesManager>.Instance);

    private static List<string> Origins(string document) =>
        Link.Matches(document).Select(m => m.Groups[1].Value).Distinct().ToList();
}
