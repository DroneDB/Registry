using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.Jobs;
using Shouldly;
using Registry.Web.Test.Support;

namespace Registry.Web.Test;

[TestFixture]
public class NodeOdxTests
{
    #region Parsing

    [Test]
    public void ParseInfo_ReadsFields()
    {
        const string json = """
            {"version":"3.5.3","taskQueueCount":2,"maxParallelTasks":4,"engine":"odm","engineVersion":"3.5.3"}
            """;

        var info = NodeOdxClient.ParseInfo(json);

        info.Version.ShouldBe("3.5.3");
        info.TaskQueueCount.ShouldBe(2);
        info.MaxParallelTasks.ShouldBe(4);
        info.Engine.ShouldBe("odm");
        info.EngineVersion.ShouldBe("3.5.3");
    }

    [Test]
    public void ParseNewTaskUuid_ReturnsUuid()
    {
        NodeOdxClient.ParseNewTaskUuid("""{"uuid":"abc-123"}""").ShouldBe("abc-123");
    }

    [Test]
    public void ParseNewTaskUuid_ThrowsOnError()
    {
        Should.Throw<InvalidOperationException>(
            () => NodeOdxClient.ParseNewTaskUuid("""{"error":"Cannot create task"}"""));
    }

    [Test]
    public void ParseNewTaskUuid_ThrowsWhenMissing()
    {
        Should.Throw<InvalidOperationException>(() => NodeOdxClient.ParseNewTaskUuid("""{}"""));
    }

    [TestCase(10, NodeOdxTaskStatusCode.Queued)]
    [TestCase(20, NodeOdxTaskStatusCode.Running)]
    [TestCase(30, NodeOdxTaskStatusCode.Failed)]
    [TestCase(40, NodeOdxTaskStatusCode.Completed)]
    [TestCase(50, NodeOdxTaskStatusCode.Canceled)]
    public void ParseTaskInfo_MapsStatusCode(int code, NodeOdxTaskStatusCode expected)
    {
        var json = $$"""
            {"uuid":"u1","status":{"code":{{code}}},"progress":42.5,"imagesCount":12}
            """;

        var info = NodeOdxClient.ParseTaskInfo(json, "u1");

        info.StatusCode.ShouldBe(expected);
        info.Progress.ShouldBe(42.5);
        info.ImagesCount.ShouldBe(12);
        info.Uuid.ShouldBe("u1");
    }

    [Test]
    public void ParseTaskInfo_ReadsErrorMessage()
    {
        const string json = """
            {"uuid":"u1","status":{"code":30,"errorMessage":"boom"},"progress":0}
            """;

        var info = NodeOdxClient.ParseTaskInfo(json, "u1");

        info.StatusCode.ShouldBe(NodeOdxTaskStatusCode.Failed);
        info.ErrorMessage.ShouldBe("boom");
    }

    [Test]
    public void ParseTaskInfo_TopLevelErrorBecomesFailed()
    {
        var info = NodeOdxClient.ParseTaskInfo("""{"error":"not found"}""", "u1");

        info.StatusCode.ShouldBe(NodeOdxTaskStatusCode.Failed);
        info.ErrorMessage.ShouldBe("not found");
    }

    [Test]
    public void ParseOutput_ReadsLines()
    {
        var lines = NodeOdxClient.ParseOutput("""["line 1","line 2","line 3"]""");

        lines.Count.ShouldBe(3);
        lines[0].ShouldBe("line 1");
        lines[2].ShouldBe("line 3");
    }

    [Test]
    public void ParseOutput_EmptyArray()
    {
        NodeOdxClient.ParseOutput("[]").Count.ShouldBe(0);
    }

    #endregion

    #region Node registry

    private static IOptions<AppSettings> Settings(params NodeOdxNodeConfig[] nodes)
    {
        var s = new AppSettings
        {
            ProcessingPlatform = new ProcessingPlatformSettings
            {
                NodeOdx = nodes.ToList()
            }
        };
        return Microsoft.Extensions.Options.Options.Create(s);
    }

    [Test]
    public void Registry_ResolveByNull_ReturnsFirst()
    {
        var reg = new NodeOdxNodeRegistry(TestSettings.Options<ProcessingPlatformSettings>(Settings(
            new NodeOdxNodeConfig { Id = "a", Url = "http://a:3000" },
            new NodeOdxNodeConfig { Id = "b", Url = "http://b:3000" })));

        reg.HasNodes.ShouldBeTrue();
        reg.Resolve()!.Id.ShouldBe("a");
    }

    [Test]
    public void Registry_ResolveById()
    {
        var reg = new NodeOdxNodeRegistry(TestSettings.Options<ProcessingPlatformSettings>(Settings(
            new NodeOdxNodeConfig { Id = "a", Url = "http://a:3000" },
            new NodeOdxNodeConfig { Id = "b", Url = "http://b:3000", Token = "t" })));

        var node = reg.Resolve("b");
        node!.Url.ShouldBe("http://b:3000");
        node.Token.ShouldBe("t");
    }

