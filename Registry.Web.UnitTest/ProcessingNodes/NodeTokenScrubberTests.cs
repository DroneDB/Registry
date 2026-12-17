using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The one filter the text of a node call passes: the token value and every <c>token=</c> parameter of a URL are removed,
/// the rest of the text and of the URL stays as it was.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~NodeTokenScrubberTests"
/// </summary>
[TestFixture]
public class NodeTokenScrubberTests
{
    private const string Token = "s3cr3t-Tok/en+1==";

    [TestCase("https://node.example/info?token=abc", "https://node.example/info")]
    [TestCase("https://node.example/info?token=abc&line=5", "https://node.example/info?line=5")]
    [TestCase("https://node.example/task/u/output?line=5&token=abc", "https://node.example/task/u/output?line=5")]
    [TestCase("https://node.example/x?a=1&token=abc&b=2", "https://node.example/x?a=1&b=2")]
    [TestCase("https://node.example/info?TOKEN=abc", "https://node.example/info")]
    [TestCase("GET /info?token=abc HTTP/1.1 failed", "GET /info HTTP/1.1 failed")]
    [TestCase("Cannot GET /info?token=abc", "Cannot GET /info")]
    [TestCase("<a href=\"/info?token=abc\">", "<a href=\"/info\">")]
    [TestCase("failed (https://node.example/info?token=abc)", "failed (https://node.example/info)")]
    [TestCase("token=abc was rejected", " was rejected")]
    [TestCase("nothing to remove here", "nothing to remove here")]
    [TestCase("a notoken=1 parameter", "a notoken=1 parameter")]
    public void ATokenParameter_IsRemovedWhateverItsValue(string text, string expected)
    {
        NodeTokenScrubber.Scrub(text).ShouldBe(expected);
    }

    [Test]
    public void TheTokenValue_IsRemovedWherever_InEverySpellingOfAUrl()
    {
        NodeTokenScrubber.Scrub($"the node said: bad token {Token}", Token).ShouldBe("the node said: bad token [removed]");
        NodeTokenScrubber.Scrub($"echo {System.Uri.EscapeDataString(Token)}", Token).ShouldBe("echo [removed]");
        NodeTokenScrubber.Scrub($"echo {System.Net.WebUtility.UrlEncode(Token)}", Token).ShouldBe("echo [removed]");
        NodeTokenScrubber.Scrub($"twice {Token} and {Token}", Token).ShouldBe("twice [removed] and [removed]");
    }

    [TestCase("s3cr3t-Tok%2fen%2b1%3d%3d")]              // percent escapes with lower case hex digits
    [TestCase("s3cr3t-Tok%2Fen%2b1%3D%3d")]              // upper and lower case mixed
    [TestCase("s3cr3t-Tok/en\\u002B1\\u003D\\u003D")]    // JSON, as System.Text.Json writes it by default
    [TestCase("s3cr3t-Tok/en\\u002b1\\u003d\\u003d")]    // JSON with lower case hex digits
    [TestCase("s3cr3t-Tok\\/en+1==")]                    // JSON with an escaped slash
    [TestCase("s3cr3t-Tok\\u002Fen%2B1\\u003d%3D")]      // JSON and percent escapes in one spelling
    [TestCase("%73%33cr3t-Tok/en+1==")]                  // letters percent-escaped too
    public void TheTokenValue_IsRemoved_InAnyCaseOfItsEscapes_AndInItsJsonSpellings(string spelling)
    {
        var scrubbed = NodeTokenScrubber.Scrub($"the node said: {{\"token\":\"{spelling}\"}}", Token);

        scrubbed.ShouldBe("the node said: {\"token\":\"[removed]\"}");
    }

