using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.AspNetCore.Http;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO.Ogc;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities.Ogc;
using Registry.Web.Services.Caching;
using Registry.Web.Models;

namespace Registry.Web.Services.Managers;

/// <summary>
/// Helpers shared by every OGC manager: dataset resolution, auth, capabilities caching.
/// </summary>
public abstract class OgcManagerBase
{
    // OGC / W3C namespace URIs (single source of truth: OgcNamespaces)
    protected const string NsWms   = OgcNamespaces.Wms;
    protected const string NsWfs   = OgcNamespaces.Wfs;
    protected const string NsWmts  = OgcNamespaces.Wmts;
    protected const string NsOws   = OgcNamespaces.Ows;
    protected const string NsGml   = OgcNamespaces.Gml;
    protected const string NsXlink = OgcNamespaces.Xlink;
    protected const string NsXsd   = OgcNamespaces.Xsd;
    protected const string NsDdb   = OgcNamespaces.Ddb;

    protected IDatasetAccessResolver Access { get; }
    protected IBuildArtifactResolver Builds { get; }
    protected IDdbWrapper DdbWrapper { get; }
    protected IOgcLayerCatalog LayerCatalog { get; }
    protected IRecordCache Records { get; }
    protected IHttpContextAccessor HttpContext { get; }
    protected IUrlBuilder Urls { get; }

    /// <summary>Capabilities documents: kept 5 minutes, and dropped at once by a new OGC generation.</summary>
    protected static readonly RecordCacheOptions CapabilitiesCache = RecordCacheOptions.For(TimeSpan.FromMinutes(5));

    /// <summary>XML declaration with explicit UTF-8 (matches the actual wire encoding produced by .NET strings).</summary>
    protected const string Utf8XmlDecl = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n";

    /// <summary>Creates a reusable indented <see cref="XmlWriter"/> over the given <paramref name="sb"/>.
    /// The XML declaration is omitted; callers must prepend <see cref="Utf8XmlDecl"/> so the wire
    /// XML correctly reports utf-8 (StringBuilder is UTF-16 internally).</summary>
    protected static XmlWriter CreateXmlWriter(StringBuilder sb) =>
        XmlWriter.Create(sb, new XmlWriterSettings { Indent = true, Async = true, OmitXmlDeclaration = true });

    protected OgcManagerBase(OgcManagerDependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        Access = dependencies.Access;
        Builds = dependencies.Builds;
        DdbWrapper = dependencies.DdbWrapper;
        LayerCatalog = dependencies.LayerCatalog;
        Records = dependencies.Records;
        HttpContext = dependencies.HttpContext;
        Urls = dependencies.Urls;
    }

    /// <summary>
    /// The public address every absolute link of an OGC document starts with, e.g. <c>https://hub.example</c>: the
    /// external URL override, else the scheme and host the request came to (<see cref="IUrlBuilder.GetLocalHost"/>, the
    /// rule of every other link of the Registry).
    /// </summary>
    protected string PublicOrigin => Urls.GetLocalHost();

    /// <summary>
    /// The absolute URL of an OGC service endpoint of the dataset, e.g.
    /// <c>https://hub.example/orgs/admin/ds/test-ort/wms</c>, under <see cref="PublicOrigin"/>.
    /// It never ends with '?': callers append their own query string.
    /// </summary>
    protected string GetServiceUrl(string orgSlug, string dsSlug, string service, string? folderPath = null) =>
        ServiceUrl(PublicOrigin, orgSlug, dsSlug, service, folderPath);

    /// <summary>The URL of the OGC <paramref name="service"/> of a dataset under <paramref name="root"/> (<see cref="PublicOrigin"/>).</summary>
    protected static string ServiceUrl(string root, string orgSlug, string dsSlug, string service, string? folderPath)
    {
        var path = $"/orgs/{orgSlug}/ds/{dsSlug}/{service}";
        if (!string.IsNullOrEmpty(folderPath))
            path += "/p/" + folderPath.TrimStart('/');
        return root + path;
    }

