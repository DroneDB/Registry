using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Common;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Import;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>
/// <see cref="INodeOdxClient"/> backed by <see cref="IHttpClientFactory"/>.
/// Parsing is delegated to internal static helpers so the response shapes can be
/// unit-tested without a live node.
/// <para>
/// The nodes the operator configured use the plain client (<see cref="PlainHttpClientName"/>). The nodes users add
/// (<see cref="NodeOdxEndpoint.Guarded"/>) use the guarded one (<see cref="GuardedHttpClientName"/>), whose handler
/// dials only addresses the policy of the user-defined nodes allows and never follows a redirect by itself: this client does,
/// to the same host only, because the token travels in the URL and a redirect to another host would hand it over. A redirect
/// of a request that is not a read is a failure. The one exception is the download of an asset, which a node may serve from
/// object storage on another host (WebODM Lightning answers with a redirect to it): that redirect is followed to an https
/// host, as the node gave it, without the token, and the storage host passes the same guard as the node.
/// </para>
/// <para>
/// What a node answers is bounded in size and in time, whoever added it: the text of an answer
/// (<see cref="MaxAnswerBytes"/>, <see cref="MaxOutputBytes"/>) is read whole within the request timeout, a downloaded asset
/// stops at the largest output a task may have and at the free space the disk must keep, and a body that stops coming ends the
/// request. A node that answers without end, or not at all, costs its own task and not the memory, the disk or a worker of the
/// server.
/// </para>
/// </summary>
public sealed class NodeOdxClient : INodeOdxClient
{
    /// <summary>Name of the plain client of the nodes the operator configured.</summary>
    public const string PlainHttpClientName = "nodeodx";

    /// <summary>Name of the guarded client of the nodes users add (see <see cref="NodeOdxEndpoint.Guarded"/>).</summary>
    public const string GuardedHttpClientName = "nodeodx-user";

    /// <summary>How many redirects of a node the client follows before it gives up.</summary>
    public const int MaxRedirects = 5;

    // The answer of a probe is a few hundred bytes; a node that sends more is no node worth reading
    private const int MaxProbeBodyBytes = 64 * 1024;

    /// <summary>
    /// How much of the answer of a node that failed a request is read: the message of the failure keeps the first 512
    /// characters of it, and the token is scrubbed from all that is read before, so a node that answers megabytes costs no
    /// more than this.
    /// </summary>
    internal const int MaxErrorBodyBytes = 64 * 1024;

    /// <summary>How long the answer of a node may be (its information, its options, the state of a task): they are some KB.</summary>
    internal const int MaxAnswerBytes = 1024 * 1024;

    /// <summary>
    /// How long the output of a task read at once may be: the lines since the last poll, or all those a run printed while the
    /// node could not be reached.
    /// </summary>
    internal const int MaxOutputBytes = 16 * 1024 * 1024;

    /// <summary>
    /// The rate at which the body of an upload is taken to reach the node once the last byte left here: a proxy in front of
    /// a node (nginx by default) keeps the whole request and passes it on only then, so the answer to a big upload comes
    /// later. A low rate for a local network, where a proxy and its node usually are.
    /// </summary>
    internal const long ForwardedBytesPerSecond = 20L * 1024 * 1024;

    /// <summary>How much of one line of the output of a task, or of the error of a task, is kept.</summary>
    internal const int MaxLineChars = 4096;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeSpan _requestTimeout;
    private readonly VolumeHeadroom _headroom;
    private readonly long _maxAssetBytes;
    private readonly long _diskSafetyMarginBytes;
    private readonly TimeProvider _time;
    private readonly ILogger<NodeOdxClient> _log;

    public NodeOdxClient(
        IHttpClientFactory httpClientFactory,
        IOptions<ProcessingPlatformSettings> settings,
        VolumeHeadroom headroom,
        ILogger<NodeOdxClient> log,
        TimeProvider? time = null)
    {
        _httpClientFactory = httpClientFactory;
        _requestTimeout = RequestTimeoutFor(settings.Value);
        _headroom = headroom;
        _maxAssetBytes = MaxAssetBytesFor(settings.Value);
        _diskSafetyMarginBytes = settings.Value.DiskSafetyMarginBytes;
        _time = time ?? TimeProvider.System;
        _log = log;
    }

