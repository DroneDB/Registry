using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.Import;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The download of an asset of a node a user added may be redirected to another host: WebODM Lightning answers
/// <c>task/{uuid}/download/all.zip</c> with a 301 to its object storage. That redirect is followed when the target is https
/// and the Location does not carry the token, exactly as the node gave it and with nothing of the node's added, through the
/// guarded handler, so the storage host passes the guard of the nodes users add; the cap on redirects holds. Every other
/// request keeps the rules of <see cref="NodeOdxGuardedClientTests"/>.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~NodeOdxDownloadRedirectTests"
/// </summary>
[TestFixture]
public class NodeOdxDownloadRedirectTests
{
    private const string Token = "tok-123456";
    private const string Zip = "zip bytes";

    private string _path = null!;

    [SetUp]
    public void SetUp() => _path = Path.GetTempFileName();

    [TearDown]
    public void TearDown() => File.Delete(_path);

    [TestCase("https://wln.s4.example/u1/all.zip")]
    [TestCase("https://wln.s4.example/u1/all.zip?X-Amz-Expires=600&X-Amz-Security-Token=abc%2Fdef&X-Amz-Signature=0f1e")]
    [TestCase("https://wln.s4.example:8443/u1/all.zip")]
    public async Task ADownloadRedirectedToAnotherHttpsHost_IsFollowed_AndThatHostNeverReceivesTheToken(string location)
    {
        var storageRequests = new List<HttpRequestMessage>();
        var handler = new StubNodeHandler(request =>
        {
            if (request.RequestUri!.Host == "node.example")
                return StubNodeHandler.Redirect(location, HttpStatusCode.MovedPermanently);
            storageRequests.Add(request);
            return StubNodeHandler.Json(Zip);
        });
        var log = new CapturingLogger();

        await NodeClients.Over(handler, log: log)
            .DownloadAssetAsync(NodeClients.Guarded(), "u1", "all.zip", _path, CancellationToken.None);

        (await File.ReadAllTextAsync(_path)).ShouldBe(Zip);
        handler.Urls.ShouldBe(["https://node.example/task/u1/download/all.zip?token=" + Token, location],
            "the node was asked with the token, the storage host as the node named it");
        var asked = storageRequests.ShouldHaveSingleItem();
        asked.RequestUri!.Query.ShouldNotContain("token=" + Token);
        asked.RequestUri.ToString().ShouldNotContain(Token);
        asked.Headers.Authorization.ShouldBeNull();
        asked.Headers.Contains("Cookie").ShouldBeFalse();
        asked.Headers.SelectMany(h => h.Value).ShouldAllBe(value => !value.Contains(Token));

        // One line, with the node and the two hosts, and nothing of the URLs past their hosts
        var line = log.Entries.ShouldHaveSingleItem();
        line.Level.ShouldBe(LogLevel.Information);
        line.Text.ShouldContain("probe");
        line.Text.ShouldContain("node.example");
        line.Text.ShouldContain(new Uri(location).Port == 443 ? "wln.s4.example" : "wln.s4.example:8443");
        line.Text.ShouldNotContain(Token);
        line.Text.ShouldNotContain("?");
        line.Text.ShouldNotContain("all.zip");
    }

    [Test]
    public async Task AStorageHostThatRedirectsOnItsOwnHost_IsFollowed()
    {
        var handler = new StubNodeHandler(request => request.RequestUri!.Host switch
        {
            "node.example" => StubNodeHandler.Redirect("https://storage.example/u1/all.zip"),
            _ when request.RequestUri.AbsolutePath == "/u1/all.zip" => StubNodeHandler.Redirect("/blobs/7"),
            _ => StubNodeHandler.Json(Zip)
        });

        await NodeClients.Over(handler).DownloadAssetAsync(NodeClients.Guarded(), "u1", "all.zip", _path, CancellationToken.None);

        (await File.ReadAllTextAsync(_path)).ShouldBe(Zip);
        handler.Urls.Skip(1).ShouldBe(["https://storage.example/u1/all.zip", "https://storage.example/blobs/7"]);
    }

    [TestCase("https://node.example", "http://storage.example/u1/all.zip")]
    [TestCase("http://node.example", "http://storage.example/u1/all.zip")]
    [TestCase("http://node.example", "//storage.example/u1/all.zip")]
    [TestCase("https://node.example", "ftp://storage.example/u1/all.zip")]
    public async Task ADownloadRedirectedToAnotherHostOverAnythingButHttps_IsRefused_AndTheTargetIsNeverRequested(
        string node, string location)
    {
        var handler = new StubNodeHandler(_ => StubNodeHandler.Redirect(location));

        var ex = await Should.ThrowAsync<NodeOdxRefusedException>(async () => await NodeClients.Over(handler)
            .DownloadAssetAsync(NodeClients.Guarded(node), "u1", "all.zip", _path, CancellationToken.None));

        ex.Refusal.ShouldBe(NodeOdxRefusal.CrossHostRedirect);
        ex.Message.ShouldBe(NodeSentences.Redirect);
        handler.Urls.Count.ShouldBe(1);
    }