    /// <summary>
    /// A capabilities document of the dataset (<paramref name="kind"/>, <paramref name="detail"/>), cached for every
    /// reader of the dataset at the same address (<see cref="CapabilitiesCache"/>). The caller's access is checked
    /// first, outside the cache. The document is written once for the concurrent readers by <paramref name="write"/>,
    /// with the <typeparamref name="TManager"/> of the cache's own scope (a reader that goes away first takes its scope
    /// with it), the index of the dataset and the <see cref="PublicOrigin"/> of this request, taken before;
    /// <paramref name="write"/> captures plain values only. Its links are absolute under that origin, so the origin is
    /// part of the key: a document written for a caller at one address is never served to a caller at another.
    /// </summary>
    protected async Task<string> CapabilitiesAsync<TManager>(string orgSlug, string dsSlug, string kind, string? detail,
        Func<TManager, IDDB, string, CancellationToken, Task<string>> write, CancellationToken ct)
        where TManager : OgcManagerBase
    {
        var root = PublicOrigin;
        var key = await LayerCatalog.CacheKeyAsync(orgSlug, dsSlug, kind, CacheCategories.AtOrigin(detail, root), ct);
        var (_, ddb) = await ResolveAsync(orgSlug, dsSlug, ct);
        return await Records.GetOrCreateRecordAsync<TManager, string>(key,
            (manager, token) => write(manager, ddb, root, token), CapabilitiesCache, ct);
    }

