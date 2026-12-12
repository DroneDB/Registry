using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Registry.Web.Hosting;
using Registry.Web.Models.Configuration;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The keys of the nodes users add: their defaults, how they bind from the configuration, and what the validator refuses so a
/// host does not start with a value the feature cannot run with.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~ProcessingPlatformSettingsValidatorTests"
/// </summary>
[TestFixture]
public class ProcessingPlatformSettingsValidatorTests
{
    private static string[] Failures(ProcessingPlatformSettings settings) =>
        [.. new ProcessingPlatformSettingsValidator().Validate(null, settings).Failures ?? []];

    [Test]
    public void TheDefaults_AreTheOnesOfTheContract_AndAreValid()
    {
        var settings = new ProcessingPlatformSettings();

        settings.AllowUserNodes.ShouldBeTrue();
        settings.AllowedRoles.ShouldBeEmpty();
        settings.AllowedOrgs.ShouldBeEmpty();
        settings.MaxNodesPerOrganization.ShouldBe(5);
        settings.AllowInsecureNodeUrls.ShouldBeFalse();
        settings.AllowPrivateNetworkNodes.ShouldBeFalse();
        settings.SsrfAllowedHosts.ShouldBeEmpty();
        settings.NodeAllowedHosts.ShouldBeEmpty();
        settings.NodeProbeMinIntervalSeconds.ShouldBe(10);
        settings.RemoteNodeRequestTimeoutSeconds.ShouldBe(30);
        settings.DisableBuiltInPresets.ShouldBeFalse();
        settings.MaxConcurrentTasksOnUserDefinedNodes.ShouldBeNull();
        Failures(settings).ShouldBeEmpty();

        var node = new NodeOdxNodeConfig();
        node.RequiresUserToken.ShouldBeFalse();
        node.PresetId.ShouldBeNull();
        node.MaxImages.ShouldBeNull();
    }

