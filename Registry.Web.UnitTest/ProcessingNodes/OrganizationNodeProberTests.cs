using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Processing;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The probe of a node on behalf of the user: the permit is taken right before the request and for no call that makes none,
/// and every outcome class is one line at Information with the outcome, the organization, the node and the host, never the URL
/// or the token.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~OrganizationNodeProberTests"
/// </summary>
[TestFixture]
public sealed class OrganizationNodeProberTests
{
    private const string Token = "tkn-prober-secret";

    private readonly ManualTimeProvider _time = new();
    private readonly CapturingLogger<OrganizationNodeProber> _log = new();
    private Mock<INodeOdxClient> _client = null!;
    private OrganizationNodeProber _prober = null!;

    [SetUp]
    public void SetUp()
    {
        _client = new Mock<INodeOdxClient>();
        var options = Microsoft.Extensions.Options.Options.Create(new ProcessingPlatformSettings());
        var auth = new Mock<IAuthManager>();
        auth.Setup(a => a.GetCurrentUserId()).ReturnsAsync("user-1");
        _prober = new OrganizationNodeProber(new NodeProbeLimiter(options, _time),
            new NodeCapabilityProbe(_client.Object, options), auth.Object, _log);
    }

    private static NodeUrl Url(string url = "https://10.0.0.7:3000/odx") =>
        NodeUrl.TryParse(url, out var parsed) ? parsed : throw new InvalidOperationException(url);

    private void Answers(NodeOdxRawResponse answer) =>
        _client.Setup(c => c.ProbeInfoAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<CancellationToken>())).ReturnsAsync(answer);

    private void Fails(Exception failure) =>
        _client.Setup(c => c.ProbeInfoAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);

    [Test]
    public async Task EveryOutcomeClass_IsOneLineAtInformation_WithTheOutcomeTheOrganizationTheNodeAndTheHost()
    {
        var cases = new (Action Arrange, NodeProbeOutcome Outcome)[]
        {
            (() => Answers(new NodeOdxRawResponse(200, NodeWorld.InfoBody)), NodeProbeOutcome.Verified),
            (() => Answers(new NodeOdxRawResponse(401, "")), NodeProbeOutcome.TokenRejected),
            (() => Answers(new NodeOdxRawResponse(503, "")), NodeProbeOutcome.Unreachable),
            (() => Answers(new NodeOdxRawResponse(200, "<html>")), NodeProbeOutcome.NotANode),
            (() => Fails(new NodeOdxRefusedException(NodeOdxRefusal.CrossHostRedirect)), NodeProbeOutcome.CrossHostRedirect),
            (() => Fails(new NodeOdxRefusedException(NodeOdxRefusal.PrivateNetwork)), NodeProbeOutcome.PrivateNetwork)
        };

        foreach (var (arrange, outcome) in cases)
        {
            arrange();
            _time.Advance(TimeSpan.FromSeconds(11));
            var before = _log.Entries.Count;

            var result = await _prober.ProbeAsync("acme", "o_abcdefghabcdefgh", Url(), Token, CancellationToken.None);

            result.Outcome.ShouldBe(outcome);
            _log.Entries.Count.ShouldBe(before + 1, outcome.ToString());
            var (level, message) = _log.Entries[^1];
            level.ShouldBe(LogLevel.Information);
            message.ShouldContain(outcome.ToString());
            message.ShouldContain("acme");
            message.ShouldContain("o_abcdefghabcdefgh");
            message.ShouldContain("10.0.0.7:3000");
            message.ShouldNotContain("https://");
            message.ShouldNotContain("/odx");
            message.ShouldNotContain(Token);
            message.ShouldNotContain("token=");
        }
    }

    [Test]
    public async Task ANodeThatIsNotCreatedYet_IsLoggedAsNew()
    {
        Answers(new NodeOdxRawResponse(200, NodeWorld.InfoBody));

        await _prober.ProbeAsync("acme", null, Url(), null, CancellationToken.None);

        _log.Entries[^1].Message.ShouldContain("node new at");
    }

    [Test]
    public async Task TheSecondProbeOfAHostInTheInterval_IsRefused_BeforeAnyRequest_AndLogsNothing()
    {
        Answers(new NodeOdxRawResponse(200, NodeWorld.InfoBody));
        await _prober.ProbeAsync("acme", null, Url(), null, CancellationToken.None);
        var requests = _client.Invocations.Count;
        var lines = _log.Entries.Count;

        await Should.ThrowAsync<TooManyRequestsException>(() =>
            _prober.ProbeAsync("acme", null, Url("https://10.0.0.7:4000"), null, CancellationToken.None));

        _client.Invocations.Count.ShouldBe(requests);
        _log.Entries.Count.ShouldBe(lines);
    }

    [Test]
    public async Task ATransportFailure_IsAnUnreachableNode_NotAnException()
    {
        Fails(new HttpRequestException("connection refused", null, null));

        var result = await _prober.ProbeAsync("acme", null, Url(), Token, CancellationToken.None);

        result.Outcome.ShouldBe(NodeProbeOutcome.Unreachable);
        result.Sentence.ShouldBe("The node could not be reached: connection refused.");
    }
}
