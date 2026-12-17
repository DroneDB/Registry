using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Registry.Web.Exceptions;
using Registry.Web.Services.Import;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The Data Protection key ring that the web server and the processing nodes share, in the registry database: a node
/// decrypts the credentials of a remote import that the web server encrypted, and what was encrypted stays readable after
/// every host restarted, because the keys are rows of the database and nothing else holds them.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~SharedKeyRingTests"
/// </summary>
[TestFixture]
public sealed class SharedKeyRingTests
{
    private const string Credentials = "user:secret";

    [Test]
    public void ANode_DecryptsWhatTheWebServerEncrypted_ThroughTheRegistryDatabase()
    {
        using var database = new KeyRingDatabase();

        var protectedByTheWebServer = new ImportCredentialProtector(database.Process()).Protect(Credentials);

        new ImportCredentialProtector(database.Process()).Unprotect(protectedByTheWebServer).ShouldBe(Credentials);
    }

    [Test]
    public void TheKeyRing_IsARowOfTheRegistryDatabase_WrittenAtTheFirstEncryption()
    {
        using var database = new KeyRingDatabase();
        using (var before = database.NewContext())
            before.DataProtectionKeys.Count().ShouldBe(0);

        new ImportCredentialProtector(database.Process()).Protect(Credentials);

        using var after = database.NewContext();
        var key = after.DataProtectionKeys.ShouldHaveSingleItem();
        key.Xml.ShouldNotBeNull().ShouldContain("<key ");
    }

    [Test]
    public void WhatWasEncrypted_IsReadAgain_AfterEveryHostRestarted_AndNoNewKeyIsMade()
    {
        using var database = new KeyRingDatabase();
        var ciphertext = new ImportCredentialProtector(database.Process()).Protect(Credentials);

        // New containers: nothing of the first host is left but the database
        var restarted = new ImportCredentialProtector(database.Process());

        restarted.Unprotect(ciphertext).ShouldBe(Credentials);
        restarted.Unprotect(restarted.Protect(Credentials)).ShouldBe(Credentials);
        using var context = database.NewContext();
        context.DataProtectionKeys.Count().ShouldBe(1);
    }

    [Test]
    public void AnImportPasswordWhoseKeyIsGone_IsRefusedWithWhatToDo()
    {
        // What a remote import queued by a release that kept its keys elsewhere meets on the worker
        using var database = new KeyRingDatabase();
        using var other = new KeyRingDatabase();
        var ciphertext = new ImportCredentialProtector(other.Process()).Protect(Credentials);

        Should.Throw<BadRequestException>(() => new ImportCredentialProtector(database.Process()).Unprotect(ciphertext))
            .Message.ShouldBe(ImportCredentialProtector.Unreadable);
    }

    [Test]
    public async Task HostsThatStartTogether_OnAnEmptyKeyRing_EachDecryptWhatTheOthersEncrypted()
    {
        // The web server and two nodes encrypt for the first time at the same moment: each may make a key of its own
        // before it sees the others'. Every ciphertext must still be readable by every host.
        using var database = new KeyRingDatabase();
        var hosts = Enumerable.Range(0, 3).Select(_ => new ImportCredentialProtector(database.Process())).ToArray();

        var ciphertexts = await Task.WhenAll(hosts.Select(host => Task.Run(() => host.Protect(Credentials))));

        foreach (var host in hosts)
            foreach (var ciphertext in ciphertexts)
                host.Unprotect(ciphertext).ShouldBe(Credentials);
    }
}
