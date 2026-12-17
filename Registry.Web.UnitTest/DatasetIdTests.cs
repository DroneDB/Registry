using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Caching;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The id a stamp answer carries (<see cref="DatasetId"/>): a hash of the dataset's folder name, so a client tells whether
/// the dataset at an address is still the one it synced with, and the folder name stays on the server. It is the same
/// after a rename or a move, another after the dataset is deleted and created again or replaced by a move, and readable
/// with the access of the stamp only.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~DatasetIdTests"
/// </summary>
[TestFixture]
public class DatasetIdTests
{
    private Mock<IAuthManager> _auth = null!;

    private static RegistryContext Seeded() => TestDb.CreateContext<RegistryContext>(context =>
    {
        var source = Seed.Organization(context, "source", ownerId: "admin-id");
        Seed.Dataset(context, source, "moving");
        Seed.Dataset(context, source, "taken");
        var dest = Seed.Organization(context, "dest", ownerId: "admin-id");
        Seed.Dataset(context, dest, "taken");
        context.SaveChanges();
    });

    /// <summary>The datasets API over a native index that answers the same stamp for every dataset.</summary>
    private DatasetsManager Manager(RegistryContext context)
    {
        var ddb = new Mock<IDDB>();
        ddb.Setup(d => d.GetStamp()).Returns(new Stamp { Checksum = "c", Entries = [], Meta = [] });
        var ddbManager = new Mock<IDdbManager>().WithFolders("test-datasets");
        ddbManager.Setup(m => m.Get(It.IsAny<string>(), It.IsAny<Guid>())).Returns(ddb.Object);

        _auth = new Mock<IAuthManager>();
        _auth.Setup(a => a.GetCurrentUser()).ReturnsAsync(new User { UserName = "admin", Id = "admin-id" });
        _auth.Setup(a => a.IsUserAdmin()).ReturnsAsync(true);
        _auth.Setup(a => a.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>())).ReturnsAsync(true);

        var ports = TestPorts.All(context, Microsoft.Extensions.Options.Options.Create(new AccountOptions()),
            Microsoft.Extensions.Options.Options.Create(new HttpHostOptions()),
            new Microsoft.AspNetCore.Http.HttpContextAccessor(), TestCaches.Summaries(ddbManager.Object));
        return TestDatasets.Manager(context, ports, ddbManager.Object, _auth.Object,
            Mock.Of<IDatasetListingInvalidator>(), new Registry.Adapters.FileSystem(),
            Mock.Of<IBackgroundJobsProcessor>(),
            Microsoft.Extensions.Options.Options.Create(new ThumbnailOptions()));
    }

    private static async Task<Guid> RefOf(RegistryContext context, string org, string slug) =>
        (await context.Datasets.AsNoTracking().SingleAsync(d => d.Organization.Slug == org && d.Slug == slug)).InternalRef;

    // One request each: a request resolves a dataset once and keeps it, so the answer after a change is a new request's
    private async Task<string> IdAt(RegistryContext context, string org, string slug) =>
        (await Manager(context).GetStamp(org, slug)).DatasetId.ShouldNotBeNull();

    [Test]
    public void TheId_IsTheHexSha256OfTheLowercaseGuidText()
    {
        // printf '%s' 6f1c2a54-9b3e-4d07-8a15-c2e7d0b94f31 | sha256sum
        DatasetId.Of(Guid.Parse("6f1c2a54-9b3e-4d07-8a15-c2e7d0b94f31"))
            .ShouldBe("b7a564fe4abeb1895ebe87e416f3148be60cea2a4d1d84f88ddc171e76b4bf36");
    }

    [Test]
    public void TheId_Has64LowercaseHexCharacters_AndIsNotTheInternalRef()
    {
        var internalRef = Guid.NewGuid();

        var id = DatasetId.Of(internalRef);

        Regex.IsMatch(id, "^[0-9a-f]{64}$").ShouldBeTrue();
        id.ShouldNotContain(internalRef.ToString());
        DatasetId.Of(Guid.NewGuid()).ShouldNotBe(id);
    }

    [Test]
    public async Task Stamp_HasTheIdOfTheDataset_AndNotItsInternalRef()
    {
        await using var context = Seeded();
        var internalRef = await RefOf(context, "source", "moving");

        var stamp = await Manager(context).GetStamp("source", "moving");

        stamp.DatasetId.ShouldBe(DatasetId.Of(internalRef));
        stamp.Checksum.ShouldBe("c");
        ApiJson.Serialize(stamp).ShouldNotContain(internalRef.ToString());
    }

    [Test]
    public async Task Stamp_AfterARename_HasTheSameId()
    {
        await using var context = Seeded();
        var manager = Manager(context);
        var before = await IdAt(context, "source", "moving");

        await manager.Rename("source", "moving", "renamed");

        (await IdAt(context, "source", "renamed")).ShouldBe(before);
    }

    [Test]
    public async Task Stamp_AfterAMoveToAnotherOrganization_HasTheSameId()
    {
        await using var context = Seeded();
        var manager = Manager(context);
        var before = await IdAt(context, "source", "moving");

        (await manager.MoveToOrganization("source", ["moving"], "dest")).ShouldHaveSingleItem().Success.ShouldBeTrue();

        (await IdAt(context, "dest", "moving")).ShouldBe(before);
    }

    [Test]
    public async Task Stamp_AfterTheDatasetIsDeletedAndCreatedAgain_HasAnotherId()
    {
        await using var context = Seeded();
        var manager = Manager(context);
        var before = await IdAt(context, "source", "moving");

        await manager.Delete("source", "moving");
        var source = await context.Organizations.SingleAsync(o => o.Slug == "source");
        Seed.Dataset(context, source, "moving");
        await context.SaveChangesAsync();

        (await IdAt(context, "source", "moving")).ShouldNotBe(before);
    }

    [Test]
    public async Task Stamp_AfterAMoveThatOverwritesADataset_HasTheIdOfTheMovedOne()
    {
        await using var context = Seeded();
        var manager = Manager(context);
        var overwritten = await IdAt(context, "dest", "taken");
        var moved = await IdAt(context, "source", "taken");

        (await manager.MoveToOrganization("source", ["taken"], "dest", ConflictResolutionStrategy.Overwrite))
            .ShouldHaveSingleItem().Success.ShouldBeTrue();

        var after = await IdAt(context, "dest", "taken");
        after.ShouldBe(moved);
        after.ShouldNotBe(overwritten);
    }

    [Test]
    public async Task Stamp_NeedsReadAccess_AndAnswersNothingToAReaderTheDatasetRefuses()
    {
        await using var context = Seeded();
        var manager = Manager(context);
        _auth.Setup(a => a.RequestAccess(It.IsAny<Dataset>(), AccessType.Read)).ReturnsAsync(false);

        await Should.ThrowAsync<ForbiddenException>(() => manager.GetStamp("source", "moving"));

        _auth.Verify(a => a.RequestAccess(It.Is<Dataset>(d => d.Slug == "moving"), AccessType.Read), Times.Once);
        _auth.Verify(a => a.RequestAccess(It.IsAny<Dataset>(), It.Is<AccessType>(t => t != AccessType.Read)), Times.Never);
    }
}
