using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// Every sentence a user reads about a node comes from <see cref="NodeSentences"/>: the words are fixed, the unreachable
/// reasons are the ones of the list, and none carries a URL, a token or a long dash.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~NodeSentencesTests"
/// </summary>
[TestFixture]
public class NodeSentencesTests
{
    private const string Token = "tok-1234567890abcdef";

    private static IEnumerable<string> Reasons() =>
    [
        NodeUnreachableReason.TimedOutAfter(30).ToString(), NodeUnreachableReason.Refused.ToString(),
        NodeUnreachableReason.NoSuchHost.ToString(), NodeUnreachableReason.Tls.ToString(),
        NodeUnreachableReason.Throttled.ToString(), NodeUnreachableReason.Failed(503).ToString()
    ];

    private static IEnumerable<string> AllSentences() =>
    [
        NodeSentences.NotNode, NodeSentences.TokenRejected, NodeSentences.Redirect, NodeSentences.HostBlocked,
        NodeSentences.PrivateNetwork, NodeSentences.HttpsRequired, NodeSentences.BadUrl, NodeSentences.RetryByRequester,
        NodeSentences.NoneConfigured, NodeSentences.NotConfigured("o_abqle7mn3zpvft2d"), NodeSentences.NotConfigured("default"),
        NodeSentences.NeedsToken("WebODM Lightning"), NodeSentences.NoPersonalToken, NodeSentences.LockedAddress("WebODM Lightning"),
        .. Enum.GetValues<NodeUnreachableKind>().Select(k => NodeSentences.Unreachable(new NodeUnreachableReason(k, 30))),
        .. Enum.GetValues<NodeOdxRefusal>().Select(NodeSentences.ForRefusal)
    ];

    [Test]
    public void TheSentences_AreTheWordsOfTheContract()
    {
        NodeSentences.NotNode.ShouldBe("This URL does not answer as a NodeODX node.");
        NodeSentences.TokenRejected.ShouldBe("The node rejected the token.");
        NodeSentences.Redirect.ShouldBe("The node redirected to another host, which this Hub does not follow.");
        NodeSentences.HostBlocked.ShouldBe("This host is not allowed on this Hub.");
        NodeSentences.PrivateNetwork.ShouldBe("This address is on a private or local network, which this Hub does not allow.");
        NodeSentences.HttpsRequired.ShouldBe("Use an https URL: the token would travel unencrypted.");
        NodeSentences.BadUrl.ShouldBe("Enter a URL with a host and no user name, password, query, or fragment.");
        NodeSentences.RetryByRequester.ShouldBe("Only the user who started this task can retry it: it runs on their own token.");
        NodeSentences.NeedsToken("WebODM Lightning").ShouldBe("Add your token for WebODM Lightning to use this node.");
        NodeSentences.NoPersonalToken.ShouldBe("This node does not take a personal token.");
        NodeSentences.LockedAddress("WebODM Lightning")
            .ShouldBe("The address of a WebODM Lightning node is fixed: make it a custom node to give it another address.");
    }

    // The two sentences the photogrammetry tool answered before the helper existed
    [Test]
    public void TheSentencesTheToolAlreadyUsed_StayAsTheyWere()
    {
        NodeSentences.NoneConfigured.ShouldBe("No NodeODX processing node is configured.");
        NodeSentences.NotConfigured("nope").ShouldBe("NodeODX node 'nope' is not configured.");
    }

    [Test]
    public void AnUnreachableNode_IsToldWithOneOfTheReasonsOfTheList()
    {
        NodeSentences.Unreachable(NodeUnreachableReason.TimedOutAfter(30))
            .ShouldBe("The node could not be reached: timed out after 30 s.");
        NodeSentences.Unreachable(NodeUnreachableReason.Refused).ShouldBe("The node could not be reached: connection refused.");
        NodeSentences.Unreachable(NodeUnreachableReason.NoSuchHost).ShouldBe("The node could not be reached: host not found.");
        NodeSentences.Unreachable(NodeUnreachableReason.Tls).ShouldBe("The node could not be reached: TLS error.");
        NodeSentences.Unreachable(NodeUnreachableReason.Throttled).ShouldBe("The node could not be reached: too many requests.");
        NodeSentences.Unreachable(NodeUnreachableReason.Failed(503)).ShouldBe("The node could not be reached: server error 503.");
        Reasons().Count().ShouldBe(Enum.GetValues<NodeUnreachableKind>().Length);
    }

    [Test]
    public void ARefusalOfTheGuardedClient_IsToldWithTheSentenceOfItsKind()
    {
        NodeSentences.ForRefusal(NodeOdxRefusal.CrossHostRedirect).ShouldBe(NodeSentences.Redirect);
        NodeSentences.ForRefusal(NodeOdxRefusal.PrivateNetwork).ShouldBe(NodeSentences.PrivateNetwork);
        NodeSentences.ForRefusal(NodeOdxRefusal.TooManyRedirects).ShouldBe(NodeSentences.NotNode);

        foreach (var refusal in Enum.GetValues<NodeOdxRefusal>())
            new NodeOdxRefusedException(refusal).Message.ShouldBe(NodeSentences.ForRefusal(refusal));
    }

    [Test]
    public void NoSentence_HoldsAUrlATokenOrALongDash()
    {
        foreach (var sentence in AllSentences())
        {
            sentence.ShouldNotContain("://");
            sentence.ShouldNotContain("token=", Case.Insensitive);
            sentence.ShouldNotContain(Token);
            sentence.ShouldNotContain("—");
            sentence.ShouldNotContain("–");
            sentence.ShouldNotContain("www.", Case.Insensitive);
        }
    }

    [Test]
    public void EverySentence_IsOneSentenceThatEndsWithAFullStop()
    {
        foreach (var sentence in AllSentences())
            sentence.ShouldEndWith(".");
    }
}
