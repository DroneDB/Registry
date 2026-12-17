using System;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The URL of a node a user adds: the one canonical form it is stored and compared in, what is refused, and the rules of the
/// Hub (https unless allowed, the host list) applied the same way when a URL is saved and when a stored one is used.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~NodeUrlTests"
/// </summary>
[TestFixture]
public class NodeUrlTests
{
    [TestCase("http://x", "http://x", "x")]
    [TestCase("https://x", "https://x", "x")]
    [TestCase("https://x/path/", "https://x/path", "x")]
    [TestCase("https://x/", "https://x", "x")]
    [TestCase("https://x//", "https://x", "x")]
    [TestCase("HTTPS://X:443/", "https://x", "x")]
    [TestCase("HTTP://X:80", "http://x", "x")]
    [TestCase("https://spark1.webodm.net", "https://spark1.webodm.net", "spark1.webodm.net")]
    [TestCase("  https://spark1.webodm.net  ", "https://spark1.webodm.net", "spark1.webodm.net")]
    [TestCase("http://10.0.0.7:3000", "http://10.0.0.7:3000", "10.0.0.7:3000")]
    [TestCase("http://10.0.0.7:3000/odx/", "http://10.0.0.7:3000/odx", "10.0.0.7:3000")]
    [TestCase("https://node.example:8443/a/b", "https://node.example:8443/a/b", "node.example:8443")]
    [TestCase("https://node.example:80", "https://node.example:80", "node.example:80")]
    [TestCase("http://node.example:443", "http://node.example:443", "node.example:443")]
    [TestCase("http://[::1]:3000/", "http://[::1]:3000", "[::1]:3000")]
    [TestCase("https://[2001:db8::7]/odx", "https://[2001:db8::7]/odx", "[2001:db8::7]")]
    [TestCase("http://odx_node:3000", "http://odx_node:3000", "odx_node:3000")]
    [TestCase("http://localhost:3001", "http://localhost:3001", "localhost:3001")]
    [TestCase("https://münchen.example", "https://xn--mnchen-3ya.example", "xn--mnchen-3ya.example")]
    public void AUrlANodeMayHave_IsCanonicalized(string input, string canonical, string displayHost)
    {
        NodeUrl.TryParse(input, out var url).ShouldBeTrue();

        url!.Canonical.ShouldBe(canonical);
        url.DisplayHost.ShouldBe(displayHost);
    }

    [TestCase("https://spark1.webodm.net", true)]
    [TestCase("http://x", false)]
    public void TheSchemeIsTold(string input, bool https)
    {
        NodeUrl.TryParse(input, out var url).ShouldBeTrue();

        url!.IsHttps.ShouldBe(https);
    }

    [Test]
    public void TheHostIsTheBareLowercaseHost_WhateverTheSpelling()
    {
        NodeUrl.TryParse("HTTPS://Node.EXAMPLE:8443/Path", out var named).ShouldBeTrue();
        named!.Host.ShouldBe("node.example");
        named.Port.ShouldBe(8443);
        named.Canonical.ShouldBe("https://node.example:8443/Path", "the path keeps its letter case");

        NodeUrl.TryParse("http://[::1]:3000", out var v6).ShouldBeTrue();
        v6!.Host.ShouldBe("::1");

        NodeUrl.TryParse("https://x", out var plain).ShouldBeTrue();
        plain!.Port.ShouldBe(443);
    }

    [Test]
    public void TheCanonicalForm_IsItsOwnCanonicalForm()
    {
        foreach (var input in new[] { "HTTPS://X:443/", "https://x/path/", "http://10.0.0.7:3000/odx/", "http://[::1]:3000/" })
        {
            NodeUrl.TryParse(input, out var first).ShouldBeTrue();
            NodeUrl.TryParse(first!.Canonical, out var second).ShouldBeTrue();
            second!.Canonical.ShouldBe(first.Canonical);
            second.DisplayHost.ShouldBe(first.DisplayHost);
        }
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("spark1.webodm.net")]
    [TestCase("//spark1.webodm.net")]
    [TestCase("https://")]
    [TestCase("https:///path")]
    [TestCase("ftp://x")]
    [TestCase("file:///etc/passwd")]
    [TestCase("javascript:alert(1)")]
    [TestCase("ws://x")]
    [TestCase("http:/x")]
    [TestCase("https://user:pw@x")]
    [TestCase("https://user@x")]
    [TestCase("https://@x")]
    [TestCase("https://x@y/path")]
    [TestCase("https://x?token=abc")]
    [TestCase("https://x/?token=abc")]
    [TestCase("https://x/path?a=1")]
    [TestCase("https://x?")]
    [TestCase("https://x#frag")]
    [TestCase("https://x/path#")]
    [TestCase("https://x y")]
    [TestCase("https://x\t/")]
    [TestCase("https://x/pa\nth")]
    [TestCase("https://x:0")]
    [TestCase("https://x:65536")]
    [TestCase("https://x:99999999")]
    [TestCase("https://x:abc")]
    [TestCase("https://exa mple.com")]
    [TestCase("https://-x")]
    [TestCase("https://x%20y")]
    [TestCase("https://[fe80::1%25eth0]/")]
    public void AUrlNoNodeMayHave_IsRefused(string? input)
    {
        NodeUrl.TryParse(input, out var url).ShouldBeFalse();
        url.ShouldBeNull();
    }

