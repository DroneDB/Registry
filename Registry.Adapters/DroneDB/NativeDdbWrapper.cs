using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Threading;
using System.Text.Json;
using System.Text.Json.Nodes;
using Registry.Common;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Ports.Json;

namespace Registry.Adapters.DroneDB;

/// <summary>
/// <see cref="IDdbWrapper"/> over the libddb C ABI 2.0 (<see cref="NativeDdb"/>). Each member validates
/// its arguments, then makes one call through <see cref="NativeCall"/>, which owns the error, free and
/// deserialize envelope. The process lifecycle (configuration, initialization, shutdown) is
/// <see cref="NativeDdbRuntime"/>'s; the ABI is checked once at startup (<see cref="DdbAbi"/>).
/// </summary>
public class NativeDdbWrapper : IDdbWrapper
{
    // DDBAddWithOptions policy, not caller-configurable: never recurse (a recursive native walk would
    // report paths the caller never provided, breaking the completeness contract) and keep the native
    // conflict-retry budget at its default of 2
    private const int MaxConflictRetries = 2;

    // The entry types never change in a process
    private static readonly Lazy<IReadOnlyList<EntryTypeInfo>> EntryTypes = new(() =>
        NativeCall.Invoke<List<EntryTypeInfo>>(nameof(NativeDdb.DDBGetEntryTypes),
            (out IntPtr output) => NativeDdb.DDBGetEntryTypes(out output)));
    public string ThumbnailMimeType => "image/webp";

    public string GetVersion()
    {
        var version = Marshal.PtrToStringUTF8(NativeDdb.DDBGetVersion());
        return string.IsNullOrWhiteSpace(version) ? throw new DdbException("Unable to get version") : version;
    }

    // ---------------------------------------------------------------- index

