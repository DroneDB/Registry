using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Import;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The guard is one rule with two policies: the imports have their keys and the nodes users add have theirs, so a host opened
/// to one is not opened to the other. IP literals are used so no DNS lookup is made.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~SsrfPolicyTests"
/// </summary>
[TestFixture]
public class SsrfPolicyTests
{
    private static SsrfGuard ImportGuard(ImportSettings? import = null) => new(SsrfPolicy.ForImport(import ?? new ImportSettings()));

    private static SsrfGuard NodeGuard(ProcessingPlatformSettings? platform = null) =>
        new(SsrfPolicy.ForNodes(platform ?? new ProcessingPlatformSettings()));

    [TestCase("127.0.0.1")]
    [TestCase("10.1.2.3")]
    [TestCase("192.168.1.1")]
    [TestCase("172.16.0.1")]
    [TestCase("169.254.169.254")]
    [TestCase("::1")]
    [TestCase("fd00::1")]
    [TestCase("::ffff:169.254.169.254")]
    public async Task ByDefault_ANodeMayNotUseAPrivateLoopbackOrMetadataAddress(string host)
    {
        var ex = await Should.ThrowAsync<SsrfBlockedException>(
            async () => await NodeGuard().ResolveAndAssertAsync(host, CancellationToken.None));

        ex.Host.ShouldBe(host);
    }

    [Test]
    public async Task APublicAddress_IsAllowedForANode()
    {
        var addresses = await NodeGuard().ResolveAndAssertAsync("8.8.8.8", CancellationToken.None);

        addresses.ShouldBe([System.Net.IPAddress.Parse("8.8.8.8")]);
    }

    [Test]
    public async Task AllowPrivateNetworkNodes_OpensEveryPrivateAddress_ToTheNodes()
    {
        var guard = NodeGuard(new ProcessingPlatformSettings { AllowPrivateNetworkNodes = true });

        foreach (var host in new[] { "10.1.2.3", "127.0.0.1", "192.168.1.1", "169.254.169.254" })
            await Should.NotThrowAsync(async () => await guard.ResolveAndAssertAsync(host, CancellationToken.None));
    }

    [Test]
    public async Task TheNodeAllowedHostList_OpensOnlyTheListedHost()
    {
        var guard = NodeGuard(new ProcessingPlatformSettings { SsrfAllowedHosts = ["10.1.2.3"] });

        await Should.NotThrowAsync(async () => await guard.ResolveAndAssertAsync("10.1.2.3", CancellationToken.None));
        await Should.ThrowAsync<SsrfBlockedException>(
            async () => await guard.ResolveAndAssertAsync("10.1.2.4", CancellationToken.None));
    }

    [Test]
    public async Task TheImportKeys_DoNotOpenTheNodes()
    {
        // The import allows every private address and lists one host; the nodes' own keys are untouched
        var import = new ImportSettings { SsrfAllowPrivateNetworks = true, SsrfAllowedHosts = ["10.1.2.3"] };
        var platform = new ProcessingPlatformSettings();

        await Should.NotThrowAsync(async () => await ImportGuard(import).ResolveAndAssertAsync("10.1.2.3", CancellationToken.None));
        await Should.NotThrowAsync(async () => await ImportGuard(import).ResolveAndAssertAsync("127.0.0.1", CancellationToken.None));

        await Should.ThrowAsync<SsrfBlockedException>(
            async () => await NodeGuard(platform).ResolveAndAssertAsync("10.1.2.3", CancellationToken.None));
        await Should.ThrowAsync<SsrfBlockedException>(
            async () => await NodeGuard(platform).ResolveAndAssertAsync("127.0.0.1", CancellationToken.None));
    }

    [Test]
    public async Task TheNodeKeys_DoNotOpenTheImports()
    {
        var import = new ImportSettings();
        var platform = new ProcessingPlatformSettings { AllowPrivateNetworkNodes = true, SsrfAllowedHosts = ["10.1.2.3"] };

        await Should.NotThrowAsync(async () => await NodeGuard(platform).ResolveAndAssertAsync("10.1.2.3", CancellationToken.None));
        await Should.NotThrowAsync(async () => await NodeGuard(platform).ResolveAndAssertAsync("127.0.0.1", CancellationToken.None));

        await Should.ThrowAsync<SsrfBlockedException>(
            async () => await ImportGuard(import).ResolveAndAssertAsync("10.1.2.3", CancellationToken.None));
        await Should.ThrowAsync<SsrfBlockedException>(
            async () => await ImportGuard(import).ResolveAndAssertAsync("127.0.0.1", CancellationToken.None));
    }

    [Test]
    public async Task AnImportRefusal_KeepsItsWording_AndANodeRefusalDoesNotUseIt()
    {
        var import = await Should.ThrowAsync<ArgumentException>(
            async () => await ImportGuard().AssertAllowedAsync("10.1.2.3", CancellationToken.None));
        var node = await Should.ThrowAsync<ArgumentException>(
            async () => await NodeGuard().AssertAllowedAsync("10.1.2.3", CancellationToken.None));

        import.Message.ShouldBe(
            "This server cannot import from local or private network addresses (10.1.2.3). Use the public address of the registry.");
        node.Message.ShouldBe("This address is on a private or local network, which this Hub does not allow.");
        node.Message.ShouldNotContain("import", Case.Insensitive);
        node.Message.ShouldNotContain("10.1.2.3");
    }

    [Test]
    public async Task AGuardRefusal_IsAnArgumentException_AsTheImportsAlwaysCaughtIt()
    {
        await Should.ThrowAsync<SsrfBlockedException>(
            async () => await ImportGuard().ResolveAndAssertAsync("127.0.0.1", CancellationToken.None));

        new SsrfBlockedException("h", "m").ShouldBeAssignableTo<ArgumentException>();
        new SsrfUnresolvedException("h").ShouldBeAssignableTo<ArgumentException>();
    }

    [Test]
    public void ThePolicy_ReadsItsSettingsWhenAHostIsJudged()
    {
        var platform = new ProcessingPlatformSettings();
        var policy = SsrfPolicy.ForNodes(platform);
        policy.Bypasses("10.1.2.3").ShouldBeFalse();

        platform.AllowPrivateNetworkNodes = true;

        policy.Bypasses("10.1.2.3").ShouldBeTrue();
    }
}
