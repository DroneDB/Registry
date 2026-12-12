using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.Import;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The capability gate: one GET /info with the candidate token, classified by one method. Each class has its fixtures: the
/// answers real nodes give (a local NodeODX, WebODM Lightning with and without a token) and the ones a URL that is no node
/// gives.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~NodeCapabilityProbeTests"
/// </summary>
[TestFixture]
public class NodeCapabilityProbeTests
{
    private const string Token = "lightning-token-0123456789";
    private const string LocalNodeOdx = """{"version":"2.4.0","taskQueueCount":0,"maxParallelTasks":1,"engine":"odx"}""";
    private const string Lightning =
        """{"version":"1.5.3","taskQueueCount":0,"maxImages":319,"maxParallelTasks":2,"engineVersion":"4.5.4","engine":"lgt"}""";

    private static NodeCapabilityProbe ProbeOver(HttpMessageHandler handler, ProcessingPlatformSettings? settings = null)
    {
        settings ??= new ProcessingPlatformSettings();
        return new NodeCapabilityProbe(NodeClients.Over(handler, settings), Microsoft.Extensions.Options.Options.Create(settings));
    }

    private static Task<NodeProbeResult> Probe(HttpMessageHandler handler, string url = "https://spark1.webodm.net",
        string? token = Token) => ProbeOver(handler).ProbeAsync(url, token, CancellationToken.None);

    private static StubNodeHandler Answering(HttpStatusCode status, string body = "") =>
        new(_ => StubNodeHandler.Json(body, status));

    // ---- verified ----

    [TestCase(LocalNodeOdx, "2.4.0", 0)]
    [TestCase(Lightning, "1.5.3", 0)]
    [TestCase("""{"version":"3.5.3","taskQueueCount":4}""", "3.5.3", 4)]
    public async Task AnswerOfANode_IsVerified(string body, string version, int queue)
    {
        var result = await Probe(Answering(HttpStatusCode.OK, body));

        result.Outcome.ShouldBe(NodeProbeOutcome.Verified);
        result.IsVerified.ShouldBeTrue();
        result.IsNodeState.ShouldBeTrue();
        result.Sentence.ShouldBeNull();
        result.Info!.Version.ShouldBe(version);
        result.Info.TaskQueueCount.ShouldBe(queue);
    }

    [Test]
    public async Task Lightning_ReportsItsImageCap()
    {
        var result = await Probe(Answering(HttpStatusCode.OK, Lightning));

        result.Info!.MaxImages.ShouldBe(319);
        result.Info.Engine.ShouldBe("lgt");
    }

    [Test]
    public async Task TheProbe_AsksInfoOnce_WithTheTokenInTheQuery_AndNoRetry()
    {
        var handler = Answering(HttpStatusCode.ServiceUnavailable);

        await Probe(handler);

        handler.Urls.ShouldBe(["https://spark1.webodm.net/info?token=" + Token]);
        handler.Methods.ShouldBe([HttpMethod.Get]);
    }

    [Test]
    public async Task ANodeWithoutAToken_IsAskedWithoutAParameter()
    {
        var handler = Answering(HttpStatusCode.OK, LocalNodeOdx);

        var result = await Probe(handler, "http://10.0.0.7:3000", token: null);

        result.IsVerified.ShouldBeTrue();
        handler.Urls.ShouldBe(["http://10.0.0.7:3000/info"]);
    }

    [Test]
    public async Task ASubPathNode_IsAskedBelowItsPath()
    {
        var handler = Answering(HttpStatusCode.OK, LocalNodeOdx);

        await Probe(handler, "https://farm.example/odx", token: null);

        handler.Urls.ShouldBe(["https://farm.example/odx/info"]);
    }

    // ---- token rejected ----

    [TestCase(HttpStatusCode.Unauthorized, "")]
    [TestCase(HttpStatusCode.Unauthorized, """{"error":"Invalid authentication token"}""")]
    [TestCase(HttpStatusCode.Forbidden, "")]
    [TestCase(HttpStatusCode.Forbidden, "<html>forbidden</html>")]
    public async Task A401Or403_IsATokenRejected_WhateverTheBody(HttpStatusCode status, string body)
    {
        // WebODM Lightning answers a missing or wrong token with an empty 401: the node is there
        var result = await Probe(Answering(status, body));

        result.Outcome.ShouldBe(NodeProbeOutcome.TokenRejected);
        result.Sentence.ShouldBe(NodeSentences.TokenRejected);
        result.IsNodeState.ShouldBeTrue();
        result.IsVerified.ShouldBeFalse();
    }

    // ---- unreachable ----

