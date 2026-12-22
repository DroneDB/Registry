using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.Import;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The requests to a node a user added go through the guarded client: a redirect is followed only to the same host (http to
/// https allowed, https to http never), never by a request that is not a read, and the target of one that is refused is never
/// requested, so the token in the URL cannot reach another host. The nodes the operator configured keep the plain client.
/// The download of an asset, which may also go to the object storage of a node, is in <see cref="NodeOdxDownloadRedirectTests"/>.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~NodeOdxGuardedClientTests"
/// </summary>
[TestFixture]
public class NodeOdxGuardedClientTests
{
    private const string Info = """{"version":"2.4.0","taskQueueCount":0,"engine":"odx"}""";
    private const string Token = "tok-123456";

    [Test]
    public async Task AGuardedNode_UsesTheGuardedClient_AndAPlainNodeUsesThePlainOne()
    {
        var factory = new StubNodeHttpFactory(new StubNodeHandler(_ => StubNodeHandler.Json(Info)));
        var client = NodeClients.Over(factory);

        await client.GetInfoAsync(new NodeOdxEndpoint("config", "http://odx:3000", null, null), CancellationToken.None);
        await client.GetInfoAsync(NodeClients.Guarded(), CancellationToken.None);

        factory.Names.ShouldBe([NodeOdxClient.PlainHttpClientName, NodeOdxClient.GuardedHttpClientName]);
        NodeOdxClient.PlainHttpClientName.ShouldBe("nodeodx");
    }

    [Test]
    public async Task ASameHostRedirect_IsFollowed_WithAnAbsoluteOrARelativeLocation()
    {
        var handler = new StubNodeHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/info" => StubNodeHandler.Redirect("/v2/info?token=" + Token),
            "/v2/info" => StubNodeHandler.Redirect("https://NODE.example/v3/info?token=" + Token, HttpStatusCode.MovedPermanently),
            _ => StubNodeHandler.Json(Info)
        });

        var info = await NodeClients.Over(handler).GetInfoAsync(NodeClients.Guarded(), CancellationToken.None);

        info.Version.ShouldBe("2.4.0");
        handler.Urls.ShouldBe(
        [
            "https://node.example/info?token=" + Token, "https://node.example/v2/info?token=" + Token,
            "https://node.example/v3/info?token=" + Token
        ]);
    }

    [Test]
    public async Task HttpToHttpsOnTheSameHost_IsFollowed()
    {
        var handler = new StubNodeHandler(request => request.RequestUri!.Scheme == "http"
            ? StubNodeHandler.Redirect("https://node.example:3000/info?token=" + Token, HttpStatusCode.PermanentRedirect)
            : StubNodeHandler.Json(Info));

        var info = await NodeClients.Over(handler)
            .GetInfoAsync(NodeClients.Guarded("http://node.example:3000"), CancellationToken.None);

        info.Version.ShouldBe("2.4.0");
        handler.Urls.Count.ShouldBe(2);
    }

    [Test]
    public async Task HttpsToHttp_IsRefused_AndTheHttpTargetIsNeverRequested()
    {
        var handler = new StubNodeHandler(_ => StubNodeHandler.Redirect("http://node.example/info?token=" + Token));

        var ex = await Should.ThrowAsync<NodeOdxRefusedException>(
            async () => await NodeClients.Over(handler).GetInfoAsync(NodeClients.Guarded(), CancellationToken.None));

        ex.Refusal.ShouldBe(NodeOdxRefusal.CrossHostRedirect);
        handler.Urls.ShouldBe(["https://node.example/info?token=" + Token]);
    }

    [TestCase("https://other.example/info?token=tok-123456")]
    [TestCase("https://node.example.evil.example/info?token=tok-123456")]
    [TestCase("https://sub.node.example/info")]
    [TestCase("https://169.254.169.254/latest/meta-data")]
    [TestCase("http://127.0.0.1:3000/info")]
    [TestCase("ftp://node.example/info")]
    [TestCase("//other.example/info")]
    public async Task ARedirectToAnotherHost_IsRefused_AndTheTargetIsNeverRequested(string location)
    {
        var handler = new StubNodeHandler(_ => StubNodeHandler.Redirect(location));

        var ex = await Should.ThrowAsync<NodeOdxRefusedException>(
            async () => await NodeClients.Over(handler).GetInfoAsync(NodeClients.Guarded(), CancellationToken.None));

        ex.Refusal.ShouldBe(NodeOdxRefusal.CrossHostRedirect);
        ex.Message.ShouldBe(NodeSentences.Redirect);
        handler.Urls.Count.ShouldBe(1, "only the node was asked; the host it named never received a request");
        handler.Urls[0].ShouldStartWith("https://node.example/");
    }

    [Test]
    public async Task ARefusalMessage_HoldsNoUrlAndNoToken()
    {
        var handler = new StubNodeHandler(_ => StubNodeHandler.Redirect("https://other.example/info?token=" + Token));

        var ex = await Should.ThrowAsync<NodeOdxRefusedException>(
            async () => await NodeClients.Over(handler).GetInfoAsync(NodeClients.Guarded(), CancellationToken.None));

        ex.ToString().ShouldNotContain(Token);
        ex.Message.ShouldNotContain("other.example");
        ex.Message.ShouldNotContain("://");
    }

    [Test]
    public async Task ARedirectOfTheTaskCreation_IsAFailure_AndNothingIsSentAgain()
    {
        var image = System.IO.Path.GetTempFileName();
        await System.IO.File.WriteAllTextAsync(image, "image");
        try
        {
            // Even to the same host: a POST with a body is not repeated by a redirect
            var handler = new StubNodeHandler(_ => StubNodeHandler.Redirect("https://node.example/task/new?token=" + Token,
                HttpStatusCode.TemporaryRedirect));

            await Should.ThrowAsync<NodeOdxRefusedException>(async () => await NodeClients.Over(handler)
                .CreateTaskAsync(NodeClients.Guarded(), "t", [image], "[]", null, CancellationToken.None));

            handler.Urls.Count.ShouldBe(1);
            handler.Methods.ShouldBe([HttpMethod.Post]);
        }
        finally
        {
            System.IO.File.Delete(image);
        }
    }

    [Test]
    public async Task ARedirectOfACancelOrARemove_FollowsNothing_AndIsBestEffort()
    {
        var handler = new StubNodeHandler(_ => StubNodeHandler.Redirect("https://other.example/task/cancel"));
        var client = NodeClients.Over(handler);

        await client.CancelTaskAsync(NodeClients.Guarded(), "u1", CancellationToken.None);
        await client.RemoveTaskAsync(NodeClients.Guarded(), "u1", CancellationToken.None);

        handler.Urls.Count.ShouldBe(2, "each call made one request and followed nothing");
        handler.Urls.ShouldAllBe(u => u.StartsWith("https://node.example/"));
    }

    [Test]
    public async Task ARedirectLoop_StopsAfterTheLimit_AsNotANode()
    {
        var handler = new StubNodeHandler(request => StubNodeHandler.Redirect(request.RequestUri!.AbsolutePath == "/a" ? "/b" : "/a"));

        var ex = await Should.ThrowAsync<NodeOdxRefusedException>(async () => await NodeClients.Over(handler)
            .GetInfoAsync(NodeClients.Guarded("https://node.example/a"), CancellationToken.None));

        ex.Refusal.ShouldBe(NodeOdxRefusal.TooManyRedirects);
        handler.Urls.Count.ShouldBe(NodeOdxClient.MaxRedirects + 1);
    }

    [Test]
    public async Task ADownloadOfAGuardedNode_FollowsASameHostRedirect()
    {
        var path = System.IO.Path.GetTempFileName();
        try
        {
            var handler = new StubNodeHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/all.zip", StringComparison.Ordinal)
                ? StubNodeHandler.Redirect("/files/bundle")
                : StubNodeHandler.Json("zip bytes"));

            await NodeClients.Over(handler)
                .DownloadAssetAsync(NodeClients.Guarded(), "u1", "all.zip", path, CancellationToken.None);

            (await System.IO.File.ReadAllTextAsync(path)).ShouldBe("zip bytes");
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // The plain client keeps what it always did: the request goes out as it is; following redirects is the handler's job
    // (the default of the factory), so a plain node's request is never sent twice by this class
    [Test]
    public async Task APlainNode_IsAskedOnce_ByThisClass()
    {
        var handler = new StubNodeHandler(_ => StubNodeHandler.Redirect("https://other.example/info"));

        var ex = await Should.ThrowAsync<HttpRequestException>(async () => await NodeClients.Over(handler)
            .GetInfoAsync(new NodeOdxEndpoint("config", "http://odx:3000", null, null), CancellationToken.None));

        ex.StatusCode.ShouldBe(HttpStatusCode.Found);
        handler.Urls.ShouldBe(["http://odx:3000/info"]);
    }

    // ---- the node's own words pass the scrubber ----

    [Test]
    public async Task ATaskCreationRefusedByTheNode_DoesNotCarryTheTokenTheNodeEchoed()
    {
        var image = System.IO.Path.GetTempFileName();
        await System.IO.File.WriteAllTextAsync(image, "image");
        try
        {
            var handler = new StubNodeHandler(_ => StubNodeHandler.Json(
                $"Cannot POST /task/new?token={Token} for {Token}", HttpStatusCode.BadRequest));

            var ex = await Should.ThrowAsync<InvalidOperationException>(async () => await NodeClients.Over(handler)
                .CreateTaskAsync(NodeClients.Guarded(), "t", [image], null, null, CancellationToken.None));

            ex.Message.ShouldStartWith("NodeODX task/new failed (400): ");
            ex.Message.ShouldNotContain(Token);
            ex.Message.ShouldNotContain("token=");
        }
        finally
        {
            System.IO.File.Delete(image);
        }
    }

    [Test]
    public async Task ATaskTheNodeRejects_DoesNotCarryTheTokenInItsError()
    {
        var image = System.IO.Path.GetTempFileName();
        await System.IO.File.WriteAllTextAsync(image, "image");
        try
        {
            var handler = new StubNodeHandler(_ => StubNodeHandler.Json($$"""{"error":"bad token {{Token}}"}"""));

            var ex = await Should.ThrowAsync<InvalidOperationException>(async () => await NodeClients.Over(handler)
                .CreateTaskAsync(NodeClients.Guarded(), "t", [image], null, null, CancellationToken.None));

            ex.Message.ShouldContain("NodeODX rejected the task: bad token");
            ex.Message.ShouldNotContain(Token);
        }
        finally
        {
            System.IO.File.Delete(image);
        }
    }

    [Test]
    public async Task AFailedTaskOfTheNode_ReportsItsErrorWithoutTheToken()
    {
        var handler = new StubNodeHandler(_ => StubNodeHandler.Json(
            $$"""{"uuid":"u1","status":{"code":30,"errorMessage":"GET /x?token={{Token}} failed"},"progress":10}"""));

        var info = await NodeClients.Over(handler).GetTaskInfoAsync(NodeClients.Guarded(), "u1", CancellationToken.None);

        info.StatusCode.ShouldBe(NodeOdxTaskStatusCode.Failed);
        info.ErrorMessage.ShouldBe("GET /x failed");
    }

    [Test]
    public async Task TheOutputOfTheNode_IsLoggedWithoutTheToken()
    {
        var handler = new StubNodeHandler(_ => StubNodeHandler.Json($$"""["fetching /info?token={{Token}}","plain {{Token}} line","ok"]"""));

        var lines = await NodeClients.Over(handler).GetTaskOutputAsync(NodeClients.Guarded(), "u1", 0, CancellationToken.None);

        lines.ShouldBe(["fetching /info", "plain [removed] line", "ok"]);
    }

    [Test]
    public async Task ADownloadTheNodeRefuses_DoesNotCarryTheTokenInItsError()
    {
        var path = System.IO.Path.GetTempFileName();
        try
        {
            var handler = new StubNodeHandler(_ => StubNodeHandler.Json($"denied {Token}", HttpStatusCode.Forbidden));

            var ex = await Should.ThrowAsync<InvalidOperationException>(async () => await NodeClients.Over(handler)
                .DownloadAssetAsync(NodeClients.Guarded(), "u1", "all.zip", path, CancellationToken.None));

            ex.Message.ShouldContain("failed (403)");
            ex.Message.ShouldNotContain(Token);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Test]
    public void TheInfoOfANode_ReportsItsImageCap_WhenItSaysOne()
    {
        NodeOdxClient.ParseInfo("""{"version":"1.5.3","taskQueueCount":0,"maxImages":319,"maxParallelTasks":2,"engineVersion":"4.5.4","engine":"lgt"}""")
            .MaxImages.ShouldBe(319);
        NodeOdxClient.ParseInfo(Info).MaxImages.ShouldBeNull();
    }

    // ---- the real handler: addresses the policy does not allow are never dialed ----

    private static NodeOdxClient ClientOverTheRealHandler(ProcessingPlatformSettings settings)
    {
        var guard = new SsrfGuard(SsrfPolicy.ForNodes(settings));
        var handler = SsrfHttpHandler.Create(guard, NodeOdxClient.MaxRedirects, TimeSpan.FromSeconds(5), followRedirects: false);
        return NodeClients.Over(new StubNodeHttpFactory(handler), settings);
    }

    [TestCase("http://127.0.0.1:1")]
    [TestCase("http://10.1.2.3:1")]
    [TestCase("http://192.168.0.1:1")]
    [TestCase("http://169.254.169.254")]
    [TestCase("http://[::1]:1")]
    [TestCase("http://[fd00::1]:1")]
    [TestCase("http://[::ffff:169.254.169.254]")]
    public async Task APrivateLoopbackOrMetadataAddress_IsRefused_BeforeAnythingIsDialed(string url)
    {
        var client = ClientOverTheRealHandler(new ProcessingPlatformSettings());

        var ex = await Should.ThrowAsync<NodeOdxRefusedException>(
            async () => await client.ProbeInfoAsync(NodeClients.Guarded(url), CancellationToken.None));

        ex.Refusal.ShouldBe(NodeOdxRefusal.PrivateNetwork);
        ex.Message.ShouldBe(NodeSentences.PrivateNetwork);
    }

    [Test]
    public async Task AProxyAtAPublicAddress_DoesNotTakeTheRequestsOfTheNodesUsersAdd_PastTheGuard()
    {
        // The handler the host gives the client of the nodes users add, with the proxy that HTTPS_PROXY or HTTP_PROXY would
        // give the process: a request through it would open its connection to the proxy, the only address the guard sees
        var settings = new ProcessingPlatformSettings();
        using var handler = new UserNodeHttpHandler(Microsoft.Extensions.Options.Options.Create(settings), NullLoggerFactory.Instance);
        var sockets = handler.InnerHandler.ShouldBeOfType<SocketsHttpHandler>();
        sockets.Proxy = new WebProxy("http://203.0.113.10:3128");
        sockets.ConnectTimeout = TimeSpan.FromSeconds(2);
        var client = NodeClients.Over(new StubNodeHttpFactory(handler), settings);

        var ex = await Should.ThrowAsync<Exception>(
            async () => await client.ProbeInfoAsync(NodeClients.Guarded("http://127.0.0.1:1"), CancellationToken.None));

        ex.ShouldBeOfType<NodeOdxRefusedException>(ex.ToString()).Refusal.ShouldBe(NodeOdxRefusal.PrivateNetwork);
        sockets.UseProxy.ShouldBeFalse();
    }

    [Test]
    public async Task ARefusedAddress_FailsEveryCallOfAGuardedNode_NotOnlyTheProbe()
    {
        var client = ClientOverTheRealHandler(new ProcessingPlatformSettings());
        var node = NodeClients.Guarded("https://169.254.169.254");

        await Should.ThrowAsync<NodeOdxRefusedException>(async () => await client.GetInfoAsync(node, CancellationToken.None));
        await Should.ThrowAsync<NodeOdxRefusedException>(async () => await client.GetOptionsAsync(node, CancellationToken.None));
        await Should.ThrowAsync<NodeOdxRefusedException>(async () => await client.GetTaskInfoAsync(node, "u", CancellationToken.None));
    }

    [Test]
    public async Task AllowPrivateNetworkNodes_LetsALoopbackNodeBeDialed()
    {
        // The address passes the guard: what fails is the connection (nothing listens on port 1), not a refusal
        var client = ClientOverTheRealHandler(new ProcessingPlatformSettings { AllowPrivateNetworkNodes = true });

        var ex = await Should.ThrowAsync<HttpRequestException>(
            async () => await client.ProbeInfoAsync(NodeClients.Guarded("http://127.0.0.1:1"), CancellationToken.None));

        ex.ShouldNotBeOfType<NodeOdxRefusedException>();
    }

    [Test]
    public async Task ARefusalOfTheGuard_IsNotARetriedPollFailure()
    {
        // The poll of a running task retries an HttpRequestException without a status; a refusal must end the run
        var client = ClientOverTheRealHandler(new ProcessingPlatformSettings());

        var ex = await Should.ThrowAsync<Exception>(async () =>
            await client.GetTaskInfoAsync(NodeClients.Guarded("https://10.0.0.1"), "u", CancellationToken.None));

        ex.ShouldNotBeAssignableTo<HttpRequestException>();
        ex.ShouldBeOfType<NodeOdxRefusedException>();
    }
}
