using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// What the node client reads of the answer of a node that failed a request: the first
/// <see cref="NodeOdxClient.MaxErrorBodyBytes"/> of it at most, scrubbed of the token and cut to 512 characters, so a node
/// that answers megabytes (made of <c>?token=</c> or of anything else) costs no more than a small answer. And the bounds of
/// what it reads of a node that answers well: the size and the time of an answer, and the size, the free disk space and the
/// stall of a download.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~NodeOdxClientErrorBodyTests"
/// </summary>
[TestFixture]
public class NodeOdxClientErrorBodyTests
{
    private const string Token = "tok-123456";
    private const int Megabytes = 4 * 1024 * 1024;

    private static NodeOdxEndpoint Node => new("n", "https://node.example", Token, null);

    [Test]
    public async Task AFailedAssetDownload_ReadsNoMoreOfTheAnswerThanTheBound_AndTellsItsStartWithoutTheToken()
    {
        var body = new GeneratedBody(Encoding.ASCII.GetBytes($"no such asset, token={Token} "), Megabytes);
        var handler = new StubNodeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StreamContent(body) });
        var dest = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"asset-{Guid.NewGuid():N}.zip");

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await NodeClients.Over(handler).DownloadAssetAsync(Node, "u1", "all.zip", dest, CancellationToken.None));

        body.BytesRead.ShouldBeLessThanOrEqualTo(NodeOdxClient.MaxErrorBodyBytes + 8192,
            "what comes after the bound is never read");
        ex.Message.ShouldStartWith("NodeODX asset download 'all.zip' failed (404): no such asset, ");
        ex.Message.ShouldNotContain(Token);
        ex.Message.Length.ShouldBeLessThanOrEqualTo("NodeODX asset download 'all.zip' failed (404): ".Length + 512);
        File.Exists(dest).ShouldBeFalse();
    }

    // Without the bound and with the scrubber that scanned to the end of a run of "?token=" from each of them, this took hours.
    // The ceiling is only there to end the test if that comes back; it takes milliseconds
    [Test]
    public async Task AFailedTaskNew_WhoseAnswerIsMegabytesOfTokenParameters_FailsAtOnce_WithABoundedMessage()
    {
        var body = string.Concat(Enumerable.Repeat("?token=", Megabytes / 7));
        var handler = new StubNodeHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent(body) });
        var image = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"image-{Guid.NewGuid():N}.jpg");
        await File.WriteAllBytesAsync(image, [0xFF, 0xD8, 0xFF, 0xD9]);

        try
        {
            // On a thread of its own: the stub answers at once, so the call would otherwise run to its end before the wait
            var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
                await Task.Run(() => NodeClients.Over(handler).CreateTaskAsync(Node, "t", [image], null, null, CancellationToken.None))
                    .WaitAsync(TimeSpan.FromSeconds(20)));

            ex.Message.ShouldStartWith("NodeODX task/new failed (500): ");
            ex.Message.Length.ShouldBeLessThanOrEqualTo("NodeODX task/new failed (500): ".Length + 512);
        }
        finally
        {
            File.Delete(image);
        }
    }

    [TestCase(NodeOdxClient.MaxAnswerBytes, false)]
    [TestCase(NodeOdxClient.MaxOutputBytes, true)]
    public async Task AnAnswerWithoutEnd_IsReadNoFurtherThanItsBound(int bound, bool output)
    {
        var body = new GeneratedBody("[\"a line\","u8.ToArray(), long.MaxValue);
        var client = NodeClients.Over(Answering(body));

        await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            if (output) await client.GetTaskOutputAsync(Node, "u1", 0, CancellationToken.None);
            else await client.GetInfoAsync(Node, CancellationToken.None);
        });

        body.BytesRead.ShouldBeLessThanOrEqualTo(bound + 8192);
    }

    /// <summary>The headers came and the body does not: the timeout of the client no longer covers it.</summary>
    [Test]
    public async Task ABodyThatNeverComes_EndsTheRequestAfterTheRequestTimeout_WhoeverAskedWithoutACancellation()
    {
        var time = new FakeTime(DateTime.UtcNow);
        var client = NodeClients.Over(Answering(new StalledBody()), time: time);
        var dest = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"asset-{Guid.NewGuid():N}.zip");

        try
        {
            var answer = client.GetTaskOutputAsync(Node, "u1", 0, CancellationToken.None);
            var download = client.DownloadAssetAsync(Node, "u1", "all.zip", dest, CancellationToken.None);
            answer.IsCompleted.ShouldBeFalse();
            download.IsCompleted.ShouldBeFalse();

            time.Advance(NodeOdxClient.RequestTimeoutFor(new ProcessingPlatformSettings()));

            await Should.ThrowAsync<OperationCanceledException>(() => answer.WaitAsync(TimeSpan.FromSeconds(20)));
            await Should.ThrowAsync<TimeoutException>(() => download.WaitAsync(TimeSpan.FromSeconds(20)));
        }
        finally
        {
            File.Delete(dest);
        }
    }

    [TestCase(1024, long.MaxValue, TestName = "ADownloadWithoutEnd_StopsAtTheLargestOutputOfATask")]
    [TestCase(1L << 40, 8L << 20, TestName = "ADownloadWithoutEnd_StopsBeforeTheDiskIsFull")]
    public async Task ADownloadWithoutEnd_IsStopped(long maxOutputBytes, long freeBytes)
    {
        var dest = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"asset-{Guid.NewGuid():N}.zip");
        var settings = new ProcessingPlatformSettings
        {
            MaxEstimatedOutputBytesPerSubmit = maxOutputBytes, MaxArchiveExtractSizeBytes = 1024, DiskSafetyMarginBytes = 1
        };
        var client = NodeClients.Over(Answering(new GeneratedBody([0x50], long.MaxValue)), settings,
            headroom: TestHeadroom.WithFree(freeBytes, floorMb: 1));

        try
        {
            await Should.ThrowAsync<QuotaExceededException>(() =>
                client.DownloadAssetAsync(Node, "u1", "all.zip", dest, CancellationToken.None));
            new FileInfo(dest).Length.ShouldBeLessThanOrEqualTo(Math.Min(maxOutputBytes, freeBytes));
        }
        finally
        {
            File.Delete(dest);
        }
    }

    [Test]
    public async Task ALineOfTheOutput_IsCut()
    {
        var line = new string('x', NodeOdxClient.MaxLineChars * 3);
        var client = NodeClients.Over(new StubNodeHandler(_ => StubNodeHandler.Json($"[\"{line}\",\"short\"]")));

        var lines = await client.GetTaskOutputAsync(Node, "u1", 0, CancellationToken.None);

        lines.Select(l => l.Length).ShouldBe([NodeOdxClient.MaxLineChars + 3, 5]);
    }

    private static StubNodeHandler Answering(Stream body) =>
        new(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });

    /// <summary>A body whose first byte never comes; a read of it ends only when it is canceled.</summary>
    private sealed class StalledBody : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var never = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (ct.Register(() => never.TrySetCanceled(ct)))
                return await never.Task;
        }
    }

    /// <summary>A body of a given length that repeats a pattern, made as it is read, and that counts what was read of it.</summary>
    private sealed class GeneratedBody(byte[] pattern, long length) : Stream
    {
        private long _position;

        public long BytesRead => _position;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, length - _position);
            for (var i = 0; i < n; i++)
                buffer[offset + i] = pattern[(_position + i) % pattern.Length];
            _position += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