    [Test]
    public void AnAtSignAfterTheAuthority_IsPartOfThePath_NotAUserName()
    {
        NodeUrl.TryParse("https://x/path@y", out var url).ShouldBeTrue();

        url!.Canonical.ShouldBe("https://x/path@y");
        url.Host.ShouldBe("x");
    }

    [Test]
    public void TheCanonicalForm_IsAtMost400Characters()
    {
        var atTheLimit = "https://x/" + new string('a', 400 - "https://x/".Length);
        NodeUrl.TryParse(atTheLimit, out var url).ShouldBeTrue();
        url!.Canonical.Length.ShouldBe(400);

        NodeUrl.TryParse(atTheLimit + "a", out _).ShouldBeFalse();
        NodeUrl.TryParse("https://x/" + new string('a', 50_000), out _).ShouldBeFalse("a long text is not parsed at all");
    }

    [Test]
    public void ADisplayHost_CarriesNeitherSchemePathNorToken()
    {
        NodeUrl.TryParse("https://node.example:8443/a/b", out var url).ShouldBeTrue();

        url!.DisplayHost.ShouldNotContain("/");
        url.DisplayHost.ShouldNotContain("https");
        url.DisplayHost.Length.ShouldBeLessThanOrEqualTo(260, "the column of the task's node host");
    }

    private static NodeUrlPolicy Policy(Action<ProcessingPlatformSettings>? configure = null)
    {
        var settings = new ProcessingPlatformSettings();
        configure?.Invoke(settings);
        return new NodeUrlPolicy(Microsoft.Extensions.Options.Options.Create(settings));
    }

    [Test]
    public void ByDefault_OnlyAnHttpsUrlPasses()
    {
        var policy = Policy();

        policy.Check("https://spark1.webodm.net").Allowed.ShouldBeTrue();

        var http = policy.Check("http://10.0.0.7:3000");
        http.Allowed.ShouldBeFalse();
        http.Refusal.ShouldBe(NodeUrlRefusal.HttpsRequired);
        http.Sentence.ShouldBe(NodeSentences.HttpsRequired);
        http.Url.ShouldBeNull();
    }

    [Test]
    public void AllowInsecureNodeUrls_LetsAnHttpUrlPass()
    {
        var check = Policy(s => s.AllowInsecureNodeUrls = true).Check("http://10.0.0.7:3000");

        check.Allowed.ShouldBeTrue();
        check.Url!.Canonical.ShouldBe("http://10.0.0.7:3000");
        check.Sentence.ShouldBeNull();
    }

    [Test]
    public void ABadUrl_IsToldBeforeTheSchemeOrTheHost()
    {
        // The rules are told in the order of the form, https, the host list
        var policy = Policy(s => s.NodeAllowedHosts = ["other.example"]);

        policy.Check("http://user:pw@x").Refusal.ShouldBe(NodeUrlRefusal.BadUrl);
        policy.Check("http://x").Refusal.ShouldBe(NodeUrlRefusal.HttpsRequired);
        policy.Check("https://x").Refusal.ShouldBe(NodeUrlRefusal.HostBlocked);
        policy.Check("https://x").Sentence.ShouldBe(NodeSentences.HostBlocked);
        policy.Check(null).Sentence.ShouldBe(NodeSentences.BadUrl);
    }

    [Test]
    public void NodeAllowedHosts_AreComparedAsAWholeHost_IgnoringLetterCase()
    {
        var policy = Policy(s => s.NodeAllowedHosts = ["Spark1.WebODM.net", "10.0.0.7"]);

        policy.Check("https://spark1.webodm.net").Allowed.ShouldBeTrue();
        policy.Check("https://SPARK1.webodm.net:8443/odx").Allowed.ShouldBeTrue("the port and the path are not the host");
        policy.Check("https://10.0.0.7").Allowed.ShouldBeTrue();

        policy.Check("https://webodm.net").Refusal.ShouldBe(NodeUrlRefusal.HostBlocked);
        policy.Check("https://evil.spark1.webodm.net").Refusal.ShouldBe(NodeUrlRefusal.HostBlocked);
        policy.Check("https://spark1.webodm.net.evil.example").Refusal.ShouldBe(NodeUrlRefusal.HostBlocked);
        policy.Check("https://10.0.0.77").Refusal.ShouldBe(NodeUrlRefusal.HostBlocked);
    }

    [Test]
    public void AnEmptyHostList_AllowsEveryHost()
    {
        Policy().Check("https://any.example").Allowed.ShouldBeTrue();
    }

    [Test]
    public void AStoredUrl_FollowsTheSettingsOfTheMomentItIsUsed()
    {
        // A row saved while http was allowed is refused when it is not, and the same settings object allows it again
        var settings = new ProcessingPlatformSettings { AllowInsecureNodeUrls = true };
        var policy = new NodeUrlPolicy(Microsoft.Extensions.Options.Options.Create(settings));
        policy.Check("http://10.0.0.7:3000").Allowed.ShouldBeTrue();

        settings.AllowInsecureNodeUrls = false;
        policy.Check("http://10.0.0.7:3000").Refusal.ShouldBe(NodeUrlRefusal.HttpsRequired);

        settings.AllowInsecureNodeUrls = true;
        policy.Check("http://10.0.0.7:3000").Allowed.ShouldBeTrue();
    }
}