    [Test]
    public void TheJsonOfAnAnswer_ThatEchoesTheToken_HasNoSpellingOfItLeft()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new { error = $"bad token {Token}" });
        json.ShouldNotContain(Token, Case.Sensitive, "the default encoder escapes the plus sign");

        NodeTokenScrubber.Scrub(json, Token).ShouldBe("""{"error":"bad token [removed]"}""");
    }

    [Test]
    public void TheEscapesOfAToken_ThatAreNotTheToken_AreLeftAlone()
    {
        // The letters of the token are compared as they are: only the hex digits of an escape ignore case
        NodeTokenScrubber.Scrub("S3CR3T-TOK%2FEN%2B1%3D%3D", Token).ShouldBe("S3CR3T-TOK%2FEN%2B1%3D%3D");
        NodeTokenScrubber.Scrub("s3cr3t-Tok%2Fen%2B2%3D%3D", Token).ShouldBe("s3cr3t-Tok%2Fen%2B2%3D%3D");
    }

    [Test]
    public void ATokenWithASpaceOrAQuote_IsRemovedInTheSpellingsOfAFormAndOfJson()
    {
        const string token = "a b\"c\\d";

        NodeTokenScrubber.Scrub("x a+b%22c%5cd x", token).ShouldBe("x [removed] x");
        NodeTokenScrubber.Scrub("x a%20b%22c%5Cd x", token).ShouldBe("x [removed] x");
        NodeTokenScrubber.Scrub("x a b\\\"c\\\\d x", token).ShouldBe("x [removed] x");
        NodeTokenScrubber.Scrub("x a\\u0020b\\u0022c\\u005cd x", token).ShouldBe("x [removed] x");
    }

    [Test]
    public void ATokenInAnUrlAndInTheText_AreBothRemoved()
    {
        var scrubbed = NodeTokenScrubber.Scrub(
            $"https://node.example/info?token={System.Uri.EscapeDataString(Token)}&x=1 answered: {Token} is wrong", Token);

        scrubbed.ShouldBe("https://node.example/info?x=1 answered: [removed] is wrong");
        scrubbed!.ShouldNotContain(Token);
    }

    [TestCase("https://node.example/x?token=a?token=b&line=5", "https://node.example/x?line=5")]
    [TestCase("x?token=a ?token=b&c=1", "x ?c=1")]
    [TestCase("?token=&c=1", "?c=1")]
    [TestCase("?token=a?token=b", "")]
    public void AFirstTokenParameter_GivesItsQuestionMarkToTheParameterThatFollowsIt(string text, string expected)
    {
        NodeTokenScrubber.Scrub(text).ShouldBe(expected);
    }

    // A node's answer made of "?token=" without an ampersand once made the scrubber scan to its end from each of them: about
    // 10^11 steps for these 2 MB. The ceiling is only there to end the test if that comes back; it takes milliseconds
    [Test]
    public async Task AnAnswerOfMegabytesOfTokenParameters_IsScrubbedInTimeThatGrowsWithItsLength_NotWithItsSquare()
    {
        var body = string.Concat(Enumerable.Repeat("?token=", 300_000));

        var scrubbed = await Task.Run(() => NodeTokenScrubber.Scrub(body + " %25 " + body, Token))
            .WaitAsync(TimeSpan.FromSeconds(20));

        scrubbed.ShouldBe(" %25 ");
    }

    [Test]
    public void TheScrubberOfOneToken_ScrubsEachTextAsScrubDoes()
    {
        var scrub = NodeTokenScrubber.For(Token);
        string?[] texts =
        [
            null, "", "plain", $"bad token {Token}", "s3cr3t-Tok%2fen%2b1%3d%3d and s3cr3t-Tok\\u002Fen%2B1\\u003d%3D",
            "https://node.example/info?token=abc&x=1", "no escape here", "%41 then the token s3cr3t-Tok%2Fen%2B1%3D%3D"
        ];

        foreach (var text in texts)
            scrub(text).ShouldBe(NodeTokenScrubber.Scrub(text, Token));
        scrub($"x {Token} y %2F").ShouldBe("x [removed] y %2F");
    }

    [Test]
    public void ANullOrEmptyText_IsLeftAlone()
    {
        NodeTokenScrubber.Scrub(null, Token).ShouldBeNull();
        NodeTokenScrubber.Scrub("", Token).ShouldBe("");
        NodeTokenScrubber.Scrub("text", null).ShouldBe("text");
        NodeTokenScrubber.Scrub("text", "").ShouldBe("text");
    }
}