    [TestCase("a+b/c=9", "https://storage.example/all.zip?token=a+b/c=9")]
    [TestCase("a+b/c=9", "https://storage.example/all.zip?token=a%2Bb%2Fc%3D9")]
    [TestCase("a+b/c=9", "https://storage.example/all.zip?t=a%2bb%2fc%3d9")]
    [TestCase("a+b/c=9", "https://storage.example/a%2Bb%2Fc%3D9/all.zip")]
    [TestCase(Token, "https://storage.example/all.zip?token=" + Token)]
    [TestCase("a+b/c=9", "https://auth.example/?rd=https%3A%2F%2Fnode.example%2Fx%3Ftoken%3Da%252Bb%252Fc%253D9")]
    [TestCase("a+b/c=9", "https://auth.example/?rd=a%25252Bb%25252Fc%25253D9")]
    public async Task ADownloadRedirectedToAnotherHostWithTheTokenInTheLocation_IsRefused(string token, string location)
    {
        var handler = new StubNodeHandler(_ => StubNodeHandler.Redirect(location));

        var ex = await Should.ThrowAsync<NodeOdxRefusedException>(async () => await NodeClients.Over(handler)
            .DownloadAssetAsync(NodeClients.Guarded(token: token), "u1", "all.zip", _path, CancellationToken.None));

        ex.Refusal.ShouldBe(NodeOdxRefusal.CrossHostRedirect);
        handler.Urls.Count.ShouldBe(1, "the storage host never received the token");
    }

    [Test]
    public async Task CrossHostRedirectsOfADownload_StopAfterTheLimit()
    {
        // Another host at every hop; after 50 the file is served, so a client without the cap downloads it instead of looping
        var hop = 0;
        var handler = new StubNodeHandler(_ => ++hop <= 50
            ? StubNodeHandler.Redirect($"https://s{hop}.example/all.zip")
            : StubNodeHandler.Json(Zip));

        var ex = await Should.ThrowAsync<NodeOdxRefusedException>(async () => await NodeClients.Over(handler)
            .DownloadAssetAsync(NodeClients.Guarded(), "u1", "all.zip", _path, CancellationToken.None));

        ex.Refusal.ShouldBe(NodeOdxRefusal.TooManyRedirects);
        handler.Urls.Count.ShouldBe(NodeOdxClient.MaxRedirects + 1);
    }

    // The reads that are not a download keep the same-host rule, whatever the target
    [TestCase("probe")]
    [TestCase("info")]
    [TestCase("options")]
    [TestCase("task info")]
    [TestCase("task output")]
    public async Task AReadThatIsNotADownload_RedirectedToAnotherHttpsHost_IsStillRefused(string call)
    {
        var handler = new StubNodeHandler(_ => StubNodeHandler.Redirect("https://storage.example/u1/all.zip"));
        var client = NodeClients.Over(handler);
        var node = NodeClients.Guarded();

        var ex = await Should.ThrowAsync<NodeOdxRefusedException>(async () =>
        {
            switch (call)
            {
                case "probe": await client.ProbeInfoAsync(node, CancellationToken.None); break;
                case "info": await client.GetInfoAsync(node, CancellationToken.None); break;
                case "options": await client.GetOptionsAsync(node, CancellationToken.None); break;
                case "task info": await client.GetTaskInfoAsync(node, "u1", CancellationToken.None); break;
                default: await client.GetTaskOutputAsync(node, "u1", 0, CancellationToken.None); break;
            }
        });

        ex.Refusal.ShouldBe(NodeOdxRefusal.CrossHostRedirect);
        ex.Message.ShouldBe(NodeSentences.Redirect);
        handler.Urls.Count.ShouldBe(1);
    }

    [Test]
    public async Task ATaskCreationRedirectedToAnotherHttpsHost_IsStillAFailure()
    {
        var image = Path.GetTempFileName();
        try
        {
            var handler = new StubNodeHandler(_ =>
                StubNodeHandler.Redirect("https://storage.example/task/new", HttpStatusCode.TemporaryRedirect));

            await Should.ThrowAsync<NodeOdxRefusedException>(async () => await NodeClients.Over(handler)
                .CreateTaskAsync(NodeClients.Guarded(), "t", [image], null, null, CancellationToken.None));

            handler.Methods.ShouldBe([HttpMethod.Post]);
        }
        finally
        {
            File.Delete(image);
        }
    }

    // ---- the real handler: the storage host passes the guard of the nodes users add ----

    // A node on this machine (allowed by name), whose download redirects to the given https address: the guard refuses the
    // address when the connection to it is opened, before anything is sent there
    [TestCase("https://127.0.0.1:{port}/u1/all.zip")]
    [TestCase("https://10.1.2.3/u1/all.zip")]
    [TestCase("https://169.254.169.254/latest/meta-data")]
    [TestCase("https://[::1]:{port}/u1/all.zip")]
    public async Task ADownloadRedirectedToAPrivateLoopbackOrMetadataAddress_IsRefusedByTheGuard(string location)
    {
        using var node = LoopbackNode.Start(_ => "");
        using var redirecting = LoopbackNode.Start(_ => LoopbackNode.Redirect(location.Replace("{port}", node.Port.ToString(CultureInfo.InvariantCulture))));
        var settings = new ProcessingPlatformSettings { SsrfAllowedHosts = ["localhost"] };
        var guard = new SsrfGuard(SsrfPolicy.ForNodes(settings));
        using var sockets = SsrfHttpHandler.Create(guard, NodeOdxClient.MaxRedirects, TimeSpan.FromSeconds(5),
            followRedirects: false, useProxy: false);
        var client = NodeClients.Over(new StubNodeHttpFactory(sockets), settings);

        var ex = await Should.ThrowAsync<NodeOdxRefusedException>(async () => await client.DownloadAssetAsync(
            NodeClients.Guarded($"http://localhost:{redirecting.Port}"), "u1", "all.zip", _path, CancellationToken.None));

        ex.Refusal.ShouldBe(NodeOdxRefusal.PrivateNetwork);
        redirecting.Targets.ShouldHaveSingleItem().ShouldStartWith("/task/u1/download/all.zip?token=");
        node.Targets.ShouldBeEmpty("the guard dialed nothing at the refused address");
    }

    /// <summary>The lines a client wrote, with their level.</summary>
    private sealed class CapturingLogger : ILogger<NodeOdxClient>
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