    [Test]
    public async Task A429_IsUnreachable_TooManyRequests()
    {
        var result = await Probe(Answering((HttpStatusCode)429));

        result.Outcome.ShouldBe(NodeProbeOutcome.Unreachable);
        result.Sentence.ShouldBe("The node could not be reached: too many requests.");
        result.IsNodeState.ShouldBeTrue();
    }

    [TestCase(HttpStatusCode.InternalServerError, 500)]
    [TestCase(HttpStatusCode.BadGateway, 502)]
    [TestCase(HttpStatusCode.ServiceUnavailable, 503)]
    [TestCase(HttpStatusCode.GatewayTimeout, 504)]
    [TestCase((HttpStatusCode)599, 599)]
    public async Task A5xx_IsUnreachable_WithTheStatus(HttpStatusCode status, int number)
    {
        var result = await Probe(Answering(status, "<html>upstream</html>"));

        result.Outcome.ShouldBe(NodeProbeOutcome.Unreachable);
        result.Sentence.ShouldBe($"The node could not be reached: server error {number}.");
    }

    [Test]
    public async Task ATimeout_IsUnreachable_WithTheSecondsOfTheTimeout()
    {
        // What HttpClient throws when its Timeout elapses
        var handler = new FailingNodeHandler(() => new TaskCanceledException("timed out", new TimeoutException()));

        var result = await ProbeOver(handler, new ProcessingPlatformSettings { RemoteNodeRequestTimeoutSeconds = 12 })
            .ProbeAsync("https://spark1.webodm.net", Token, CancellationToken.None);

        result.Outcome.ShouldBe(NodeProbeOutcome.Unreachable);
        result.Sentence.ShouldBe("The node could not be reached: timed out after 12 s.");
    }

    [Test]
    public async Task ATimeoutBelowTheMinimumOfTheClient_ReportsTheSecondsTheClientUsed()
    {
        var handler = new FailingNodeHandler(() => new TaskCanceledException("timed out", new TimeoutException()));

        var result = await ProbeOver(handler, new ProcessingPlatformSettings { RemoteNodeRequestTimeoutSeconds = 1 })
            .ProbeAsync("https://spark1.webodm.net", Token, CancellationToken.None);

        result.Sentence.ShouldBe("The node could not be reached: timed out after 5 s.", "the client never waits less than 5 s");
    }

    [Test]
    public async Task ARequestTheCallerCanceled_IsCanceled_NotClassified()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var handler = new StubNodeHandler(_ => StubNodeHandler.Json(LocalNodeOdx));