    [Test]
    public void Registry_ResolveUnknown_ReturnsNull()
    {
        var reg = new NodeOdxNodeRegistry(TestSettings.Options<ProcessingPlatformSettings>(Settings(
            new NodeOdxNodeConfig { Id = "a", Url = "http://a:3000" })));

        reg.Resolve("nope").ShouldBeNull();
    }

    [Test]
    public void Registry_EmptyConfig_HasNoNodes()
    {
        var reg = new NodeOdxNodeRegistry(TestSettings.Options<ProcessingPlatformSettings>(Settings()));

        reg.HasNodes.ShouldBeFalse();
        reg.Resolve().ShouldBeNull();
    }

    [Test]
    public void Registry_SkipsNodesWithoutUrl()
    {
        var reg = new NodeOdxNodeRegistry(TestSettings.Options<ProcessingPlatformSettings>(Settings(
            new NodeOdxNodeConfig { Id = "blank", Url = "" },
            new NodeOdxNodeConfig { Id = "ok", Url = "http://ok:3000" })));

        reg.All.Count.ShouldBe(1);
        reg.Resolve()!.Id.ShouldBe("ok");
    }

    #endregion

    #region Client over mocked HTTP

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<HttpRequestMessage> Requests { get; } = [];

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(_responder(request));
        }
    }

    private sealed class StubFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public StubFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private static NodeOdxClient ClientFor(HttpMessageHandler handler) =>
        new(new StubFactory(handler),
            TestSettings.Options<ProcessingPlatformSettings>(Microsoft.Extensions.Options.Options.Create(new AppSettings { ProcessingPlatform = new ProcessingPlatformSettings() })),
            TestHeadroom.Default, NullLogger<NodeOdxClient>.Instance);

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body) };

    [Test]
    public async Task GetInfoAsync_IncludesTokenInQuery()
    {
        var handler = new StubHandler(_ => Json("""{"version":"3.5.3","taskQueueCount":0,"maxParallelTasks":1}"""));
        var client = ClientFor(handler);
        var node = new NodeOdxEndpoint("n", "http://node:3000", "secret", null);

        var info = await client.GetInfoAsync(node, CancellationToken.None);

        info.Version.ShouldBe("3.5.3");
        handler.Requests[0].RequestUri!.ToString().ShouldContain("token=secret");
        handler.Requests[0].RequestUri!.AbsolutePath.ShouldBe("/info");
    }

    [Test]
    public async Task GetTaskOutputAsync_SendsLineCursor()
    {
        var handler = new StubHandler(_ => Json("""["a","b"]"""));
        var client = ClientFor(handler);
        var node = new NodeOdxEndpoint("n", "http://node:3000", null, null);

        var lines = await client.GetTaskOutputAsync(node, "uuid-1", 5, CancellationToken.None);

        lines.Count.ShouldBe(2);
        handler.Requests[0].RequestUri!.Query.ShouldContain("line=5");
    }

    [Test]
    public async Task CreateTaskAsync_PostsMultipartAndReturnsUuid()
    {
        var tempImg = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempImg, "fake-image");
        try
        {
            var handler = new StubHandler(_ => Json("""{"uuid":"task-xyz"}"""));
            var client = ClientFor(handler);
            var node = new NodeOdxEndpoint("n", "http://node:3000", null, null);

            var uuid = await client.CreateTaskAsync(node, "my-task", [tempImg], "[]", null, CancellationToken.None);

            uuid.ShouldBe("task-xyz");
            handler.Requests[0].Method.ShouldBe(HttpMethod.Post);
            handler.Requests[0].RequestUri!.AbsolutePath.ShouldBe("/task/new");
        }
        finally
        {
            File.Delete(tempImg);
        }
    }

    // ---- The upload: the request timeout covers the time without progress, not the upload ----

    // A node that reads the body as slowly as "perPiece" says: the clock moves before each piece is taken, and by
    // "beforeAnswer" once it has them all
    private sealed class SlowReader(FakeTime time, Func<int, TimeSpan> perPiece, TimeSpan beforeAnswer) : HttpMessageHandler
    {
        public long Received { get; private set; }

        public long? ContentLength { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ContentLength = request.Content!.Headers.ContentLength;
            await request.Content.CopyToAsync(new SlowStream(this, time, perPiece), ct);
            time.Advance(beforeAnswer);
            ct.ThrowIfCancellationRequested();
            return Json("""{"uuid":"task-xyz"}""");
        }

        private sealed class SlowStream(SlowReader reader, FakeTime time, Func<int, TimeSpan> perPiece) : MemoryStream
        {
            private int _pieces;

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
            {
                // The headers and the boundaries of the body are small: only the pieces of the files take time
                if (buffer.Length >= 1024)
                    time.Advance(perPiece(_pieces++));
                ct.ThrowIfCancellationRequested();
                reader.Received += buffer.Length;
                return ValueTask.CompletedTask;
            }

            // The headers of the parts come here
            public override void Write(byte[] buffer, int offset, int count) => reader.Received += count;
        }
    }

    private sealed class Sent : IProgress<NodeOdxUploadProgress>
    {
        public readonly List<NodeOdxUploadProgress> All = [];
        public void Report(NodeOdxUploadProgress value) => All.Add(value);
    }

    private const int UploadBytes = 300 * 1024;

    // Uploads one file of UploadBytes, or files of the given sizes
    private static async Task<(string? Uuid, Exception? Failure, Sent Sent, SlowReader Node)> UploadAsync(
        Func<int, TimeSpan> perPiece, TimeSpan beforeAnswer = default, long[]? sizes = null, CancellationToken ct = default)
    {
        var files = new List<string>();
        try
        {
            foreach (var size in sizes ?? [UploadBytes])
            {
                files.Add(Path.GetTempFileName());
                await using var file = File.OpenWrite(files[^1]);
                file.SetLength(size);
            }

            var time = new FakeTime(DateTime.UtcNow);
            var handler = new SlowReader(time, perPiece, beforeAnswer);
            var client = new NodeOdxClient(new StubFactory(handler), Microsoft.Extensions.Options.Options.Create(
                    new ProcessingPlatformSettings { RemoteNodeRequestTimeoutSeconds = 30 }),
                TestHeadroom.Default, NullLogger<NodeOdxClient>.Instance, time);
            var sent = new Sent();
            try
            {
                var uuid = await client.CreateTaskAsync(new NodeOdxEndpoint("n", "http://node:3000", null, null), "t",
                    files, null, sent, ct);
                return (uuid, null, sent, handler);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                return (null, ex, sent, handler);
            }
        }
        finally
        {
            files.ForEach(File.Delete);
        }
    }

    [Test]
    public async Task AnUploadLongerThanTheRequestTimeout_Succeeds_WhileItProgresses()
    {
        // 4 pieces of 20 seconds each: 80 seconds in all, never 30 without progress
        var (uuid, failure, sent, node) = await UploadAsync(_ => TimeSpan.FromSeconds(20));

        failure.ShouldBeNull();
        uuid.ShouldBe("task-xyz");
        sent.All.Count.ShouldBeGreaterThan(1);
        sent.All[^1].ShouldBe(new NodeOdxUploadProgress(UploadBytes, UploadBytes));
        node.Received.ShouldBeGreaterThan(UploadBytes);
    }

    // A node that takes no chunked request needs the length, which an empty file must not break
    [TestCase(new long[] { 0, UploadBytes, 0, 5 }, UploadBytes + 5)]
    [TestCase(new long[] { 0 }, 0)]
    public async Task AnUpload_SaysItsLength_WithAnEmptyFileInIt(long[] sizes, long bytes)
    {
        var (uuid, failure, sent, node) = await UploadAsync(_ => TimeSpan.Zero, sizes: sizes);

        failure.ShouldBeNull();
        uuid.ShouldBe("task-xyz");
        node.ContentLength.ShouldBe(node.Received);
        sent.All.LastOrDefault().ShouldBe(new NodeOdxUploadProgress(bytes, bytes));
    }

    // 30 seconds of the request timeout, and 10 for a proxy that passes 200 MB on
    [TestCase(39, true)]
    [TestCase(41, false)]
    public async Task TheAnswerToABigUpload_HasTheTimeAProxyNeedsToPassItOn(int seconds, bool inTime)
    {
        var (uuid, failure, _, _) = await UploadAsync(_ => TimeSpan.Zero, beforeAnswer: TimeSpan.FromSeconds(seconds),
            sizes: [10 * NodeOdxClient.ForwardedBytesPerSecond]);

        uuid.ShouldBe(inTime ? "task-xyz" : null);
        (failure is OperationCanceledException).ShouldBe(!inTime);
    }

    [Test]
    public async Task AStalledUpload_Fails()
    {
        var (_, failure, sent, _) = await UploadAsync(piece => TimeSpan.FromSeconds(piece == 1 ? 31 : 1));

        failure.ShouldBeOfType<TimeoutException>();
        JobLogText.UserMessage(failure, null)
            .ShouldBe("The upload to NodeODX node 'n' stalled: nothing could be sent for 30 s.");
        sent.All.Count.ShouldBe(1);
    }

    [Test]
    public async Task ACancel_StopsTheUploadAtOnce()
    {
        using var cts = new CancellationTokenSource();

        var (_, failure, sent, _) = await UploadAsync(piece =>
        {
            if (piece == 1)
                cts.Cancel();
            return TimeSpan.Zero;
        }, ct: cts.Token);

        failure.ShouldBeAssignableTo<OperationCanceledException>();
        sent.All.Count.ShouldBe(1);
    }

    [Test]
    public async Task DownloadAssetAsync_WritesFile()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 2, 3, 4])
        });
        var client = ClientFor(handler);
        var node = new NodeOdxEndpoint("n", "http://node:3000", null, null);
        var dest = Path.GetTempFileName();
        try
        {
            await client.DownloadAssetAsync(node, "uuid-1", "all.zip", dest, CancellationToken.None);
            (await File.ReadAllBytesAsync(dest)).Length.ShouldBe(4);
        }
        finally
        {
            File.Delete(dest);
        }
    }

    #endregion
}
