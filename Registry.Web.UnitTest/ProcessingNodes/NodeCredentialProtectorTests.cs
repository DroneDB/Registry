using System;
using System.Security.Cryptography;
using NUnit.Framework;
using Registry.Web.Exceptions;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.Import;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The tokens of the nodes users add are stored encrypted, in a Data Protection purpose of their own, on the key ring every
/// host shares in the registry database: the host that runs a task decrypts what the web host encrypted, and a credential
/// of the imports cannot be read as a node token.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~NodeCredentialProtectorTests"
/// </summary>
[TestFixture]
public sealed class NodeCredentialProtectorTests
{
    private const string Token = "9f1c6b7e-lightning-token-0123456789";

    private KeyRingDatabase _database = null!;

    [SetUp]
    public void SetUp() => _database = new KeyRingDatabase();

    [TearDown]
    public void TearDown() => _database.Dispose();

    [Test]
    public void ATokenRoundTrips_AndTheCiphertextIsNotTheToken()
    {
        var protector = new NodeCredentialProtector(_database.Process());

        var ciphertext = protector.Protect(Token);

        ciphertext.ShouldNotContain(Token);
        ciphertext.ShouldNotBe(Token);
        protector.Unprotect(ciphertext).ShouldBe(Token);
    }

    [Test]
    public void TheCiphertextOfAToken_IsFarShorterThanTheColumnThatHoldsIt()
    {
        var ciphertext = new NodeCredentialProtector(_database.Process()).Protect(new string('t', 2000));

        ciphertext.Length.ShouldBeLessThan(8192);
    }

    [Test]
    public void TheJobHost_DecryptsWhatTheWebHostEncrypted_WithTheSameRegistryDatabase()
    {
        var protectedByTheWebHost = new NodeCredentialProtector(_database.Process()).Protect(Token);

        new NodeCredentialProtector(_database.Process()).Unprotect(protectedByTheWebHost).ShouldBe(Token);
    }

    [Test]
    public void ATokenWhoseKeyIsGone_IsRefusedWithWhatToDo_NotAsAServerError()
    {
        // The key ring was lost, or the database is the copy of another deployment: the token cannot be read, and the one
        // who uses the node is told to enter it again
        using var otherDeployment = new KeyRingDatabase();
        var ciphertext = new NodeCredentialProtector(_database.Process()).Protect(Token);

        var refusal = Should.Throw<BadRequestException>(() => new NodeCredentialProtector(otherDeployment.Process()).Unprotect(ciphertext));

        refusal.Message.ShouldBe(NodeSentences.TokenUnreadable);
        refusal.InnerException.ShouldBeOfType<CryptographicException>();
    }

    [Test]
    public void TheKeyRingOfAnotherDeployment_CannotDecryptIt()
    {
        using var otherDeployment = new KeyRingDatabase();

        var ciphertext = new NodeCredentialProtector(_database.Process()).Protect(Token);

        Should.Throw<Exception>(() => new NodeCredentialProtector(otherDeployment.Process()).Unprotect(ciphertext));
    }

    [Test]
    public void TheTokenPurpose_IsNotTheImportPurpose_InEitherDirection()
    {
        var provider = _database.Process();
        var node = new NodeCredentialProtector(provider);
        var import = new ImportCredentialProtector(provider);

        Should.Throw<Exception>(() => import.Unprotect(node.Protect(Token)));
        Should.Throw<Exception>(() => node.Unprotect(import.Protect(Token)));
        NodeCredentialProtector.Purpose.ShouldBe("Registry.NodeOdx.Credentials.v1");
    }

    [Test]
    public void AGarbledCiphertext_IsRefused_NotReturnedAsAToken()
    {
        var protector = new NodeCredentialProtector(_database.Process());

        Should.Throw<Exception>(() => protector.Unprotect("not a ciphertext"));
    }
}
