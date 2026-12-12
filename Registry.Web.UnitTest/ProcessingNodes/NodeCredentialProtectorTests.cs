using System;
using System.IO;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.Import;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The tokens of the nodes users add are stored encrypted, in a Data Protection purpose of their own, on the key ring every
/// host shares: the host that runs a task decrypts what the web host encrypted, and a credential of the imports cannot be
/// read as a node token.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~NodeCredentialProtectorTests"
/// </summary>
[TestFixture]
public sealed class NodeCredentialProtectorTests
{
    private const string Token = "9f1c6b7e-lightning-token-0123456789";

    private static IDataProtectionProvider Process(string? keysPath) =>
        new ServiceCollection()
            .AddSharedDataProtection(new CachingOptions(), new StorageOptions { DataProtectionKeysPath = keysPath })
            .BuildServiceProvider().GetRequiredService<IDataProtectionProvider>();

    private static string NewKeyFolder() => Path.Combine(Path.GetTempPath(), "keyring-" + Guid.NewGuid().ToString("N"));

    [Test]
    public void ATokenRoundTrips_AndTheCiphertextIsNotTheToken()
    {
        var protector = new NodeCredentialProtector(Process(null));

        var ciphertext = protector.Protect(Token);

        ciphertext.ShouldNotContain(Token);
        ciphertext.ShouldNotBe(Token);
        protector.Unprotect(ciphertext).ShouldBe(Token);
    }

    [Test]
    public void TheCiphertextOfAToken_IsFarShorterThanTheColumnThatHoldsIt()
    {
        var ciphertext = new NodeCredentialProtector(Process(null)).Protect(new string('t', 2000));

        ciphertext.Length.ShouldBeLessThan(8192);
    }

    [Test]
    public void TheJobHost_DecryptsWhatTheWebHostEncrypted_WithTheSameKeyFolder()
    {
        var keys = NewKeyFolder();
        try
        {
            var protectedByTheWebHost = new NodeCredentialProtector(Process(keys)).Protect(Token);

            new NodeCredentialProtector(Process(keys)).Unprotect(protectedByTheWebHost).ShouldBe(Token);
        }
        finally
        {
            if (Directory.Exists(keys))
                Directory.Delete(keys, true);
        }
    }

    [Test]
    public void AnotherKeyRing_CannotDecryptIt()
    {
        var keys = NewKeyFolder();
        var otherKeys = NewKeyFolder();
        try
        {
            var ciphertext = new NodeCredentialProtector(Process(keys)).Protect(Token);

            Should.Throw<Exception>(() => new NodeCredentialProtector(Process(otherKeys)).Unprotect(ciphertext));
        }
        finally
        {
            foreach (var folder in new[] { keys, otherKeys })
                if (Directory.Exists(folder))
                    Directory.Delete(folder, true);
        }
    }

    [Test]
    public void TheTokenPurpose_IsNotTheImportPurpose_InEitherDirection()
    {
        var provider = Process(null);
        var node = new NodeCredentialProtector(provider);
        var import = new ImportCredentialProtector(provider);

        Should.Throw<Exception>(() => import.Unprotect(node.Protect(Token)));
        Should.Throw<Exception>(() => node.Unprotect(import.Protect(Token)));
        NodeCredentialProtector.Purpose.ShouldBe("Registry.NodeOdx.Credentials.v1");
    }

    [Test]
    public void AGarbledCiphertext_IsRefused_NotReturnedAsAToken()
    {
        var protector = new NodeCredentialProtector(Process(null));

        Should.Throw<Exception>(() => protector.Unprotect("not a ciphertext"));
    }
}