        await Should.ThrowAsync<OperationCanceledException>(
            async () => await ProbeOver(handler).ProbeAsync("https://x.example", null, cts.Token));
    }

    [Test]
    public async Task AConnectionRefused_IsUnreachable()
    {
        var handler = new FailingNodeHandler(() => new HttpRequestException(HttpRequestError.ConnectionError,
            "Connection refused", new SocketException((int)SocketError.ConnectionRefused)));

        var result = await Probe(handler);

        result.Outcome.ShouldBe(NodeProbeOutcome.Unreachable);
        result.Sentence.ShouldBe("The node could not be reached: connection refused.");
    }

    [Test]
    public async Task AHostThatDoesNotResolve_IsUnreachable_HostNotFound()
    {
        var byTheSystem = new FailingNodeHandler(() => new HttpRequestException(HttpRequestError.NameResolutionError,
            "Name or service not known", new SocketException((int)SocketError.HostNotFound)));
        var byTheGuard = new FailingNodeHandler(() => new HttpRequestException(HttpRequestError.ConnectionError,
            "connect failed", new SsrfUnresolvedException("gone.example")));

        foreach (var handler in new HttpMessageHandler[] { byTheSystem, byTheGuard })
        {
            var result = await Probe(handler);

            result.Outcome.ShouldBe(NodeProbeOutcome.Unreachable);
            result.Sentence.ShouldBe("The node could not be reached: host not found.");
        }
    }

    [Test]
    public async Task ATlsFailure_IsUnreachable_TlsError()
    {
        var handler = new FailingNodeHandler(() => new HttpRequestException(HttpRequestError.SecureConnectionError,
            "The SSL connection could not be established", new AuthenticationException("certificate")));

        var result = await Probe(handler);

        result.Outcome.ShouldBe(NodeProbeOutcome.Unreachable);
        result.Sentence.ShouldBe("The node could not be reached: TLS error.");
    }

    [Test]
    public async Task AConnectionThatBreaksWhileTheBodyIsRead_IsUnreachable()
    {
        var handler = new FailingNodeHandler(() => new IOException("The response ended prematurely."));

        var result = await Probe(handler);

        result.Outcome.ShouldBe(NodeProbeOutcome.Unreachable);
    }

    // ---- not a node ----

    [TestCase("<html><body>Welcome to nginx</body></html>")]
    [TestCase("not json")]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("null")]
    [TestCase("[]")]
    [TestCase("\"1.5.3\"")]
    [TestCase("""{}""")]
    [TestCase("""{"version":"1.5.3"}""")]
    [TestCase("""{"taskQueueCount":0}""")]
    [TestCase("""{"version":5,"taskQueueCount":0}""")]
    [TestCase("""{"version":"1.5.3","taskQueueCount":"0"}""")]
    [TestCase("""{"version":null,"taskQueueCount":null}""")]
    [TestCase("""{"message":"hello","loginUrl":"https://webodm.net/r/auth/getToken","registerUrl":null}""")]
    public async Task A200ThatIsNotAnInfoOfANode_IsNotANode(string body)
    {
        var result = await Probe(Answering(HttpStatusCode.OK, body));

        result.Outcome.ShouldBe(NodeProbeOutcome.NotANode);
        result.Sentence.ShouldBe(NodeSentences.NotNode);
        result.IsNodeState.ShouldBeFalse("a URL that is no node changes no row");
        result.Info.ShouldBeNull();
    }

    [TestCase(HttpStatusCode.NotFound)]
    [TestCase(HttpStatusCode.BadRequest)]
    [TestCase(HttpStatusCode.MethodNotAllowed)]
    [TestCase(HttpStatusCode.Gone)]
    [TestCase(HttpStatusCode.NoContent)]
    [TestCase(HttpStatusCode.Accepted)]
    [TestCase(HttpStatusCode.NotModified)]
    [TestCase(HttpStatusCode.MultipleChoices)]
    public async Task AnotherStatus_IsNotANode(HttpStatusCode status)
    {
        var result = await Probe(Answering(status, LocalNodeOdx));

        result.Outcome.ShouldBe(NodeProbeOutcome.NotANode);
        result.Sentence.ShouldBe(NodeSentences.NotNode);
    }

    [Test]
    public async Task ABodyTooBigToBeAnInfo_IsNotANode()
    {
        var body = "{\"version\":\"1\",\"taskQueueCount\":0,\"pad\":\"" + new string('x', 200_000) + "\"}";

        var result = await Probe(Answering(HttpStatusCode.OK, body));

        result.Outcome.ShouldBe(NodeProbeOutcome.NotANode);
    }

    [Test]
    public async Task ABrokenHttpAnswer_IsNotANode()
    {
        var handler = new FailingNodeHandler(() => new HttpRequestException(HttpRequestError.InvalidResponse, "garbage"));

        var result = await Probe(handler);

        result.Outcome.ShouldBe(NodeProbeOutcome.NotANode);
    }

    // ---- redirects ----

    [Test]
    public async Task ASameHostRedirect_IsFollowed_AndTheClassIsThatOfTheFinalAnswer()
    {
        var verified = new StubNodeHandler(request => request.RequestUri!.AbsolutePath == "/info"
            ? StubNodeHandler.Redirect("https://spark1.webodm.net/v2/info?token=" + Token)
            : StubNodeHandler.Json(Lightning));
        var rejected = new StubNodeHandler(request => request.RequestUri!.AbsolutePath == "/info"
            ? StubNodeHandler.Redirect("/v2/info?token=" + Token)
            : StubNodeHandler.Json("", HttpStatusCode.Unauthorized));

        (await Probe(verified)).Outcome.ShouldBe(NodeProbeOutcome.Verified);
        (await Probe(rejected)).Outcome.ShouldBe(NodeProbeOutcome.TokenRejected);
        verified.Urls.Count.ShouldBe(2);
    }

    [Test]
    public async Task AnHttpUrlThatRedirectsToHttps_IsFollowed()
    {
        var handler = new StubNodeHandler(request => request.RequestUri!.Scheme == "http"
            ? StubNodeHandler.Redirect("https://node.example/info", HttpStatusCode.MovedPermanently)
            : StubNodeHandler.Json(LocalNodeOdx));

        var result = await Probe(handler, "http://node.example", token: null);

        result.Outcome.ShouldBe(NodeProbeOutcome.Verified);
    }

    [Test]
    public async Task ACrossHostRedirect_IsNotFollowed_AndTheOtherHostIsNeverAsked()
    {
        var handler = new StubNodeHandler(_ => StubNodeHandler.Redirect("https://evil.example/info?token=" + Token));

        var result = await Probe(handler);

        result.Outcome.ShouldBe(NodeProbeOutcome.CrossHostRedirect);
        result.Sentence.ShouldBe(NodeSentences.Redirect);
        result.IsNodeState.ShouldBeFalse();
        handler.Urls.ShouldBe(["https://spark1.webodm.net/info?token=" + Token]);
    }

    [Test]
    public async Task ARedirectFromHttpsToHttp_IsTreatedAsARefusedRedirect()
    {
        var handler = new StubNodeHandler(_ => StubNodeHandler.Redirect("http://spark1.webodm.net/info"));

        var result = await Probe(handler);

        result.Outcome.ShouldBe(NodeProbeOutcome.CrossHostRedirect);
        handler.Urls.Count.ShouldBe(1);
    }

    [Test]
    public async Task ARedirectLoop_IsNotANode()
    {
        var handler = new StubNodeHandler(request => StubNodeHandler.Redirect(request.RequestUri!.AbsolutePath == "/info" ? "/a" : "/info"));

        var result = await Probe(handler);

        result.Outcome.ShouldBe(NodeProbeOutcome.NotANode);
    }

    [Test]
    public async Task ARedirectWithoutALocation_IsTheAnswer_NotANode()
    {
        var handler = new StubNodeHandler(_ => new HttpResponseMessage(HttpStatusCode.Found));

        (await Probe(handler)).Outcome.ShouldBe(NodeProbeOutcome.NotANode);
    }

    // ---- the guard ----

    [TestCase("http://127.0.0.1:1")]
    [TestCase("https://10.0.0.7")]
    [TestCase("http://169.254.169.254")]
    [TestCase("http://[::1]:3000")]
    public async Task AnAddressThePolicyBlocks_IsAPrivateNetworkRefusal_AndNothingIsDialed(string url)
    {
        var settings = new ProcessingPlatformSettings();
        var guard = new SsrfGuard(SsrfPolicy.ForNodes(settings));
        var handler = SsrfHttpHandler.Create(guard, NodeOdxClient.MaxRedirects, TimeSpan.FromSeconds(5), followRedirects: false);
        var probe = new NodeCapabilityProbe(NodeClients.Over(new StubNodeHttpFactory(handler), settings), Microsoft.Extensions.Options.Options.Create(settings));

        var result = await probe.ProbeAsync(url, Token, CancellationToken.None);

        result.Outcome.ShouldBe(NodeProbeOutcome.PrivateNetwork);
        result.Sentence.ShouldBe(NodeSentences.PrivateNetwork);
        result.IsNodeState.ShouldBeFalse();
    }

    [Test]
    public async Task AHostThatDoesNotExist_IsUnreachable_HostNotFound_OnTheRealHandler()
    {
        // The reserved ".invalid" top-level domain never resolves
        var settings = new ProcessingPlatformSettings();
        var guard = new SsrfGuard(SsrfPolicy.ForNodes(settings));
        var handler = SsrfHttpHandler.Create(guard, NodeOdxClient.MaxRedirects, TimeSpan.FromSeconds(5), followRedirects: false);
        var probe = new NodeCapabilityProbe(NodeClients.Over(new StubNodeHttpFactory(handler), settings), Microsoft.Extensions.Options.Options.Create(settings));

        var result = await probe.ProbeAsync("https://no-such-node.invalid", Token, CancellationToken.None);

        result.Outcome.ShouldBe(NodeProbeOutcome.Unreachable);
        result.Sentence.ShouldBe("The node could not be reached: host not found.");
    }

    // ---- what a result says ----

    [Test]
    public async Task NoSentenceOfAnyClass_HoldsTheTokenOrAUrl()
    {
        var results = new[]
        {
            await Probe(Answering(HttpStatusCode.OK, LocalNodeOdx)),
            await Probe(Answering(HttpStatusCode.Unauthorized)),
            await Probe(Answering(HttpStatusCode.BadGateway, $"proxy error for https://spark1.webodm.net/info?token={Token}")),
            await Probe(Answering(HttpStatusCode.OK, "<html>")),
            await Probe(new StubNodeHandler(_ => StubNodeHandler.Redirect("https://evil.example/info?token=" + Token))),
            await Probe(new FailingNodeHandler(() => new HttpRequestException($"failed https://spark1.webodm.net/info?token={Token}")))
        };

        foreach (var result in results)
        {
            result.Sentence?.ShouldNotContain(Token);
            result.Sentence?.ShouldNotContain("://");
            result.Sentence?.ShouldNotContain("webodm");
        }
    }

    [Test]
    public void Classify_MapsEveryOutcomeOnItsOwn_AndNeedsAResponseOrAFailure()
    {
        NodeCapabilityProbe.Classify(new NodeProbeAnswer(new NodeOdxRawResponse(200, LocalNodeOdx), null), TimeSpan.FromSeconds(30))
            .Outcome.ShouldBe(NodeProbeOutcome.Verified);
        NodeCapabilityProbe.Classify(new NodeProbeAnswer(null, new TimeoutException()), TimeSpan.FromSeconds(30))
            .Sentence.ShouldBe("The node could not be reached: timed out after 30 s.");
        Should.Throw<ArgumentException>(() => NodeCapabilityProbe.Classify(new NodeProbeAnswer(null, null), TimeSpan.Zero));
    }
}