    /// <summary>
    /// How large a downloaded asset may be (0: no limit): the largest output of a task
    /// (<see cref="ProcessingPlatformSettings.MaxEstimatedOutputBytesPerSubmit"/>), or the limit of the extraction of the result
    /// (<see cref="ProcessingPlatformSettings.MaxArchiveExtractSizeBytes"/>) when that one is larger or off. A bundle may be
    /// larger than what is extracted of it: its internal folders are not imported.
    /// </summary>
    internal static long MaxAssetBytesFor(ProcessingPlatformSettings settings) =>
        settings.MaxEstimatedOutputBytesPerSubmit <= 0 || settings.MaxArchiveExtractSizeBytes <= 0
            ? 0
            : Math.Max(settings.MaxEstimatedOutputBytesPerSubmit, settings.MaxArchiveExtractSizeBytes);

    /// <summary>
    /// How long a request to a node may take: <see cref="ProcessingPlatformSettings.RemoteNodeRequestTimeoutSeconds"/>, and
    /// at least 5 seconds.
    /// </summary>
    public static TimeSpan RequestTimeoutFor(ProcessingPlatformSettings settings) =>
        TimeSpan.FromSeconds(Math.Max(5, settings.RemoteNodeRequestTimeoutSeconds));

    private HttpClient NewClient(NodeOdxEndpoint node)
    {
        var client = _httpClientFactory.CreateClient(node.Guarded ? GuardedHttpClientName : PlainHttpClientName);
        client.Timeout = _requestTimeout;
        // The answers the client reads whole by itself (task/cancel, task/remove)
        client.MaxResponseContentBufferSize = MaxAnswerBytes;
        return client;
    }

    private static string BuildUrl(NodeOdxEndpoint node, string relative, params (string Key, string Value)[] query)
    {
        var baseUrl = node.Url.TrimEnd('/');
        var sb = new StringBuilder($"{baseUrl}/{relative.TrimStart('/')}");
        var sep = '?';
        if (!string.IsNullOrEmpty(node.Token))
        {
            sb.Append(sep).Append("token=").Append(Uri.EscapeDataString(node.Token));
            sep = '&';
        }
        foreach (var (k, v) in query)
        {
            sb.Append(sep).Append(Uri.EscapeDataString(k)).Append('=').Append(Uri.EscapeDataString(v));
            sep = '&';
        }
        return sb.ToString();
    }

    public async Task<NodeOdxInfo> GetInfoAsync(NodeOdxEndpoint node, CancellationToken ct)
    {
        using var client = NewClient(node);
        var json = await GetStringAsync(node, client, BuildUrl(node, "info"), ct);
        return ParseInfo(json);
    }

    public async Task<NodeOdxRawResponse> ProbeInfoAsync(NodeOdxEndpoint node, CancellationToken ct)
    {
        using var client = NewClient(node);
        using var resp = await SendAsync(node, client, HttpMethod.Get, BuildUrl(node, "info"), null,
            HttpCompletionOption.ResponseHeadersRead, ct);
        var (body, complete) = await ReadUpToAsync(resp.Content, MaxProbeBodyBytes, ct);
        return new NodeOdxRawResponse((int)resp.StatusCode, complete ? body : null);
    }

    public async Task<string> CreateTaskAsync(
        NodeOdxEndpoint node,
        string name,
        IReadOnlyList<string> filePaths,
        string? optionsJson,
        IProgress<NodeOdxUploadProgress>? upload,
        CancellationToken ct)
    {
        if (filePaths.Count == 0)
            throw new InvalidOperationException("At least one file is required to create a NodeODX task.");

        // The timeout of the client would cover the whole upload: the guard below covers only the time without progress
        using var client = NewClient(node);
        client.Timeout = Timeout.InfiniteTimeSpan;

        using var stall = new CancellationTokenSource(_requestTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stall.Token);

        long sent = 0;
        long total = 0;
        // Each piece sent gives the next one the request timeout again; after the last one, the answer has that and the time
        // a proxy needs to pass the body on
        void Sent(int bytes)
        {
            sent += bytes;
            stall.CancelAfter(sent < total
                ? _requestTimeout
                : _requestTimeout + TimeSpan.FromSeconds((double)total / ForwardedBytesPerSecond));
            upload?.Report(new NodeOdxUploadProgress(sent, total));
        }

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(name), "name");
        if (!string.IsNullOrWhiteSpace(optionsJson))
            form.Add(new StringContent(optionsJson, Encoding.UTF8, "application/json"), "options");

        foreach (var path in filePaths)
        {
            var content = new UploadedFileContent(path, Sent);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(content, "images", Path.GetFileName(path));
            total += content.Length;
        }