    [Test]
    public void TheKeys_BindFromTheConfigurationUnderTheProcessingPlatformSection()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AllowUserNodes"] = "false",
            ["AllowedRoles:0"] = "admin",
            ["AllowedOrgs:0"] = "studio",
            ["AllowedOrgs:1"] = "farm",
            ["MaxNodesPerOrganization"] = "2",
            ["AllowInsecureNodeUrls"] = "true",
            ["AllowPrivateNetworkNodes"] = "true",
            ["SsrfAllowedHosts:0"] = "odx.lan",
            ["NodeAllowedHosts:0"] = "spark1.webodm.net",
            ["NodeProbeMinIntervalSeconds"] = "20",
            ["RemoteNodeRequestTimeoutSeconds"] = "45",
            ["DisableBuiltInPresets"] = "true",
            ["MaxConcurrentTasksOnUserDefinedNodes"] = "1",
            ["NodeOdx:0:Id"] = "lightning",
            ["NodeOdx:0:Url"] = "https://spark1.webodm.net",
            ["NodeOdx:0:RequiresUserToken"] = "true",
            ["NodeOdx:0:PresetId"] = "webodm-lightning",
            ["NodeOdx:0:MaxImages"] = "1500"
        }).Build();

        var settings = configuration.Get<ProcessingPlatformSettings>()!;

        settings.AllowUserNodes.ShouldBeFalse();
        settings.AllowedRoles.ShouldBe(["admin"]);
        settings.AllowedOrgs.ShouldBe(["studio", "farm"]);
        settings.MaxNodesPerOrganization.ShouldBe(2);
        settings.AllowInsecureNodeUrls.ShouldBeTrue();
        settings.AllowPrivateNetworkNodes.ShouldBeTrue();
        settings.SsrfAllowedHosts.ShouldBe(["odx.lan"]);
        settings.NodeAllowedHosts.ShouldBe(["spark1.webodm.net"]);
        settings.NodeProbeMinIntervalSeconds.ShouldBe(20);
        settings.RemoteNodeRequestTimeoutSeconds.ShouldBe(45);
        settings.DisableBuiltInPresets.ShouldBeTrue();
        settings.MaxConcurrentTasksOnUserDefinedNodes.ShouldBe(1);
        settings.NodeOdx.Single().ShouldSatisfyAllConditions(
            n => n.RequiresUserToken.ShouldBeTrue(),
            n => n.PresetId.ShouldBe("webodm-lightning"),
            n => n.MaxImages.ShouldBe(1500));
        Failures(settings).ShouldBeEmpty();
    }

    [Test]
    public void TheArchiveEntryRule_IsAsItWas()
    {
        Failures(new ProcessingPlatformSettings { MaxArchiveEntries = 0 }).ShouldHaveSingleItem()
            .ShouldBe("AppSettings:ProcessingPlatform:MaxArchiveEntries is not valid (must be greater than 0)");
    }

    [TestCase(nameof(ProcessingPlatformSettings.MaxNodesPerOrganization), 0)]
    [TestCase(nameof(ProcessingPlatformSettings.MaxNodesPerOrganization), -1)]
    [TestCase(nameof(ProcessingPlatformSettings.NodeProbeMinIntervalSeconds), 0)]
    [TestCase(nameof(ProcessingPlatformSettings.RemoteNodeRequestTimeoutSeconds), 0)]
    [TestCase(nameof(ProcessingPlatformSettings.RemoteNodeRequestTimeoutSeconds), -5)]
    public void ALimitBelowOne_IsRefused_NamingTheKey(string key, int value)
    {
        var settings = new ProcessingPlatformSettings();
        typeof(ProcessingPlatformSettings).GetProperty(key)!.SetValue(settings, value);

        Failures(settings).ShouldHaveSingleItem().ShouldStartWith($"AppSettings:ProcessingPlatform:{key} is not valid");
    }

    [Test]
    public void TheUserTaskLimit_IsNotSetOrAtLeastOne()
    {
        Failures(new ProcessingPlatformSettings { MaxConcurrentTasksOnUserDefinedNodes = null }).ShouldBeEmpty();
        Failures(new ProcessingPlatformSettings { MaxConcurrentTasksOnUserDefinedNodes = 1 }).ShouldBeEmpty();
        Failures(new ProcessingPlatformSettings { MaxConcurrentTasksOnUserDefinedNodes = 0 }).ShouldHaveSingleItem()
            .ShouldContain("MaxConcurrentTasksOnUserDefinedNodes");
    }

    [Test]
    public void ABlankEntryOfAList_IsRefused()
    {
        Failures(new ProcessingPlatformSettings { AllowedRoles = ["admin", " "] }).ShouldHaveSingleItem()
            .ShouldBe("AppSettings:ProcessingPlatform:AllowedRoles has a blank entry");
        Failures(new ProcessingPlatformSettings { AllowedOrgs = [""] }).ShouldHaveSingleItem().ShouldContain("AllowedOrgs");
        Failures(new ProcessingPlatformSettings { NodeAllowedHosts = [""] }).ShouldHaveSingleItem().ShouldContain("NodeAllowedHosts");
        Failures(new ProcessingPlatformSettings { SsrfAllowedHosts = [null!] }).ShouldHaveSingleItem().ShouldContain("SsrfAllowedHosts");
    }

    [TestCase("https://spark1.webodm.net")]
    [TestCase("spark1.webodm.net/odx")]
    [TestCase("http://10.0.0.7")]
    [TestCase("user@host")]
    [TestCase("a b")]
    public void AHostListEntry_IsAHostNotAUrl(string entry)
    {
        Failures(new ProcessingPlatformSettings { NodeAllowedHosts = [entry] }).ShouldHaveSingleItem().ShouldContain("is not a host");
        Failures(new ProcessingPlatformSettings { SsrfAllowedHosts = [entry] }).ShouldHaveSingleItem().ShouldContain("is not a host");
    }

    [TestCase("spark1.webodm.net")]
    [TestCase("10.0.0.7")]
    [TestCase("::1")]
    [TestCase("odx-node")]
    public void AHostListEntry_MayBeANameOrAnAddress(string entry)
    {
        Failures(new ProcessingPlatformSettings { NodeAllowedHosts = [entry], SsrfAllowedHosts = [entry] }).ShouldBeEmpty();
    }

    [Test]
    public void ASharedTokenNode_HasNoTokenOfItsOwn()
    {
        var failures = Failures(new ProcessingPlatformSettings
        {
            NodeOdx =
            [
                new NodeOdxNodeConfig { Id = "ok", Url = "https://a", RequiresUserToken = true },
                new NodeOdxNodeConfig { Id = "server", Url = "https://b", Token = "t" },
                new NodeOdxNodeConfig { Id = "both", Url = "https://c", Token = "t", RequiresUserToken = true }
            ]
        });

        var failure = failures.ShouldHaveSingleItem();
        failure.ShouldStartWith("AppSettings:ProcessingPlatform:NodeOdx:2:Token must be empty when RequiresUserToken is true");
        failure.ShouldNotContain("t\"", customMessage: "the token is not repeated");
    }

    [Test]
    public void TheImageCapAndThePresetOfANode_AreCheckedByIndex()
    {
        var failures = Failures(new ProcessingPlatformSettings
        {
            NodeOdx =
            [
                new NodeOdxNodeConfig { Id = "a", Url = "https://a", MaxImages = 1 },
                new NodeOdxNodeConfig { Id = "b", Url = "https://b", MaxImages = 0, PresetId = " " }
            ]
        });

        failures.Length.ShouldBe(2);
        failures.ShouldContain(f => f.Contains("NodeOdx:1:MaxImages"));
        failures.ShouldContain(f => f.Contains("NodeOdx:1:PresetId"));
    }

    [Test]
    public void TheIdOfASharedTokenNode_IsTheKeyOfTheTokensOfTheUsers_SoItFitsTheirColumn()
    {
        var failures = Failures(new ProcessingPlatformSettings
        {
            NodeOdx =
            [
                new NodeOdxNodeConfig { Id = new string('a', 64), Url = "https://a", RequiresUserToken = true },
                new NodeOdxNodeConfig { Id = new string('b', 65), Url = "https://b", RequiresUserToken = true },
                new NodeOdxNodeConfig { Id = new string('c', 65), Url = "https://c" }
            ]
        });

        var failure = failures.ShouldHaveSingleItem();
        failure.ShouldStartWith("AppSettings:ProcessingPlatform:NodeOdx:1:Id is too long");
    }
}
