using System;

namespace Registry.Web.Services;

/// <summary>
/// Every cache key format and cache category of Registry: what a key looks like is decided here, so the
/// code that writes an entry and the code that invalidates it cannot drift apart.
/// </summary>
public static class CacheCategories
{
    /// <summary>
    /// Returns the cache category for per-file operations on a dataset (thumbnails, tiles, build-pending).
    /// Format: "{orgSlug}/{dsSlug}"
    /// </summary>
    public static string ForDataset(string orgSlug, string dsSlug) => $"{orgSlug}/{dsSlug}";

    /// <summary>
    /// Returns the cache category for dataset-level thumbnail operations.
    /// Format: "{orgSlug}/{dsSlug}/ds-thumb"
    /// </summary>
    public static string ForDatasetThumbnail(string orgSlug, string dsSlug) => $"{orgSlug}/{dsSlug}/ds-thumb";

    // ---- Distributed-cache keys ------------------------------------------------------------------

    /// <summary>The generation of a dataset's OGC documents (<c>CacheGenerations</c>).</summary>
    public static string OgcGeneration(string orgSlug, string dsSlug) => $"ogc-gen-{orgSlug}-{dsSlug}";

    /// <summary>An OGC document of a dataset (capabilities, layer list) in a generation.</summary>
    /// <param name="orgSlug">Organization slug.</param>
    /// <param name="dsSlug">Dataset slug.</param>
    /// <param name="generation">The dataset's current OGC generation.</param>
    /// <param name="kind">What the document is, e.g. <c>caps-wms-v2-1.3.0</c> or <c>layers</c>.</param>
    /// <param name="detail">What else selects it (folder, sections), or null.</param>
    public static string OgcDocument(string orgSlug, string dsSlug, string generation, string kind, string? detail) =>
        $"ogc-{kind}-{orgSlug}-{dsSlug}-g{generation}-{detail ?? string.Empty}";

    /// <summary>The detail of an OGC document whose links start with <paramref name="origin"/> (a capabilities
    /// document): the same document asked at another address has other links.</summary>
    public static string AtOrigin(string? detail, string origin) => $"{detail}@{origin}";

    /// <summary>
    /// libddb's raster info document of the file an OGC raster layer reads (<paramref name="source"/> names which: the
    /// build's artifact or the entry's own file): the one record WMS (spectral indices) and WCS (size, bands) share.
    /// It depends on the content (the hash) and on libddb's rules, so the libddb version is part of the key: a libddb that
    /// changes a rule never reads a document its predecessor kept.
    /// </summary>
    public static string OgcRasterInfo(string entryHash, string source, string ddbVersion) =>
        $"ogc-raster-info-{ddbVersion}-{entryHash}-{source}";

    /// <summary>The generation of every STAC listing (landing page, collections): one for the whole catalog.</summary>
    public const string StacGeneration = "stac-gen";

    /// <summary>
    /// Who asks for a STAC listing, and at which address: the user id (not the name, which an anonymous caller and a
    /// user called <c>anonymous</c> would share) or <c>anon</c>, then the host the links of the listing point to (the same
    /// listing asked at another address has other links). The part of a listing key that is not the generation.
    /// </summary>
    public static string StacCaller(string? userId, string host) => $"{(userId == null ? "anon" : "u:" + userId)}@{host}";

    /// <summary>The STAC landing page of a caller (<see cref="StacCaller"/>) in a STAC generation.</summary>
    public static string StacLanding(string generation, string caller) => $"stac-landing-g{generation}-{caller}";

    /// <summary>A page of the STAC collections listing of a caller (<see cref="StacCaller"/>) in a STAC generation.</summary>
    public static string StacCollections(string generation, string caller, int limit, int offset) =>
        $"stac-collections-g{generation}-{caller}-{limit}-{offset}";

    /// <summary>The read-only lookup of a dataset by its slugs (with its organization's members).</summary>
    public static string DatasetLookup(string orgSlug, string dsSlug) => $"ds-lookup:{orgSlug}/{dsSlug}";

    /// <summary>
    /// The location of a dataset (its bounding box on the map) at an index state: the fingerprint of the index files is
    /// part of the key, so a change to the dataset never reads the location of the one before it. The shape of the record
    /// is part of the key too (<c>v2</c>: with the point of the densest cluster): a record kept in an earlier shape, which
    /// has no point, is never read, whatever its 7 days.
    /// </summary>
    public static string DatasetLocation(Guid internalRef, string fingerprint) => $"ds-location:v2:{internalRef}:{fingerprint}";

    /// <summary>The canonical first page of a dataset's task list.</summary>
    public static string TasksList(string orgSlug, string dsSlug) => $"{MagicStrings.TasksListCacheSeed}:{orgSlug}/{dsSlug}";

    // ---- Process-memory keys -------------------------------------------------------------------

    /// <summary>A push session read from its file (<paramref name="sessionFile"/>: the file's full path).</summary>
    public static string PushSession(string sessionFile) => "push-session:" + sessionFile;
}