    public string Init(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBInit),
            (out IntPtr output) => NativeDdb.DDBInit(directory, out output));
    }

    public List<Entry> Add(string ddbPath, string path, bool recursive = false) => Add(ddbPath, [path], recursive);

    public List<Entry> Add(string ddbPath, string[] paths, bool recursive = false)
    {
        ArgumentNullException.ThrowIfNull(ddbPath);
        var normalized = NormalizeSeparators(paths);
        return NativeCall.Invoke<List<Entry>>(nameof(NativeDdb.DDBAdd),
            (out IntPtr output) => NativeDdb.DDBAdd(ddbPath, normalized, normalized.Length, out output, recursive));
    }

    public BatchAddResult AddWithOptions(string ddbPath, string[] paths, bool stopOnError = false)
    {
        ArgumentNullException.ThrowIfNull(ddbPath);
        var normalized = NormalizeSeparators(paths);
        var options = DdbAddOptions.Create(false, stopOnError, MaxConflictRetries);
        return NativeCall.Invoke<BatchAddResult>(nameof(NativeDdb.DDBAddWithOptions),
            (out IntPtr output) =>
                NativeDdb.DDBAddWithOptions(ddbPath, normalized, normalized.Length, in options, out output));
    }

    public unsafe BatchAddResult AddWithHints(string ddbPath, IReadOnlyList<AddItem> files, bool stopOnError = false)
    {
        ArgumentNullException.ThrowIfNull(ddbPath);
        ArgumentNullException.ThrowIfNull(files);

        if (files.All(f => f.Hint == null))
            return AddWithOptions(ddbPath, files.Select(f => f.Path).ToArray(), stopOnError);

        // DDBAddHint holds UTF-8 pointers owned by the caller for the duration of the call
        var hints = new DdbAddHint[files.Count];
        try
        {
            for (var i = 0; i < files.Count; i++)
            {
                var hint = files[i].Hint;
                hints[i] = new DdbAddHint
                {
                    Path = (IntPtr)Utf8StringMarshaller.ConvertToUnmanaged(NormalizeSeparators(files[i].Path)),
                    Sha256 = (IntPtr)Utf8StringMarshaller.ConvertToUnmanaged(hint?.Sha256 ?? string.Empty),
                    Size = hint?.Size ?? -1,
                    Mtime = hint == null ? 0 : (hint.ModifiedUtc.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds
                };
            }

            var options = DdbAddOptions.Create(false, stopOnError, MaxConflictRetries);
            fixed (DdbAddHint* pointer = hints)
            {
                var first = (IntPtr)pointer;
                return NativeCall.Invoke<BatchAddResult>(nameof(NativeDdb.DDBAddWithHints),
                    (out IntPtr output) =>
                        NativeDdb.DDBAddWithHints(ddbPath, (DdbAddHint*)first, hints.Length, in options, out output));
            }
        }
        finally
        {
            foreach (var hint in hints)
            {
                Utf8StringMarshaller.Free((byte*)hint.Path);
                Utf8StringMarshaller.Free((byte*)hint.Sha256);
            }
        }
    }

    public void Remove(string ddbPath, string path) => Remove(ddbPath, [path]);

    public void Remove(string ddbPath, string[] paths)
    {
        ArgumentNullException.ThrowIfNull(ddbPath);
        var normalized = NormalizeSeparators(paths);
        NativeCall.Invoke(nameof(NativeDdb.DDBRemove),
            () => NativeDdb.DDBRemove(ddbPath, normalized, normalized.Length));
    }

    public List<Entry> Info(string path, bool recursive = false, int maxRecursionDepth = 0, bool withHash = false) =>
        Info([path], recursive, maxRecursionDepth, withHash);

    public List<Entry> Info(string[] paths, bool recursive = false, int maxRecursionDepth = 0, bool withHash = false) =>
        ReadInfo(paths, recursive, maxRecursionDepth, withHash, stopOnError: true);

    public List<Entry> InfoOfFiles(string[] paths) =>
        ReadInfo(paths, recursive: false, maxRecursionDepth: 0, withHash: false, stopOnError: false);

    private List<Entry> ReadInfo(string[] paths, bool recursive, int maxRecursionDepth, bool withHash,
        bool stopOnError)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return NativeCall.Invoke<List<Entry>>(nameof(NativeDdb.DDBInfo),
            (out IntPtr output) => NativeDdb.DDBInfo(paths, paths.Length, out output, "json", recursive,
                maxRecursionDepth, "auto", withHash, stopOnError));
    }

    public int ReleaseConnections(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var closed = 0;
        NativeCall.Invoke(nameof(NativeDdb.DDBReleaseConnections),
            () => NativeDdb.DDBReleaseConnections(path, out closed));
        return closed;
    }

    public bool Checkpoint(string ddbPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ddbPath);
        var complete = 0;
        NativeCall.Invoke(nameof(NativeDdb.DDBCheckpoint), () => NativeDdb.DDBCheckpoint(ddbPath, out complete));
        return complete != 0;
    }

    public Entry? GetEntry(string ddbPath, string path)
    {
        ArgumentNullException.ThrowIfNull(ddbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var relative = NormalizeSeparators(path);
        return NativeCall.InvokeOrNotFound<Entry>(nameof(NativeDdb.DDBGet),
            (out IntPtr output) => NativeDdb.DDBGet(ddbPath, relative, out output));
    }

    public List<Entry> ListEntries(string ddbPath, EntryQuery query) => ListEntries<Entry>(ddbPath, query, true);

    public List<EntrySummary> ListEntrySummaries(string ddbPath, EntryQuery query) =>
        ListEntries<EntrySummary>(ddbPath, query, false);

    private static List<T> ListEntries<T>(string ddbPath, EntryQuery query, bool withDetails)
    {
        ArgumentNullException.ThrowIfNull(ddbPath);
        ArgumentNullException.ThrowIfNull(query);

        // Native type names are the enum names (typeFromHuman ignores case)
        var types = query.Types is { Count: > 0 }
            ? string.Join(',', query.Types.Distinct().Select(t => t.ToString().ToLowerInvariant()))
            : string.Empty;
        var folder = NormalizeSeparators(query.Path ?? string.Empty);
        var namePattern = query.NamePattern ?? string.Empty;

        return NativeCall.Invoke<List<T>>(nameof(NativeDdb.DDBListEntries),
            (out IntPtr output) => NativeDdb.DDBListEntries(ddbPath, folder, query.Recursive, namePattern, types,
                withDetails, out output));
    }

    public Stamp GetStamp(string ddbPath)
    {
        ArgumentNullException.ThrowIfNull(ddbPath);
        return NativeCall.Invoke<Stamp>(nameof(NativeDdb.DDBGetStamp),
            (out IntPtr output) => NativeDdb.DDBGetStamp(ddbPath, out output));
    }

    public string GetStampChecksum(string ddbPath)
    {
        ArgumentNullException.ThrowIfNull(ddbPath);
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGetStampChecksum),
            (out IntPtr output) => NativeDdb.DDBGetStampChecksum(ddbPath, out output));
    }

    public Delta Delta(Stamp source, Stamp target)
    {
        var sourceJson = NativeJson.Serialize(source);
        var targetJson = NativeJson.Serialize(target);
        return NativeCall.Invoke<Delta>(nameof(NativeDdb.DDBDelta),
            (out IntPtr output) => NativeDdb.DDBDelta(sourceJson, targetJson, out output, "json"));
    }

    public List<string> ApplyDelta(Delta delta, string sourcePath, string ddbPath, MergeStrategy mergeStrategy,
        string? sourceMetaDump, IReadOnlyDictionary<string, string> verifiedHashes)
    {
        ArgumentNullException.ThrowIfNull(verifiedHashes);
        var deltaJson = NativeJson.Serialize(delta);
        var metaDump = sourceMetaDump ?? "[]";
        var verifiedJson = NativeJson.Serialize(verifiedHashes);
        return NativeCall.Invoke<List<string>>(nameof(NativeDdb.DDBApplyDeltaEx),
            (out IntPtr output) => NativeDdb.DDBApplyDeltaEx(deltaJson, sourcePath, ddbPath, (int)mergeStrategy,
                metaDump, verifiedJson, out output));
    }

    public Dictionary<string, bool> ComputeDeltaLocals(Delta delta, string ddbPath, string hlDestFolder = "")
    {
        var deltaJson = NativeJson.Serialize(delta);
        return NativeCall.Invoke<Dictionary<string, bool>>(nameof(NativeDdb.DDBComputeDeltaLocals),
            (out IntPtr output) => NativeDdb.DDBComputeDeltaLocals(deltaJson, ddbPath, hlDestFolder, out output));
    }

    public void MoveEntry(string ddbPath, string source, string dest)
    {
        var from = NormalizeSeparators(source);
        var to = NormalizeSeparators(dest);
        NativeCall.Invoke(nameof(NativeDdb.DDBMoveEntry), () => NativeDdb.DDBMoveEntry(ddbPath, from, to));
    }

    public List<RescanResult> RescanIndex(string ddbPath, RescanOptions? options = null)
    {
        options ??= new RescanOptions();
        var types = options.Types ?? string.Empty;
        var extensions = options.Extensions ?? string.Empty;
        var paths = NormalizeSeparators([.. options.Paths ?? []]);

        return NativeCall.Invoke<List<RescanResult>>(nameof(NativeDdb.DDBRescanEx2),
            (out IntPtr output) => NativeDdb.DDBRescanEx2(ddbPath, out output, paths, paths.Length, types, extensions,
                options.StopOnError));
    }

    public List<CoverageResult> FindCoverage(string ddbPath, string geometryGeoJson, int? limit = null)
    {
        ArgumentNullException.ThrowIfNull(geometryGeoJson);
        var options = limit is { } n ? string.Create(CultureInfo.InvariantCulture, $"{{\"limit\":{n}}}") : null;

        return NativeCall.Invoke<List<CoverageResult>>(nameof(NativeDdb.DDBFindCoverage),
            (out IntPtr output) => NativeDdb.DDBFindCoverage(ddbPath, geometryGeoJson, options, out output));
    }

    // ---------------------------------------------------------------- build

    public void Build(string ddbPath, string? source = null, string? dest = null, bool force = false,
        bool pendingOnly = false, BuildOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(ddbPath);
        var normalizedSource = source == null ? null : NormalizeSeparators(source);
        var normalizedDest = dest == null ? null : NormalizeSeparators(dest);

        // DDBBuildEx only when a limit is set: a build without one stays the call it always was
        if (ToBuildJson(options) is not { } optionsJson)
            NativeCall.Invoke(nameof(NativeDdb.DDBBuild), () => AcceptDeferred(
                NativeDdb.DDBBuild(ddbPath, normalizedSource, normalizedDest, force, pendingOnly)));
        else
            NativeCall.Invoke(nameof(NativeDdb.DDBBuildEx), () => AcceptDeferred(
                NativeDdb.DDBBuildEx(ddbPath, normalizedSource, normalizedDest, force, pendingOnly, optionsJson)));
    }

    /// <summary>
    /// <see cref="Build(string, string?, string?, bool, bool, BuildOptions?)"/> that reports the progress of the build
    /// (FR-PRC-42) through <c>DDBBuildEx2</c>; without an observer, the build without progress. The build stops with the current <see cref="DdbCancellation"/> as the other builds
    /// do, and when the observer throws (its exception is rethrown once the call has returned).
    /// </summary>
    public unsafe void Build(string ddbPath, string? source, string? dest, bool force, bool pendingOnly,
        BuildOptions? options, Action<double, string?>? progress)
    {
        if (progress == null)
        {
            Build(ddbPath, source, dest, force, pendingOnly, options);
            return;
        }

        ArgumentNullException.ThrowIfNull(ddbPath);
        var normalizedSource = source == null ? null : NormalizeSeparators(source);
        var normalizedDest = dest == null ? null : NormalizeSeparators(dest);
        var optionsJson = ToBuildJson(options);

        using var callback = NativeProgressCallback.Create(progress, DdbCancellation.Current);
        NativeCall.Invoke(nameof(NativeDdb.DDBBuildEx2), () => AcceptDeferred(NativeProgressCallback.Completed(
            callback, NativeDdb.DDBBuildEx2(ddbPath, normalizedSource, normalizedDest, force, pendingOnly,
                optionsJson, NativeProgressCallback.FunctionPointer, callback!.UserData))));
    }

    /// <summary>The <c>DDBBuildEx</c> JSON of <paramref name="options"/>: only the limits that are set, null for none.</summary>
    public static string? ToBuildJson(BuildOptions? options)
    {
        if (options?.Threads is not { } threads)
            return null;

        return new JsonObject { ["threads"] = threads }.ToJsonString(NativeJson.Options);
    }

    // BuildDependencyMissing: a dependency is not indexed yet, so the build is deferred (a pending
    // marker), not failed. BuildInProgress and Busy surface as typed exceptions, which the Hangfire
    // retry policies retry with backoff.
    private static DdbResult AcceptDeferred(DdbResult result) =>
        result == DdbResult.BuildDependencyMissing ? DdbResult.Success : result;

    public EntryBuildArtifacts[] GetBuildArtifacts(string ddbPath, string[] paths)
    {
        ArgumentNullException.ThrowIfNull(ddbPath);
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Length == 0)
            return [];

        var normalized = NormalizeSeparators(paths);
        return NativeCall.Invoke<EntryBuildArtifacts[]>(nameof(NativeDdb.DDBGetBuildArtifacts),
            (out IntPtr output) => NativeDdb.DDBGetBuildArtifacts(ddbPath, normalized, normalized.Length, out output));
    }

    public ResolvedBuildFile? ResolveBuildFile(string ddbPath, string hash, string path)
    {
        ArgumentNullException.ThrowIfNull(ddbPath);
        ArgumentNullException.ThrowIfNull(hash);
        ArgumentNullException.ThrowIfNull(path);
        var output = NativeCall.InvokeStringOrNotFound(nameof(NativeDdb.DDBResolveBuildFile),
            (out IntPtr result) => NativeDdb.DDBResolveBuildFile(ddbPath, hash, path, out result));
        return output is null ? null : ParseResolvedBuildFile(output);
    }

    /// <summary>
    /// The answer of <c>DDBResolveBuildFile</c>: the absolute path as a plain string (the libddb builds that give
    /// nothing else), or a JSON object <c>{"path": ..., "mediaType": ..., "version": ...}</c> where <c>mediaType</c>
    /// is the manifest's media type of a declared artifact and <c>version</c> the version of the artifact the file
    /// belongs to, each of which may be absent or null. An absolute path never starts with
    /// '{', so the two shapes cannot be mistaken for each other. Public for the test doubles and the contract tests,
    /// which read libddb's answer (recorded or live) through this one parser.
    /// </summary>
    public static ResolvedBuildFile ParseResolvedBuildFile(string output)
    {
        if (!output.StartsWith('{'))
            return new ResolvedBuildFile(output);

        using var document = JsonDocument.Parse(output);
        var root = document.RootElement;
        var file = OptionalString(root, "path") ??
                   throw new DdbException($"{nameof(NativeDdb.DDBResolveBuildFile)} returned no path");

        return new ResolvedBuildFile(file, OptionalString(root, "mediaType"), OptionalString(root, "version"));
    }

    // A string member of a libddb answer: null when it is absent, empty or not a string
    private static string? OptionalString(JsonElement owner, string name) =>
        owner.Member(name) is { ValueKind: JsonValueKind.String } value && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    public IReadOnlyList<EntryTypeInfo> GetEntryTypes() => EntryTypes.Value;

    public NormalizedEntryPath NormalizePath(string path, IReadOnlyCollection<string>? reservedFirstSegments = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        // The UTF-8 marshaller would pass "a\0b" as "a": answer for the path given, not a shorter one
        if (NormalizedEntryPath.RejectUnmarshallable(path) is { } rejected)
            return rejected;

        var reservedJson = reservedFirstSegments is { Count: > 0 }
            ? System.Text.Json.JsonSerializer.Serialize(reservedFirstSegments)
            : null;
        try
        {
            // Called once per path (archive entries, dataset walks): read in place, not through Json.NET
            return NativeCall.InvokeUtf8(nameof(NativeDdb.DDBNormalizePath),
                (out IntPtr output) => NativeDdb.DDBNormalizePath(path, reservedJson, out output), ReadNormalizedPath);
        }
        catch (DdbInvalidArgumentsException ex)
        {
            // The only invalid argument left is the reserved list (a name with a separator, "..")
            throw new ArgumentException(ex.Message, nameof(reservedFirstSegments), ex);
        }
    }

    public CopiedBuildArtifacts CopyBuildArtifacts(string sourceDdbPath, string destinationDdbPath, string hash)
    {
        ArgumentNullException.ThrowIfNull(sourceDdbPath);
        ArgumentNullException.ThrowIfNull(destinationDdbPath);
        ArgumentNullException.ThrowIfNull(hash);
        return NativeCall.Invoke<CopiedBuildArtifacts>(nameof(NativeDdb.DDBCopyBuildArtifacts),
            (out IntPtr output) =>
                NativeDdb.DDBCopyBuildArtifacts(sourceDdbPath, destinationDdbPath, hash, out output));
    }

    public bool IsBuildPending(string ddbPath)
    {
        ArgumentNullException.ThrowIfNull(ddbPath);
        var pending = false;
        NativeCall.Invoke(nameof(NativeDdb.DDBIsBuildPending), () => NativeDdb.DDBIsBuildPending(ddbPath, out pending));
        return pending;
    }

    public PendingBuildInfo[] GetPendingBuildInfo(string ddbPath)
    {
        ArgumentNullException.ThrowIfNull(ddbPath);
        return NativeCall.Invoke<PendingBuildInfo[]>(nameof(NativeDdb.DDBGetPendingBuildInfo),
            (out IntPtr output) => NativeDdb.DDBGetPendingBuildInfo(ddbPath, out output));
    }

    public DdbCleanupResult Cleanup(string ddbPath) =>
        NativeCall.Invoke<DdbCleanupResult>(nameof(NativeDdb.DDBCleanup),
            (out IntPtr output) => NativeDdb.DDBCleanup(ddbPath, out output));

    public CacheCleanupResult CleanupCache(CacheCleanupOptions? options, CancellationToken cancellationToken)
    {
        var optionsJson = ToCacheCleanupJson(options);

        // libddb reads the token of the calling thread between the entries it removes
        using var cancellation = DdbCancellation.Enter(cancellationToken);
        return NativeCall.Invoke<CacheCleanupResult>(nameof(NativeDdb.DDBCleanupCache),
            (out IntPtr output) => NativeDdb.DDBCleanupCache(optionsJson, out output));
    }

    /// <summary>
    /// The <c>DDBCleanupCache</c> JSON of <paramref name="options"/>: only the members that are set (libddb refuses a
    /// null), <c>dryRun</c> only when true, null for none (libddb's defaults).
    /// </summary>
    public static string? ToCacheCleanupJson(CacheCleanupOptions? options)
    {
        if (options is not { } o)
            return null;

        var json = new JsonObject();
        if (o.TileDays is { } tiles)
            json["tileDays"] = tiles;
        if (o.DownloadDays is { } downloads)
            json["downloadDays"] = downloads;
        if (o.DsmDays is { } dsm)
            json["dsmDays"] = dsm;
        if (o.TempDays is { } temp)
            json["tempDays"] = temp;
        if (o.DryRun)
            json["dryRun"] = true;
        return json.Count == 0 ? null : json.ToJsonString(NativeJson.Options);
    }

    // ---------------------------------------------------------------- meta

    public Meta MetaAdd(string ddbPath, string key, string data, string? path = null) =>
        NativeCall.Invoke<Meta>(nameof(NativeDdb.DDBMetaAdd),
            (out IntPtr output) => NativeDdb.DDBMetaAdd(ddbPath, path ?? string.Empty, key, data, out output));

    public Meta MetaSet(string ddbPath, string key, string data, string? path = null) =>
        NativeCall.Invoke<Meta>(nameof(NativeDdb.DDBMetaSet),
            (out IntPtr output) => NativeDdb.DDBMetaSet(ddbPath, path ?? string.Empty, key, data, out output));

    public int MetaRemove(string ddbPath, string id) =>
        Removed(nameof(NativeDdb.DDBMetaRemove),
            NativeCall.InvokeDocument(nameof(NativeDdb.DDBMetaRemove),
                (out IntPtr output) => NativeDdb.DDBMetaRemove(ddbPath, id, out output)));

    public string? MetaGet(string ddbPath, string key, string? path = null) =>
        NativeCall.InvokeString(nameof(NativeDdb.DDBMetaGet),
            (out IntPtr output) => NativeDdb.DDBMetaGet(ddbPath, path ?? string.Empty, key, out output));

    public int MetaUnset(string ddbPath, string key, string? path = null) =>
        Removed(nameof(NativeDdb.DDBMetaUnset),
            NativeCall.InvokeDocument(nameof(NativeDdb.DDBMetaUnset),
                (out IntPtr output) => NativeDdb.DDBMetaUnset(ddbPath, path ?? string.Empty, key, out output)));

    public List<MetaListItem> MetaList(string ddbPath, string? path = null) =>
        NativeCall.Invoke<List<MetaListItem>>(nameof(NativeDdb.DDBMetaList),
            (out IntPtr output) => NativeDdb.DDBMetaList(ddbPath, path ?? string.Empty, out output));

    public List<MetaDump> MetaDump(string ddbPath, string? ids = null) =>
        NativeCall.Invoke<List<MetaDump>>(nameof(NativeDdb.DDBMetaDump),
            (out IntPtr output) => NativeDdb.DDBMetaDump(ddbPath, ids ?? "[]", out output));

    // The meta-count output: {"removed": n}
    private static int Removed(string operation, JsonElement output) =>
        output.ValueKind == JsonValueKind.Object && output.TryGetProperty("removed", out var removed) && removed.TryGetInt32(out var count)
            ? count
            : throw new DdbException($"{operation} returned no 'removed' count: {output.GetRawText()}");

    // ---------------------------------------------------------------- STAC

    public JsonElement StacData(string ddbPath, string? entry) =>
        NativeCall.InvokeDocument(nameof(NativeDdb.DDBStacData),
            (out IntPtr output) => NativeDdb.DDBStacData(ddbPath, entry ?? string.Empty, out output));

    public JsonElement StacItemCollectionData(string ddbPath, string? bbox, string? datetime, int limit, int offset) =>
        NativeCall.InvokeDocument(nameof(NativeDdb.DDBStacItemCollectionData),
            (out IntPtr output) => NativeDdb.DDBStacItemCollectionData(ddbPath, bbox ?? string.Empty,
                datetime ?? string.Empty, limit, offset, out output));

    public byte[] GenerateThumbnail(string filePath, int size)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        RequireFile(filePath);

        try
        {
            return NativeCall.InvokeBuffer(nameof(NativeDdb.DDBGenerateMemoryThumbnail),
                (out IntPtr buffer, out int length) =>
                    NativeDdb.DDBGenerateMemoryThumbnail(filePath, size, out buffer, out length),
                $"file: '{filePath}', size: {size}");
        }
        // libddb reports a file its readers cannot open (an image extension on other content) as its generic failure,
        // with no reason ("Cannot open <path> for reading"), so its message is all that tells it apart. The file is
        // there and the process reads it: what is refused is its content, the port's DdbInvalidContentException. The
        // message names the file only: the native one holds the local path
        catch (DdbException ex) when (ex.GetType() == typeof(DdbException) &&
                                      ex.Message.StartsWith(UnreadableFilePrefix, StringComparison.Ordinal) &&
                                      IsReadable(filePath))
        {
            throw new DdbInvalidContentException($"'{Path.GetFileName(filePath)}' cannot be read as its file type", ex);
        }
    }

    // The start of libddb's message for a file that its readers cannot open
    private const string UnreadableFilePrefix = "Cannot open ";

    // Whether the process opens and reads the file: when it does not, a failure is the server's (I/O, permissions)
    private static bool IsReadable(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            stream.ReadByte();
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public byte[] GenerateThumbnailEx(string filePath, int size, string? preset = null,
        string? bands = null, string? formula = null, string? bandFilter = null,
        string? colormap = null, string? rescale = null)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        RequireFile(filePath);

        return NativeCall.InvokeBuffer(nameof(NativeDdb.DDBGenerateMemoryThumbnailEx),
            (out IntPtr buffer, out int length) => NativeDdb.DDBGenerateMemoryThumbnailEx(filePath, size, preset,
                bands, formula, bandFilter, colormap, rescale, out buffer, out length),
            $"file: '{filePath}', size: {size}");
    }

    public byte[] GenerateMemoryTile(string inputPath, int tz, int tx, int ty, int tileSize, bool tms,
        bool forceRecreate, string inputPathHash, string outputFormat)
    {
        ArgumentNullException.ThrowIfNull(inputPath);
        return NativeCall.InvokeBuffer(nameof(NativeDdb.DDBMemoryTileFmt),
            (out IntPtr buffer, out int length) => NativeDdb.DDBMemoryTileFmt(inputPath, tz, tx, ty, out buffer,
                out length, tileSize, tms, forceRecreate, inputPathHash ?? string.Empty, outputFormat ?? "png"));
    }

    public byte[] GenerateThumbnailEx(string filePath, int size, string? preset, string? bands, string? formula,
        string? bandFilter, string? colormap, string? rescale, double? nodata) =>
        GenerateThumbnailEx(filePath, size, preset, bands, formula, bandFilter, colormap, rescale,
            new RasterAnalysisOptions(nodata));

    /// <summary>
    /// <c>DDBGenerateMemoryThumbnailEx2</c> with the options of a render: the NoData value and the unit of the rescale
    /// (ABI 2.4). The formula of the render is the argument; the formula and the window of the options are not sent.
    /// </summary>
    public unsafe byte[] GenerateThumbnailEx(string filePath, int size, string? preset, string? bands, string? formula,
        string? bandFilter, string? colormap, string? rescale, RasterAnalysisOptions? options)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        RequireFile(filePath);

        using var nativeOptions = RenderOptions(options);
        var native = nativeOptions.Pointer;
        return NativeCall.InvokeBuffer(nameof(NativeDdb.DDBGenerateMemoryThumbnailEx2),
            (out IntPtr buffer, out int length) => NativeDdb.DDBGenerateMemoryThumbnailEx2(filePath, size, preset,
                bands, formula, bandFilter, colormap, rescale, native, out buffer, out length),
            $"file: '{filePath}', size: {size}");
    }

    /// <summary>
    /// <c>DDBMemoryTileEx3</c> with the options of a render: the NoData value and the unit of the rescale, and the tile
    /// encoded once by libddb in <paramref name="outputFormat"/> (ABI 2.5). The formula of the render is the argument;
    /// the formula and the window of the options are not sent. Null options send no options pointer.
    /// </summary>
    public unsafe byte[] GenerateMemoryTileEx(string inputPath, int tz, int tx, int ty,
        int tileSize, bool tms, bool forceRecreate, string inputPathHash,
        string? preset, string? bands, string? formula, string? bandFilter, string? colormap, string? rescale,
        RasterAnalysisOptions? options, string outputFormat)
    {
        ArgumentNullException.ThrowIfNull(inputPath);
        using var nativeOptions = RenderOptions(options);
        var native = nativeOptions.Pointer;
        return NativeCall.InvokeBuffer(nameof(NativeDdb.DDBMemoryTileEx3),
            (out IntPtr buffer, out int length) => NativeDdb.DDBMemoryTileEx3(inputPath, tz, tx, ty, tileSize, tms,
                forceRecreate, inputPathHash ?? string.Empty, preset, bands, formula, bandFilter, colormap, rescale,
                native, outputFormat ?? "png", out buffer, out length));
    }

    // The options a tile or a thumbnail takes: the NoData value and the unit of the rescale
    private static NativeRasterOptionsHandle RenderOptions(RasterAnalysisOptions? options) =>
        NativeRasterOptionsHandle.Create(options?.Nodata, null, null, options?.RescaleUnit);

    // ---------------------------------------------------------------- rasters

    public string GetRasterInfo(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGetRasterInfo),
            (out IntPtr output) => NativeDdb.DDBGetRasterInfo(path, out output));
    }

    public string GetRasterMetadata(string path, string? formula = null, string? bandFilter = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGetRasterMetadata),
            (out IntPtr output) => NativeDdb.DDBGetRasterMetadata(path, formula, bandFilter, out output));
    }

    public string ValidateMergeMultispectral(string[] paths)
    {
        RequirePaths(paths);
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBValidateMergeMultispectral),
            (out IntPtr output) => NativeDdb.DDBValidateMergeMultispectral(paths, paths.Length, out output));
    }

    public byte[] PreviewMergeMultispectral(string[] paths, string? previewBands = null, int thumbSize = 512)
    {
        RequirePaths(paths);
        return NativeCall.InvokeBuffer(nameof(NativeDdb.DDBPreviewMergeMultispectral),
            (out IntPtr buffer, out int length) => NativeDdb.DDBPreviewMergeMultispectral(paths, paths.Length,
                previewBands, thumbSize, out buffer, out length));
    }

    public void MergeMultispectral(string[] paths, string outputCog, bool overwrite = false)
    {
        RequirePaths(paths);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputCog);
        var options = DdbOverwriteOptions.Create(overwrite);
        NativeCall.Invoke(nameof(NativeDdb.DDBMergeMultispectralEx),
            () => NativeDdb.DDBMergeMultispectralEx(paths, paths.Length, outputCog, in options));
    }

    public string ValidateAlignRaster(string sourcePath, string referencePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(referencePath);
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBValidateAlignRaster),
            (out IntPtr output) => NativeDdb.DDBValidateAlignRaster(sourcePath, referencePath, out output));
    }

    public string AlignRaster(string sourcePath, string referencePath, string outputPath, string mode = "similarity",
        bool overwrite = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(referencePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var options = DdbOverwriteOptions.Create(overwrite);
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBAlignRasterEx),
            (out IntPtr output) =>
                NativeDdb.DDBAlignRasterEx(sourcePath, referencePath, outputPath, mode, in options, out output));
    }

    public void ExportRaster(string inputPath, string outputPath,
        string? preset = null, string? bands = null, string? formula = null,
        string? bandFilter = null, string? colormap = null, string? rescale = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        NativeCall.Invoke(nameof(NativeDdb.DDBExportRaster),
            () => NativeDdb.DDBExportRaster(inputPath, outputPath, preset, bands, formula, bandFilter, colormap,
                rescale));
    }

    /// <summary>
    /// Export raster with visualization params applied as GeoTIFF using the block-windowed
    /// implementation (bounded peak memory), with progress reporting and cooperative cancellation.
    /// </summary>
    /// <param name="tileSize">Tile size in pixels for windowed processing; 0 = auto.</param>
    /// <param name="progress">Optional callback invoked with (fraction 0..1, phase). May be null.</param>
    /// <param name="cancellationToken">Cancels the operation cooperatively; raises <see cref="DdbCanceledException"/>.</param>
    public unsafe void ExportRaster(string inputPath, string outputPath,
        string? preset, string? bands, string? formula, string? bandFilter,
        string? colormap, string? rescale,
        int tileSize, Action<double, string?>? progress, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        // The bridge is only allocated when there is something to observe
        using var callback = NativeProgressCallback.Create(progress, cancellationToken);

        // The caller's token is the call's cancellation too: the export stops at its next checkpoint, not only
        // at its next progress report
        using var cancellation = DdbCancellation.Enter(cancellationToken);

        // An exception thrown by the observer canceled the call: it wins over the canceled result.
        // ThrowIfFaulted makes no libddb call, so the last error is still the export's.
        NativeCall.Invoke(nameof(NativeDdb.DDBExportRaster2), () => NativeProgressCallback.Completed(callback,
            NativeDdb.DDBExportRaster2(inputPath, outputPath, preset, bands, formula, bandFilter, colormap,
                rescale, tileSize, callback == null ? null : NativeProgressCallback.FunctionPointer,
                callback?.UserData ?? IntPtr.Zero)));
    }

    public void ExportRaster(string inputPath, string outputPath,
        string? preset, string? bands, string? formula, string? bandFilter,
        string? colormap, string? rescale, int tileSize, double? nodata,
        Action<double, string?>? progress, CancellationToken cancellationToken) =>
        ExportRaster(inputPath, outputPath, preset, bands, formula, bandFilter, colormap, rescale, tileSize,
            nodata is null ? null : new RasterAnalysisOptions(nodata), progress, cancellationToken);

    /// <summary>
    /// <c>DDBExportRaster3</c> with the options of the values: the NoData value, the unit of the rescale and the WGS 84
    /// window to export.
    /// </summary>
    public unsafe void ExportRaster(string inputPath, string outputPath,
        string? preset, string? bands, string? formula, string? bandFilter,
        string? colormap, string? rescale, int tileSize, RasterAnalysisOptions? options,
        Action<double, string?>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inputPath);
        ArgumentNullException.ThrowIfNull(outputPath);

        // As the export without options: the callback reports and stops the call, the token stops it at its next checkpoint
        using var callback = NativeProgressCallback.Create(progress, cancellationToken);
        using var cancellation = DdbCancellation.Enter(cancellationToken);
        // The formula of the options is the style of the export (the argument), not a native option
        using var nativeOptions = NativeRasterOptionsHandle.Create(options is null ? null : options with { Formula = null });
        var native = nativeOptions.Pointer;

        NativeCall.Invoke(nameof(NativeDdb.DDBExportRaster3), () => NativeProgressCallback.Completed(callback,
            NativeDdb.DDBExportRaster3(inputPath, outputPath, preset, bands, formula, bandFilter, colormap,
                rescale, tileSize, callback == null ? null : NativeProgressCallback.FunctionPointer,
                callback?.UserData ?? IntPtr.Zero, native)));
    }

    public unsafe SplatTrainingExport ExportSplatTrainingData(string ddbPath, string folder, string outFolder,
        SplatTrainingOptions? options, Action<double, string?>? progress, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ddbPath);
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentException.ThrowIfNullOrWhiteSpace(outFolder);
        var optionsJson = ToTrainingJson(options);

        // As ExportRaster: the callback reports and stops the call, the token stops it at its next checkpoint
        using var callback = NativeProgressCallback.Create(progress, cancellationToken);
        using var cancellation = DdbCancellation.Enter(cancellationToken);

        return NativeCall.Invoke<SplatTrainingExport>(nameof(NativeDdb.DDBExportSplatTrainingData),
            (out IntPtr output) => NativeProgressCallback.Completed(callback,
                NativeDdb.DDBExportSplatTrainingData(ddbPath, folder, outFolder, optionsJson,
                    callback == null ? null : NativeProgressCallback.FunctionPointer,
                    callback?.UserData ?? IntPtr.Zero, out output)));
    }

    /// <summary>The <c>DDBExportSplatTrainingData</c> JSON of <paramref name="options"/>: only the members that are set, null for none.</summary>
    public static string? ToTrainingJson(SplatTrainingOptions? options)
    {
        if (options is not { } o || (o.MaxImageSize == null && o.MaxPoints == null))
            return null;

        var json = new JsonObject();
        if (o.MaxImageSize is { } size)
            json["maxImageSize"] = size;
        if (o.MaxPoints is { } points)
            json["maxPoints"] = points;
        return json.ToJsonString(NativeJson.Options);
    }

    public unsafe RasterStatisticsStatus BuildRasterStatistics(string ddbPath, string entryPath, BuildOptions? options,
        Action<double, string?>? progress, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ddbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryPath);
        var optionsJson = ToBuildJson(options);

        // As ExportRaster: the callback reports and stops the call, the token stops it at its next checkpoint
        using var callback = NativeProgressCallback.Create(progress, cancellationToken);
        using var cancellation = DdbCancellation.Enter(cancellationToken);

        return NativeCall.Invoke<RasterStatisticsResult>(nameof(NativeDdb.DDBBuildRasterStatistics),
            (out IntPtr output) => NativeProgressCallback.Completed(callback,
                NativeDdb.DDBBuildRasterStatistics(ddbPath, NormalizeSeparators(entryPath), optionsJson,
                    callback == null ? null : NativeProgressCallback.FunctionPointer,
                    callback?.UserData ?? IntPtr.Zero, out output))).Value;
    }

    public unsafe PointCloudClipResult ClipPointCloud(string ddbPath, string entryPath, string outputPath,
        PointCloudClipOptions options, Action<double, string?>? progress, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ddbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(options);
        var optionsJson = ToClipJson(options);

        // As ExportRaster: the callback reports and stops the call, the token stops it at its next checkpoint
        using var callback = NativeProgressCallback.Create(progress, cancellationToken);
        using var cancellation = DdbCancellation.Enter(cancellationToken);

        return NativeCall.Invoke<PointCloudClipResult>(nameof(NativeDdb.DDBClipPointCloud),
            (out IntPtr output) => NativeProgressCallback.Completed(callback,
                NativeDdb.DDBClipPointCloud(ddbPath, NormalizeSeparators(entryPath), outputPath, optionsJson,
                    callback == null ? null : NativeProgressCallback.FunctionPointer,
                    callback?.UserData ?? IntPtr.Zero, out output)));
    }

    /// <summary>The <c>DDBClipPointCloud</c> JSON of <paramref name="options"/>: <c>maxBytes</c> only when there is a limit.</summary>
    public static string ToClipJson(PointCloudClipOptions options)
    {
        var json = new JsonObject
        {
            ["keep"] = options.Keep,
            ["match"] = options.Match,
            ["boxes"] = new JsonArray([.. options.Boxes.Select(b => (JsonNode)new JsonObject
            {
                ["center"] = Numbers(b.Center),
                ["axes"] = new JsonArray([.. b.Axes.Select(a => (JsonNode)Numbers(a))])
            })]),
            ["overwrite"] = options.Overwrite
        };
        if (options.MaxBytes is { } maxBytes)
            json["maxBytes"] = maxBytes;
        return json.ToJsonString(NativeJson.Options);

        static JsonArray Numbers(IReadOnlyList<double> values) => new([.. values.Select(v => (JsonNode)JsonValue.Create(v))]);
    }

    public SplatSpzExport ExportSplatSpz(string ddbPath, string entryPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ddbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryPath);

        using var cancellation = DdbCancellation.Enter(cancellationToken);
        return NativeCall.Invoke<SplatSpzExport>(nameof(NativeDdb.DDBExportSplatSpz),
            (out IntPtr output) => NativeDdb.DDBExportSplatSpz(ddbPath, entryPath, out output));
    }

    public string GetRasterValueInfo(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGetRasterValueInfo),
            (out IntPtr output) => NativeDdb.DDBGetRasterValueInfo(path, out output));
    }

    public unsafe string GetRasterValueInfo(string path, RasterAnalysisOptions? options)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var native = NativeRasterOptionsHandle.Create(options);
        var pointer = native.Pointer;
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGetRasterValueInfoEx),
            (out IntPtr output) => NativeDdb.DDBGetRasterValueInfoEx(path, pointer, out output));
    }

    public unsafe string GetEntryRasterValueInfo(string ddbPath, string entryPath, RasterAnalysisOptions? options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ddbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryPath);
        using var native = NativeRasterOptionsHandle.Create(options);
        var pointer = native.Pointer;
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGetRasterValueInfoEx2),
            (out IntPtr output) =>
                NativeDdb.DDBGetRasterValueInfoEx2(ddbPath, NormalizeSeparators(entryPath), pointer, out output));
    }

    public unsafe string GetRasterPointValue(string path, double lon, double lat, RasterAnalysisOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var native = NativeRasterOptionsHandle.Create(options);
        var pointer = native.Pointer;
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGetRasterPointValueEx),
            (out IntPtr output) => NativeDdb.DDBGetRasterPointValueEx(path, lon, lat, pointer, out output));
    }

    public unsafe string GetRasterAreaStats(string path, double minLon, double minLat, double maxLon, double maxLat,
        RasterAnalysisOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var native = NativeRasterOptionsHandle.Create(options);
        var pointer = native.Pointer;
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGetRasterAreaStatsEx),
            (out IntPtr output) => NativeDdb.DDBGetRasterAreaStatsEx(path, minLon, minLat, maxLon, maxLat, pointer,
                out output));
    }

    public unsafe string GetRasterProfile(string path, string geoJsonLineString, int samples,
        RasterAnalysisOptions? options)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(geoJsonLineString);
        using var native = NativeRasterOptionsHandle.Create(options);
        var pointer = native.Pointer;
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGetRasterProfileEx),
            (out IntPtr output) => NativeDdb.DDBGetRasterProfileEx(path, geoJsonLineString, samples, pointer,
                out output));
    }

    public string GetRasterPointValue(string path, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(path);
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGetRasterPointValue),
            (out IntPtr output) => NativeDdb.DDBGetRasterPointValue(path, x, y, out output));
    }

    public string GetRasterAreaStats(string path, int x0, int y0, int x1, int y1)
    {
        ArgumentNullException.ThrowIfNull(path);
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGetRasterAreaStats),
            (out IntPtr output) => NativeDdb.DDBGetRasterAreaStats(path, x0, y0, x1, y1, out output));
    }

    // The pixel of an R-JPEG's raw thermal grid with the NoData value and the thermal formula of the options (ABI 2.4):
    // libddb applies them, or refuses them (DDBERR_INVALIDARGS); no options is the plain pixel value plus its "unit"
    public unsafe string GetRasterPointValue(string path, int x, int y, RasterAnalysisOptions? options)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var native = NativeRasterOptionsHandle.Create(options);
        var pointer = native.Pointer;
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGetRasterPointValuePixelEx),
            (out IntPtr output) => NativeDdb.DDBGetRasterPointValuePixelEx(path, x, y, pointer, out output));
    }

    public unsafe string GetRasterAreaStats(string path, int x0, int y0, int x1, int y1, RasterAnalysisOptions? options)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var native = NativeRasterOptionsHandle.Create(options);
        var pointer = native.Pointer;
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGetRasterAreaStatsPixelEx),
            (out IntPtr output) => NativeDdb.DDBGetRasterAreaStatsPixelEx(path, x0, y0, x1, y1, pointer, out output));
    }

    public string GetRasterProfile(string path, string geoJsonLineString, int samples)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(geoJsonLineString);
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGetRasterProfile),
            (out IntPtr output) => NativeDdb.DDBGetRasterProfile(path, geoJsonLineString, samples, out output));
    }

    public string CalculateVolume(string path, string polygonGeoJson, string baseMethod, double flatElevation)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(polygonGeoJson);
        var method = baseMethod ?? string.Empty;
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBCalculateVolume),
            (out IntPtr output) => NativeDdb.DDBCalculateVolume(path, polygonGeoJson, method, flatElevation,
                out output));
    }

    public string DetectStockpile(string path, double lat, double lon, double radiusMeters, float sensitivity)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!(radiusMeters > 0))
            throw new ArgumentException("radius must be positive", nameof(radiusMeters));

        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBDetectStockpile),
            (out IntPtr output) => NativeDdb.DDBDetectStockpile(path, lat, lon, radiusMeters, sensitivity, out output));
    }

    public string DetectAllStockpiles(string path, float sensitivity, double minAreaM2, int maxResults)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (sensitivity is < 0f or > 1f)
            throw new ArgumentException("sensitivity must be in [0,1]", nameof(sensitivity));
        if (minAreaM2 < 0.0)
            throw new ArgumentException("minAreaM2 must be >= 0", nameof(minAreaM2));
        if (maxResults <= 0)
            throw new ArgumentException("maxResults must be > 0", nameof(maxResults));

        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBDetectAllStockpiles),
            (out IntPtr output) =>
                NativeDdb.DDBDetectAllStockpiles(path, sensitivity, minAreaM2, maxResults, out output));
    }

    public string GenerateContours(string path,
                                   double? interval,
                                   int? count,
                                   double baseOffset = 0.0,
                                   double? minElev = null,
                                   double? maxElev = null,
                                   double simplifyTolerance = 0.0,
                                   int bandIndex = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!interval.HasValue && !count.HasValue)
            throw new ArgumentException("Either interval or count must be specified");
        if (interval is <= 0.0)
            throw new ArgumentException("interval must be > 0", nameof(interval));
        if (count is <= 0)
            throw new ArgumentException("count must be > 0", nameof(count));
        if (simplifyTolerance < 0.0)
            throw new ArgumentException("simplifyTolerance must be >= 0", nameof(simplifyTolerance));
        if (bandIndex <= 0)
            throw new ArgumentException("bandIndex must be > 0", nameof(bandIndex));

        // Native "unset" values: <= 0 for interval and count, NaN for the bounds
        var iv = interval ?? 0.0;
        var cnt = count ?? 0;
        var lo = minElev ?? double.NaN;
        var hi = maxElev ?? double.NaN;

        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGenerateContours),
            (out IntPtr output) => NativeDdb.DDBGenerateContours(path, iv, cnt, baseOffset, lo, hi, simplifyTolerance,
                bandIndex, out output));
    }

    public unsafe string GenerateContours(string path, double? interval, int? count, double baseOffset,
        double? minElev, double? maxElev, double simplifyTolerance, int bandIndex, RasterAnalysisOptions? options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!interval.HasValue && !count.HasValue)
            throw new ArgumentException("Either interval or count must be specified");
        if (interval is <= 0.0)
            throw new ArgumentException("interval must be > 0", nameof(interval));
        if (count is <= 0)
            throw new ArgumentException("count must be > 0", nameof(count));
        if (simplifyTolerance < 0.0)
            throw new ArgumentException("simplifyTolerance must be >= 0", nameof(simplifyTolerance));
        if (bandIndex <= 0)
            throw new ArgumentException("bandIndex must be > 0", nameof(bandIndex));

        var iv = interval ?? 0.0;
        var cnt = count ?? 0;
        var lo = minElev ?? double.NaN;
        var hi = maxElev ?? double.NaN;

        using var native = NativeRasterOptionsHandle.Create(options);
        var pointer = native.Pointer;
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGenerateContoursEx),
            (out IntPtr output) => NativeDdb.DDBGenerateContoursEx(path, iv, cnt, baseOffset, lo, hi,
                simplifyTolerance, bandIndex, pointer, out output));
    }

    public unsafe string GenerateContours(string path, double? interval, int? count, double baseOffset,
        double? minElev, double? maxElev, double simplifyTolerance, int bandIndex, RasterAnalysisOptions? options,
        Action<double, string?>? progress, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!interval.HasValue && !count.HasValue)
            throw new ArgumentException("Either interval or count must be specified");
        if (interval is <= 0.0)
            throw new ArgumentException("interval must be > 0", nameof(interval));
        if (count is <= 0)
            throw new ArgumentException("count must be > 0", nameof(count));
        if (simplifyTolerance < 0.0)
            throw new ArgumentException("simplifyTolerance must be >= 0", nameof(simplifyTolerance));
        if (bandIndex <= 0)
            throw new ArgumentException("bandIndex must be > 0", nameof(bandIndex));

        var iv = interval ?? 0.0;
        var cnt = count ?? 0;
        var lo = minElev ?? double.NaN;
        var hi = maxElev ?? double.NaN;

        // The caller's token is the call's cancellation: the generation stops at its next checkpoint (the statistics pass,
        // the GDAL generator, each line read back), not only at its next progress report
        using var cancellation = DdbCancellation.Enter(cancellationToken);
        using var native = NativeRasterOptionsHandle.Create(options);
        var pointer = native.Pointer;

        // As ExportRaster: the callback reports and stops the call, an exception of the observer wins over the cancel
        using var callback = NativeProgressCallback.Create(progress, cancellationToken);
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBGenerateContoursEx2),
            (out IntPtr output) => NativeProgressCallback.Completed(callback,
                NativeDdb.DDBGenerateContoursEx2(path, iv, cnt, baseOffset, lo, hi, simplifyTolerance,
                    bandIndex, pointer, callback == null ? null : NativeProgressCallback.FunctionPointer,
                    callback?.UserData ?? IntPtr.Zero, out output)));
    }

    public void MaskBorders(string input, string output, int nearDist = 15, bool white = false, bool overwrite = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(output);
        var options = DdbOverwriteOptions.Create(overwrite);
        NativeCall.Invoke(nameof(NativeDdb.DDBMaskBordersEx),
            () => NativeDdb.DDBMaskBordersEx(input, output, nearDist, white, in options));
    }

    // ---------------------------------------------------------------- OGC

    // The format of libddb that is the pixels of a render instead of an encoded image
    private const string RgbaPixels = "rgba";

    public byte[] RenderRasterRegion(string inputPath, double[] bbox, string bboxSrs,
                                     int width, int height, string format,
                                     int[]? bands = null, string? outputCrs = null, uint? background = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        return NativeCall.InvokeBuffer(nameof(NativeDdb.DDBRenderRasterRegionEx2),
            RegionCall(inputPath, bbox, bboxSrs, width, height, format, bands, outputCrs, background));
    }

    public byte[] RenderRasterIndex(string inputPath, string indexName, double[] bbox,
                                    string bboxSrs, int width, int height, string format, uint? background = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        return NativeCall.InvokeBuffer(nameof(NativeDdb.DDBRenderRasterIndexEx),
            IndexCall(inputPath, indexName, bbox, bboxSrs, width, height, format, background));
    }

    public void RenderRasterRegionPixels(string inputPath, double[] bbox, string bboxSrs, int width, int height,
                                         RasterPixelsReader read) =>
        NativeCall.InvokePixels(nameof(NativeDdb.DDBRenderRasterRegionEx2),
            RegionCall(inputPath, bbox, bboxSrs, width, height, RgbaPixels, null, null, null), width, height, read);

    public void RenderRasterIndexPixels(string inputPath, string indexName, double[] bbox, string bboxSrs, int width,
                                        int height, RasterPixelsReader read) =>
        NativeCall.InvokePixels(nameof(NativeDdb.DDBRenderRasterIndexEx),
            IndexCall(inputPath, indexName, bbox, bboxSrs, width, height, RgbaPixels, null), width, height, read);

    // The region render of every caller (the encoded image and the pixels): the Ex2 entry point, so the OGC WCS
    // callers (band subset, output CRS) and WMS (background, pixels) share one path
    private static NativeCall.BufferCall RegionCall(string inputPath, double[] bbox, string bboxSrs, int width,
        int height, string format, int[]? bands, string? outputCrs, uint? background)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        RequireBbox(bbox);
        RequireSize(width, height);
        var bandArray = bands ?? [];
        var options = DdbRenderOptions.Create(background);
        return (out IntPtr buffer, out int length) => NativeDdb.DDBRenderRasterRegionEx2(inputPath, bbox,
            bboxSrs ?? string.Empty, outputCrs ?? string.Empty, bandArray, bandArray.Length, width, height, format,
            in options, out buffer, out length);
    }

    private static NativeCall.BufferCall IndexCall(string inputPath, string indexName, double[] bbox, string bboxSrs,
        int width, int height, string format, uint? background)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);
        RequireBbox(bbox);
        RequireSize(width, height);
        var options = DdbRenderOptions.Create(background);
        return (out IntPtr buffer, out int length) => NativeDdb.DDBRenderRasterIndexEx(inputPath, indexName, bbox,
            bboxSrs ?? string.Empty, width, height, format, in options, out buffer, out length);
    }

    public string QueryRasterPoint(string inputPath, double x, double y, string? srs = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBQueryRasterPoint),
            (out IntPtr output) => NativeDdb.DDBQueryRasterPoint(inputPath, x, y, srs ?? string.Empty, out output));
    }

    public string QueryVector(string vectorPath, VectorQuery query)
    {
        ValidateVectorQuery(vectorPath, query);
        var fids = query.Fids?.ToArray();
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBQueryVectorEx),
            (out IntPtr output) => NativeDdb.DDBQueryVectorEx(vectorPath, query.LayerName, query.Bbox, query.BboxSrs,
                fids, fids?.Length ?? 0, query.Where, query.MaxFeatures, query.StartIndex,
                query.OutputFormat ?? "application/json", out output));
    }

    public long CountVector(string vectorPath, VectorQuery query)
    {
        ValidateVectorQuery(vectorPath, query);
        var fids = query.Fids?.ToArray();
        var count = 0L;
        NativeCall.Invoke(nameof(NativeDdb.DDBCountVector),
            () => NativeDdb.DDBCountVector(vectorPath, query.LayerName, query.Bbox, query.BboxSrs, fids,
                fids?.Length ?? 0, query.Where, out count));
        return count;
    }

    public string DescribeVector(string vectorPath, string? layerName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vectorPath);
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBDescribeVector),
            (out IntPtr output) => NativeDdb.DDBDescribeVector(vectorPath, layerName, out output));
    }

    public string MakeCadPrj(string crs)
    {
        ArgumentNullException.ThrowIfNull(crs);
        try
        {
            return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBMakeCadPrj),
                (out IntPtr output) => NativeDdb.DDBMakeCadPrj(crs, out output));
        }
        catch (DdbException ex) when (ex is DdbInvalidArgumentsException || ex.GetType() == typeof(DdbException))
        {
            // The port's contract: a value that is not a coordinate system is an argument error
            throw new ArgumentException(ex.Message, nameof(crs), ex);
        }
    }

    // ---------------------------------------------------------------- raster coordinate system

    public string PreviewRasterCrs(string ddbPath, string[] paths, string? crs)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var normalized = NormalizeSeparators(paths);
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBPreviewRasterCrs),
            (out IntPtr output) => NativeDdb.DDBPreviewRasterCrs(ddbPath, normalized, normalized.Length, crs, out output));
    }

    public string SuggestRasterCrs(string ddbPath, string[] paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var normalized = NormalizeSeparators(paths);
        return NativeCall.InvokeRequiredString(nameof(NativeDdb.DDBSuggestRasterCrs),
            (out IntPtr output) => NativeDdb.DDBSuggestRasterCrs(ddbPath, normalized, normalized.Length, out output));
    }

    public RasterCrsChange SetRasterCrs(string path, string crs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(crs);
        return NativeCall.Invoke<RasterCrsChange>(nameof(NativeDdb.DDBSetRasterCrs),
            (out IntPtr output) => NativeDdb.DDBSetRasterCrs(path, crs, out output));
    }

    // ---------------------------------------------------------------- helpers

    // DDBNormalizePath's output: {"path": "a/b"} or {"rejected": "<code>"}
    private static NormalizedEntryPath ReadNormalizedPath(ReadOnlySpan<byte> utf8)
    {
        var reader = new System.Text.Json.Utf8JsonReader(utf8);
        if (!reader.Read() || reader.TokenType != System.Text.Json.JsonTokenType.StartObject)
            throw new DdbException("DDBNormalizePath returned no JSON object");

        string? path = null;
        string? rejected = null;
        while (reader.Read() && reader.TokenType == System.Text.Json.JsonTokenType.PropertyName)
        {
            var isPath = reader.ValueTextEquals("path"u8);
            var isRejected = reader.ValueTextEquals("rejected"u8);
            reader.Read();
            if (isPath)
                path = reader.GetString();
            else if (isRejected)
                rejected = reader.GetString();
            else
                reader.Skip();
        }

        return rejected != null
            ? NormalizedEntryPath.Rejection(rejected)
            : NormalizedEntryPath.Accepted(path ?? throw new DdbException("DDBNormalizePath returned neither 'path' nor 'rejected'"));
    }

    private static string NormalizeSeparators(string path) => path.ToDdbPath();

    private static string[] NormalizeSeparators(string[] paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return Array.ConvertAll(paths, p => p == null ? null! : NormalizeSeparators(p));
    }

    // A missing file is a clear managed error, not a native one
    private static void RequireFile(string filePath)
    {
        if (!File.Exists(filePath))
            throw new DdbException($"File not found: '{filePath}'. Cannot generate thumbnail for non-existent file.");
    }

    private static void RequirePaths(string[] paths)
    {
        if (paths == null || paths.Length == 0)
            throw new ArgumentException("paths is null or empty", nameof(paths));
    }

    private static void RequireBbox(double[] bbox)
    {
        if (bbox == null || bbox.Length != 4)
            throw new ArgumentException("bbox must contain exactly 4 elements: [minX,minY,maxX,maxY]", nameof(bbox));
    }

    private static void RequireSize(int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentException("width and height must be positive");
    }

    private static void ValidateVectorQuery(string vectorPath, VectorQuery query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vectorPath);
        ArgumentNullException.ThrowIfNull(query);
        if (query.Bbox != null && query.Bbox.Length != 4)
            throw new ArgumentException("bbox must contain exactly 4 elements when provided", nameof(query));
    }
}
