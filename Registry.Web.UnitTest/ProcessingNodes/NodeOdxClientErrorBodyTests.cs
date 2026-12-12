using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// What the node client reads of the answer of a node that failed a request: the first
/// <see cref="NodeOdxClient.MaxErrorBodyBytes"/> of it at most, scrubbed of the token and cut to 512 characters, so a node
/// that answers megabytes (made of <c>?token=</c> or of anything else) costs no more than a small answer.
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
                await Task.Run(() => NodeClients.Over(handler).CreateTaskAsync(Node, "t", [image], null, CancellationToken.None))
                    .WaitAsync(TimeSpan.FromSeconds(20)));

            ex.Message.ShouldStartWith("NodeODX task/new failed (500): ");
            ex.Message.Length.ShouldBeLessThanOrEqualTo("NodeODX task/new failed (500): ".Length + 512);
        }
        finally
        {
            File.Delete(image);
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