    protected async Task<(Registry.Web.Data.Models.Dataset ds, IDDB ddb)> ResolveAsync(string orgSlug, string dsSlug,
        CancellationToken ct = default)
    {
        // OgcAuthorizationFilter (applied at controller level) granted read access to this request's
        // dataset through the same scoped resolver, which reuses the grant. A manager invoked outside an
        // authorized OGC request is checked here.
        var access = await Access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.DatasetRead, ct: ct);
        return (access.Dataset, access.Ddb);
    }

    protected static double[]? AggregateBbox(IReadOnlyList<OgcLayerDto> layers)
    {
        double minLon = 180, minLat = 90, maxLon = -180, maxLat = -90;
        var any = false;
        foreach (var l in layers)
        {
            if (l.BboxWgs84 == null || l.BboxWgs84.Length < 4) continue;
            any = true;
            if (l.BboxWgs84[0] < minLon) minLon = l.BboxWgs84[0];
            if (l.BboxWgs84[1] < minLat) minLat = l.BboxWgs84[1];
            if (l.BboxWgs84[2] > maxLon) maxLon = l.BboxWgs84[2];
            if (l.BboxWgs84[3] > maxLat) maxLat = l.BboxWgs84[3];
        }
        return any ? [minLon, minLat, maxLon, maxLat] : null;
    }

    /// <summary>
    /// The file a raster layer reads: its build's COG (<c>raster.cog</c>). The entry's own file is never read, since
    /// it is what a user uploaded and no build has vetted: a layer without a COG is an invalid parameter value.
    /// </summary>
    /// <param name="ddb">The dataset.</param>
    /// <param name="layer">The raster layer.</param>
    /// <param name="locator">The parameter that named the layer, reported with the error.</param>
    protected string ResolveRasterArtifact(IDDB ddb, OgcLayerDto layer, string? locator = null) =>
        ResolveRasterSource(ddb, layer, locator).Path;

    /// <summary>The file a raster layer reads and which one it is (<see cref="ResolveRasterArtifact"/>).</summary>
    protected RasterSource ResolveRasterSource(IDDB ddb, OgcLayerDto layer, string? locator = null) =>
        TryResolveRasterSource(ddb, layer) ?? throw UnbuiltRaster(layer, locator);

    /// <summary>
    /// The COG a raster layer reads (<see cref="ResolveRasterSource"/>), or null when it has none: a list of layers
    /// leaves such a layer out instead of failing for it (its COG may be gone since the layer list was cached).
    /// </summary>
    protected RasterSource? TryResolveRasterSource(IDDB ddb, OgcLayerDto layer) =>
        Builds.FindArtifactFile(ddb, layer.EntryHash, ArtifactRoles.RasterCog, entryPath: layer.EntryPath) is { } cog
            ? new RasterSource(cog, ArtifactRoles.RasterCog, Builds.GetFileVersion(cog))
            : null;

    /// <summary>
    /// Whether <paramref name="layer"/> is a raster whose COG is not built (<see cref="OgcLayerDto.HasBuiltArtifact"/>):
    /// no OGC service lists it or reads it.
    /// </summary>
    protected static bool IsUnbuiltRaster(OgcLayerDto layer) =>
        layer.EntryType == EntryType.GeoRaster && !layer.HasBuiltArtifact;

    /// <summary>
    /// Refuses a raster layer whose COG is not built (<see cref="IsUnbuiltRaster"/>) before any work starts, as the
    /// protocol error a request for it gets: <paramref name="locator"/> is the parameter that named it. Any other
    /// layer passes.
    /// </summary>
    protected static void RequireBuiltRaster(OgcLayerDto layer, string locator)
    {
        if (IsUnbuiltRaster(layer))
            throw UnbuiltRaster(layer, locator);
    }

    // OWS Common 2.0: a layer/coverage the server cannot serve is an invalid parameter value (as for a vector layer)
    private static OgcException UnbuiltRaster(OgcLayerDto layer, string? locator = null) =>
        new("InvalidParameterValue", $"Raster layer '{layer.Name}' has no built COG. Run dataset build first.", 400,
            locator);

    /// <summary>The GeoPackage a vector layer is queried from (its build's <c>vector.gpkg</c>).</summary>
    protected string ResolveVectorArtifact(IDDB ddb, OgcLayerDto layer) =>
        Builds.FindArtifactFile(ddb, layer.EntryHash, ArtifactRoles.VectorGpkg, entryPath: layer.EntryPath)
        // OWS Common 2.0: a referenced layer/typeName the server cannot serve is
        // an invalid parameter value, not an unsupported operation. Returning 404
        // here would violate the WFS 2.0 ATS (typeNames is a parameter, not a resource).
        ?? throw new OgcException("InvalidParameterValue",
            $"Vector layer '{layer.Name}' has no built GPKG sidecar. Run dataset build first.",
            400, "typeNames");

    /// <summary>The local file of an MVT tile of a vector layer, or null when it does not exist.</summary>
    protected string? MvtTile(IDDB ddb, OgcLayerDto layer, int z, int x, int y) =>
        Builds.FindArtifactFile(ddb, layer.EntryHash, ArtifactRoles.VectorMvt, MvtTiles.Tile(z, x, y), layer.EntryPath);

    /// <summary>
    /// Emits a WMS <c>&lt;DCPType&gt;&lt;HTTP&gt;&lt;Get&gt;&lt;OnlineResource ... /&gt;&lt;/Get&gt;&lt;/HTTP&gt;&lt;/DCPType&gt;</c> block.
    /// The base URL must end without a query string; ETS clients append params.
    /// </summary>
    protected static void WriteWmsDcp(XmlWriter w, string baseUrl)
    {
        w.WriteStartElement("DCPType");
        w.WriteStartElement("HTTP");
        w.WriteStartElement("Get");
        w.WriteStartElement("OnlineResource");
        w.WriteAttributeString("xmlns", "xlink", null, NsXlink);
        w.WriteAttributeString("xlink", "type", NsXlink, "simple");
        w.WriteAttributeString("xlink", "href", NsXlink, baseUrl + "?");
        w.WriteEndElement(); // OnlineResource
        w.WriteEndElement(); // Get
        w.WriteEndElement(); // HTTP
        w.WriteEndElement(); // DCPType
    }

    /// <summary>
    /// Emits an OWS <c>&lt;ows:Operation name="..."&gt;</c> entry with HTTP Get binding pointing at <paramref name="baseUrl"/>.
    /// </summary>
    protected static async Task WriteOwsOperationAsync(XmlWriter w, string opName, string baseUrl,
        bool addGetEncodingKvpConstraint = false)
    {
        await w.WriteStartElementAsync("ows", "Operation", null);
        w.WriteAttributeString("name", opName);
        await w.WriteStartElementAsync("ows", "DCP", null);
        await w.WriteStartElementAsync("ows", "HTTP", null);
        await w.WriteStartElementAsync("ows", "Get", null);
        await w.WriteAttributeStringAsync("xlink", "href", NsXlink, baseUrl + "?");
        if (addGetEncodingKvpConstraint)
        {
            // WMTS 1.0 CITE requires <ows:Constraint name="GetEncoding"> with AllowedValues=KVP
            // on every <ows:Get> operation to advertise the KVP binding (mandatory test
            // Server.KVP.GET.GetCapabilities.Response.Encoding.Constraint).
            await w.WriteStartElementAsync("ows", "Constraint", null);
            w.WriteAttributeString("name", "GetEncoding");
            await w.WriteStartElementAsync("ows", "AllowedValues", null);
            await w.WriteStartElementAsync("ows", "Value", null);
            await w.WriteStringAsync("KVP");
            await w.WriteEndElementAsync(); // Value
            await w.WriteEndElementAsync(); // AllowedValues
            await w.WriteEndElementAsync(); // Constraint
        }
        await w.WriteEndElementAsync(); // Get
        await w.WriteEndElementAsync(); // HTTP
        await w.WriteEndElementAsync(); // DCP
        await w.WriteEndElementAsync(); // Operation
    }
}

/// <summary>
/// The file a raster layer reads, what it is (the role of the build artifact) and its version (its write time, 0 when
/// unknown: a rebuilt COG has the same hash and another version).
/// </summary>
public sealed record RasterSource(string Path, string Source, long Version = 0);