        HttpResponseMessage response;
        try
        {
            response = await SendAsync(node, client, HttpMethod.Post, BuildUrl(node, "task/new"), form,
                HttpCompletionOption.ResponseHeadersRead, linked.Token);
        }
        catch (OperationCanceledException)
            when (!ct.IsCancellationRequested && stall.IsCancellationRequested && sent < total)
        {
            // Without the cancellation inside: the user is shown the innermost message
            throw new TimeoutException(
                $"The upload to NodeODX node '{node.Id}' stalled: nothing could be sent for {_requestTimeout.TotalSeconds:0} s.");
        }

        using var resp = response;
        stall.CancelAfter(Timeout.InfiniteTimeSpan);

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"NodeODX task/new failed ({(int)resp.StatusCode}): {await ErrorBodyAsync(resp.Content, node, ct)}");

        var body = await ReadAnswerAsync(node, resp.Content, MaxAnswerBytes, ct);

        try
        {
            return ParseNewTaskUuid(body);
        }
        catch (InvalidOperationException ex)
        {
            // The node's own words ("rejected the task: ...") may echo what it was sent
            throw new InvalidOperationException(NodeTokenScrubber.Scrub(ex.Message, node.Token));
        }
    }

    public async Task<NodeOdxTaskInfo> GetTaskInfoAsync(NodeOdxEndpoint node, string uuid, CancellationToken ct)
    {
        using var client = NewClient(node);
        var json = await GetStringAsync(node, client, BuildUrl(node, $"task/{uuid}/info"), ct);
        var info = ParseTaskInfo(json, uuid);
        return info.ErrorMessage == null
            ? info
            : info with { ErrorMessage = Cut(NodeTokenScrubber.Scrub(info.ErrorMessage, node.Token)!) };
    }

    public async Task<IReadOnlyList<string>> GetTaskOutputAsync(
        NodeOdxEndpoint node, string uuid, int sinceLine, CancellationToken ct)
    {
        using var client = NewClient(node);
        var json = await GetStringAsync(node, client,
            BuildUrl(node, $"task/{uuid}/output", ("line", sinceLine.ToString(CultureInfo.InvariantCulture))), ct, MaxOutputBytes);
        var scrub = NodeTokenScrubber.For(node.Token);
        return [.. ParseOutput(json).Select(line => Cut(scrub(line)!))];
    }

    public async Task CancelTaskAsync(NodeOdxEndpoint node, string uuid, CancellationToken ct)
    {
        using var client = NewClient(node);
        using var content = JsonBody(new { uuid });
        try
        {
            using var resp = await SendAsync(node, client, HttpMethod.Post, BuildUrl(node, "task/cancel"), content,
                HttpCompletionOption.ResponseContentRead, ct);
            // best-effort: cancellation is idempotent
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "NodeODX cancel failed for task {Uuid}", uuid);
        }
    }

    public async Task RemoveTaskAsync(NodeOdxEndpoint node, string uuid, CancellationToken ct)
    {
        using var client = NewClient(node);
        using var content = JsonBody(new { uuid });
        try
        {
            using var resp = await SendAsync(node, client, HttpMethod.Post, BuildUrl(node, "task/remove"), content,
                HttpCompletionOption.ResponseContentRead, ct);
            // best-effort cleanup
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "NodeODX remove failed for task {Uuid}", uuid);
        }
    }

    public async Task DownloadAssetAsync(
        NodeOdxEndpoint node, string uuid, string asset, string destFilePath, CancellationToken ct)
    {
        using var client = NewClient(node);
        using var resp = await SendAsync(node, client, HttpMethod.Get, BuildUrl(node, $"task/{uuid}/download/{asset}"),
            null, HttpCompletionOption.ResponseHeadersRead, ct, toStorage: true);

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"NodeODX asset download '{asset}' failed ({(int)resp.StatusCode}): {await ErrorBodyAsync(resp.Content, node, ct)}");

        var budget = _headroom.CreateBudget(_maxAssetBytes, destFilePath, _diskSafetyMarginBytes,
            $"The result of the node is too large; the maximum allowed size is {CommonUtils.GetBytesReadable(_maxAssetBytes)}.");
        await using var source = await resp.Content.ReadAsStreamAsync(ct);
        await using var dest = File.Create(destFilePath);
        await BudgetedCopy.CopyAsync(source, dest, budget, ct,
            read: (buffer, token) => StallGuard.ReadAsync(source, buffer, _requestTimeout, _time, token));
    }

    public async Task<IReadOnlyList<NodeOdxOption>> GetOptionsAsync(NodeOdxEndpoint node, CancellationToken ct)
    {
        using var client = NewClient(node);
        var json = await GetStringAsync(node, client, BuildUrl(node, "options"), ct);
        return ParseOptions(json);
    }

    private static StringContent JsonBody(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    // A node's body in an error message: the first MaxErrorBodyBytes of it, without the token the node may have echoed from
    // the request URL, cut to 512 characters. The token is scrubbed before the cut, which could split a spelling of it
    private async Task<string> ErrorBodyAsync(HttpContent content, NodeOdxEndpoint node, CancellationToken ct)
    {
        var (body, _) = await ReadUpToAsync(content, MaxErrorBodyBytes, ct);
        var scrubbed = NodeTokenScrubber.Scrub(body, node.Token)!;
        return scrubbed.Length <= 512 ? scrubbed : scrubbed[..512];
    }

    private static string Cut(string text) => text.Length <= MaxLineChars ? text : text[..MaxLineChars] + "...";

    private async Task<string> GetStringAsync(NodeOdxEndpoint node, HttpClient client, string url, CancellationToken ct,
        int maxBytes = MaxAnswerBytes)
    {
        using var resp = await SendAsync(node, client, HttpMethod.Get, url, null, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        return await ReadAnswerAsync(node, resp.Content, maxBytes, ct);
    }

    // The whole answer, which a node that answers more than maxBytes does not give
    private async Task<string> ReadAnswerAsync(NodeOdxEndpoint node, HttpContent content, int maxBytes, CancellationToken ct)
    {
        var (text, complete) = await ReadUpToAsync(content, maxBytes, ct);
        return complete
            ? text
            : throw new InvalidOperationException(
                $"NodeODX node '{node.Id}' sent an answer longer than {CommonUtils.GetBytesReadable(maxBytes)}.");
    }

    // The first maxBytes bytes of a body as text, and whether they are all of it: what comes after them is never read. The
    // timeout of the client ends with the headers, so the body has the same time here; like that timeout, it ends as a
    // cancellation the caller did not ask for
    private async Task<(string Text, bool Complete)> ReadUpToAsync(HttpContent content, int maxBytes,
        CancellationToken caller)
    {
        using var deadline = new CancellationTokenSource(_requestTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, deadline.Token);
        var ct = linked.Token;
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        var complete = true;
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            var room = maxBytes - (int)buffer.Length;
            buffer.Write(chunk, 0, Math.Min(read, room));
            if (read > room)
            {
                complete = false;
                break;
            }
        }

        return (Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), complete);
    }

    #region Sending

    /// <summary>
    /// A file of an upload, opened only when its turn to be sent comes, so a source of thousands of files holds one open.
    /// An error names the file, never its place on the server.
    /// </summary>
    private sealed class UploadedFileContent : HttpContent
    {
        private const int PieceBytes = 80 * 1024;

        private readonly string _path;
        private readonly Action<int> _sent;

        public UploadedFileContent(string path, Action<int> sent)
        {
            _path = path;
            _sent = sent;
            Length = Read(() => new FileInfo(path).Length);
        }

        public long Length { get; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context,
            CancellationToken cancellationToken)
        {
            await using var source = Read(() => File.OpenRead(_path));
            var piece = new byte[PieceBytes];
            int read;
            while ((read = await NextPieceAsync(source, piece, cancellationToken)) > 0)
            {
                await stream.WriteAsync(piece.AsMemory(0, read), cancellationToken);
                _sent(read);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = Length;
            return true;
        }

        private IOException Unreadable() => new($"The file '{Path.GetFileName(_path)}' could not be read.");

        // A disk or a share that fails halfway names the file by its place on the server too
        private async ValueTask<int> NextPieceAsync(Stream source, byte[] piece, CancellationToken ct)
        {
            try
            {
                return await source.ReadAsync(piece, ct);
            }
            catch (IOException)
            {
                throw Unreadable();
            }
        }

        private T Read<T>(Func<T> read)
        {
            try
            {
                return read();
            }
            catch (IOException)
            {
                throw Unreadable();
            }
            catch (UnauthorizedAccessException)
            {
                throw Unreadable();
            }
        }
    }

    /// <summary>
    /// Sends one request. A plain node: as the client sends it, redirects included (the handler follows them, as it always
    /// did). A guarded node: the handler follows none, and this method follows those of a read to the same host (http to
    /// https is allowed, https to http is not), up to <see cref="MaxRedirects"/>; any other redirect, and any redirect of
    /// a request that is not a read, is refused with <see cref="NodeOdxRefusedException"/> before the target is requested,
    /// so the token in the URL never reaches another host. An address the guard blocks is refused the same way.
    /// <para>
    /// With <paramref name="toStorage"/> (the download of an asset) a read also follows a redirect to another host, the
    /// object storage a node may serve its files from, when the target is https and the Location does not carry the token:
    /// the target is asked exactly as the node named it, with no token added, through the same guarded handler, so its
    /// address passes the guard of the nodes users add when its connection is opened. The hosts a node URL may have are not
    /// applied to it: they govern the nodes that are saved, not where a node keeps its files.
    /// </para>
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(NodeOdxEndpoint node, HttpClient client, HttpMethod method,
        string url, HttpContent? content, HttpCompletionOption completion, CancellationToken ct, bool toStorage = false)
    {
        if (!node.Guarded)
        {
            using var plain = new HttpRequestMessage(method, url) { Content = content };
            return await client.SendAsync(plain, completion, ct);
        }

        var current = new Uri(url);
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(method, current) { Content = content };
            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, completion, ct);
            }
            catch (HttpRequestException ex) when (BlockedAddress(ex) is { } blocked)
            {
                throw new NodeOdxRefusedException(NodeOdxRefusal.PrivateNetwork, blocked);
            }

            if (!IsRedirect(response.StatusCode) || RedirectTarget(response, current) is not { } redirect)
                return response;

            response.Dispose();
            var (target, location) = redirect;
            var leavesTheHost = !SameHost(current, target);
            var allowed = method == HttpMethod.Get && (leavesTheHost
                ? toStorage && MayFollowToStorage(target, location, node.Token)
                : MayFollow(current, target));
            if (!allowed)
                throw new NodeOdxRefusedException(NodeOdxRefusal.CrossHostRedirect);
            if (redirects >= MaxRedirects)
                throw new NodeOdxRefusedException(NodeOdxRefusal.TooManyRedirects);

            if (leavesTheHost)
                _log.LogInformation("The download of node {NodeId} ({NodeHost}) follows a redirect to {StorageHost}",
                    node.Id, DisplayHostOf(new Uri(url)), DisplayHostOf(target));

            current = target;
        }
    }

    // The place a redirect points to, resolved against the URL that was asked, and the Location as the node sent it: the
    // raw header, because the parsed Location of a response takes "/path" for a file URI on Linux. Null when the answer
    // names no usable place (it is then the answer)
    private static (Uri Target, string Location)? RedirectTarget(HttpResponseMessage response, Uri current) =>
        response.Headers.NonValidated.TryGetValues("Location", out var values) &&
        values.FirstOrDefault() is { Length: > 0 } raw &&
        Uri.TryCreate(current, raw, out var target)
            ? (target, raw)
            : null;

    private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.MovedPermanently
        or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect
        or HttpStatusCode.PermanentRedirect;

    // Letter case ignored
    private static bool SameHost(Uri from, Uri to) =>
        string.Equals(from.IdnHost, to.IdnHost, StringComparison.OrdinalIgnoreCase);

    // The same host; http and https only; never from https to http
    private static bool MayFollow(Uri from, Uri to) =>
        (to.Scheme == Uri.UriSchemeHttp || to.Scheme == Uri.UriSchemeHttps) &&
        SameHost(from, to) &&
        !(from.Scheme == Uri.UriSchemeHttps && to.Scheme == Uri.UriSchemeHttp);

    // Another host serves the file: https only (never http, so never from https to http), and never a Location that carries
    // the token in any spelling, which would hand it to that host
    private static bool MayFollowToStorage(Uri to, string location, string? token) =>
        to.Scheme == Uri.UriSchemeHttps && (string.IsNullOrEmpty(token) || !CarriesToken(location, token));

    // How many times a Location is decoded to find the token: a node that puts its own request URL into a parameter of the
    // Location (the return address of a login page) encodes the escaped token once more
    private const int MaxLocationDecodings = 4;

    // The token in the Location as it is or decoded once or more, until decoding changes nothing
    private static bool CarriesToken(string location, string token)
    {
        var text = location;
        for (var i = 0; i <= MaxLocationDecodings; i++)
        {
            if (text.Contains(token, StringComparison.Ordinal)) return true;
            var decoded = Uri.UnescapeDataString(text);
            if (decoded == text) return false;
            text = decoded;
        }
        return true;
    }

    // The host of a URL as a user is shown it (with the port when it is not the scheme's), without its path or query
    private static string DisplayHostOf(Uri uri) =>
        NodeUrl.TryParse(uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped), out var parsed)
            ? parsed.DisplayHost
            : uri.IdnHost;

    // The guard's refusal, raised while the connection was opened, comes wrapped by the handler
    private static SsrfBlockedException? BlockedAddress(Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
            if (current is SsrfBlockedException blocked)
                return blocked;
        return null;
    }

    #endregion

    #region Parsing (internal for unit tests)

    internal static NodeOdxInfo ParseInfo(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        return new NodeOdxInfo(
            Version: GetString(root, "version"),
            TaskQueueCount: GetInt(root, "taskQueueCount") ?? 0,
            MaxParallelTasks: GetInt(root, "maxParallelTasks") ?? 1,
            Engine: GetString(root, "engine"),
            EngineVersion: GetString(root, "engineVersion"),
            MaxImages: GetInt(root, "maxImages"));
    }

    internal static string ParseNewTaskUuid(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
            throw new InvalidOperationException($"NodeODX rejected the task: {err.GetString()}");
        var uuid = GetString(root, "uuid");
        if (string.IsNullOrWhiteSpace(uuid))
            throw new InvalidOperationException("NodeODX task/new returned no uuid.");
        return uuid!;
    }

    internal static NodeOdxTaskInfo ParseTaskInfo(string json, string uuid)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("error", out var topErr) && topErr.ValueKind == JsonValueKind.String)
            return new NodeOdxTaskInfo(uuid, NodeOdxTaskStatusCode.Failed, topErr.GetString(), 0, 0);

        var code = NodeOdxTaskStatusCode.Queued;
        string? errorMessage = null;
        if (root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object)
        {
            var c = GetInt(status, "code");
            if (c is not null && Enum.IsDefined(typeof(NodeOdxTaskStatusCode), c.Value))
                code = (NodeOdxTaskStatusCode)c.Value;
            errorMessage = GetString(status, "errorMessage");
        }

        return new NodeOdxTaskInfo(
            Uuid: GetString(root, "uuid") ?? uuid,
            StatusCode: code,
            ErrorMessage: errorMessage,
            Progress: GetDouble(root, "progress") ?? 0,
            ImagesCount: GetInt(root, "imagesCount") ?? 0);
    }

    internal static IReadOnlyList<string> ParseOutput(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array) return [];

        var lines = new List<string>(root.GetArrayLength());
        foreach (var el in root.EnumerateArray())
            if (el.ValueKind == JsonValueKind.String)
                lines.Add(el.GetString() ?? string.Empty);
        return lines;
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static int? GetInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n)
            ? n
            : null;

    private static double? GetDouble(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d)
            ? d
            : null;

    private static List<NodeOdxOption> ParseOptions(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array)
            return [];

        var options = new List<NodeOdxOption>(root.GetArrayLength());
        foreach (var el in root.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
                continue;

            var name = GetString(el, "name") ?? string.Empty;
            var type = GetString(el, "type") ?? "string";
            var help = GetString(el, "help");

            // domain: string (unit label) or array (enum choices)
            object? domain = null;
            if (el.TryGetProperty("domain", out var domEl))
            {
                domain = domEl.ValueKind switch
                {
                    JsonValueKind.String => domEl.GetString(),
                    JsonValueKind.Array => (from item in domEl.EnumerateArray()
                        where item.ValueKind == JsonValueKind.String
                        select item.GetString() ?? string.Empty).ToArray(),
                    _ => domain
                };
            }

            // value: default value (can be string, number, bool, null)
            object? value = null;
            if (el.TryGetProperty("value", out var valEl) && valEl.ValueKind != JsonValueKind.Null)
            {
                value = valEl.ValueKind switch
                {
                    JsonValueKind.String => valEl.GetString(),
                    JsonValueKind.Number when valEl.TryGetInt32(out var n) => n,
                    JsonValueKind.Number when valEl.TryGetDouble(out var d) => d,
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => valEl.GetRawText()
                };
            }

            options.Add(new NodeOdxOption(name, type, domain, help, value));
        }

        return options;
    }

    #endregion
}
