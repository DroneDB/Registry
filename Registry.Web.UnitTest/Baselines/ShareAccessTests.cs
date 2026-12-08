using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Moq;
using NUnit.Framework;
using Registry.Adapters;
using Registry.Common;
using Registry.Ports;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity.Models;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Objects;
using Registry.Web.Services.Ports;
using Shouldly;
using Registry.Web.Test.Support;
using Registry.Test.Common;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Test.Baselines;

/// <summary>
/// <c>ShareManager</c> access:
/// <list type="bullet">
/// <item><c>Initialize</c> into an existing dataset needs write access to it before it rolls back the
/// dataset's running batches (it used to roll back another user's batch with no check).</item>
/// <item>A rollback checks the access it needs (write to delete the entries, delete to drop the dataset)
/// before it commits <c>Status=Rolledback</c>: a denied rollback leaves the batch running.</item>
/// <item>Datasets are looked up by organization and slug: a same-slug dataset in another organization is
/// never picked.</item>
/// </list>
/// Real <see cref="DatasetResolver"/> and <see cref="StorageQuota"/> on an in-memory context; access answered by a mocked <see cref="IAuthManager"/>
/// with the rules of <c>DatasetAccessControl</c> for the configured roles.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~ShareAccessTests"
/// </summary>
[TestFixture]
[Category(TestCategories.Baseline)]
public class ShareAccessTests
{
    private const string AliceId = "alice-id";
    private const string BobId = "bob-id";
    private const string AliceOrg = "alice";
    private const string BobOrg = "bob";
    private const string SharedSlug = "shared";
    private const string AliceToken = "alice-running-batch";

    private RegistryContext _context = null!;
    private Mock<IAuthManager> _auth = null!;
    private Mock<IDatasetsManager> _datasets = null!;
    private Mock<IObjectsManager> _objects = null!;
    private ShareManager _manager = null!;
    private readonly FakeTime _time = new(new DateTime(2026, 3, 29, 12, 0, 0, DateTimeKind.Utc));

    // Bob's permissions on Alice's organization (null: not a member)
    private OrganizationPermissions? _bobOnAliceOrg;

    [SetUp]
    public void SetUp()
    {
        _context = TestDb.CreateContext<RegistryContext>();

        var aliceOrg = new Organization
            { Slug = AliceOrg, Name = AliceOrg, OwnerId = AliceId, CreationDate = DateTime.UtcNow };
        var bobOrg = new Organization
            { Slug = BobOrg, Name = BobOrg, OwnerId = BobId, CreationDate = DateTime.UtcNow };
        var aliceDataset = new Dataset
        {
            Slug = SharedSlug, Organization = aliceOrg, InternalRef = Guid.NewGuid(), CreationDate = DateTime.UtcNow
        };
        _context.Organizations.AddRange(aliceOrg, bobOrg);
        _context.Datasets.Add(aliceDataset);
        _context.Batches.Add(new Batch
        {
            Token = AliceToken, Dataset = aliceDataset, UserName = "alice", Start = DateTime.UtcNow,
            Status = BatchStatus.Running
        });
        _context.SaveChanges();

        // Current user: Bob, not an admin
        _bobOnAliceOrg = null;
        _auth = new Mock<IAuthManager>();
        _auth.Setup(a => a.GetCurrentUser()).ReturnsAsync(new User { Id = BobId, UserName = "bob" });
        _auth.Setup(a => a.SafeGetCurrentUserName()).ReturnsAsync("bob");
        _auth.Setup(a => a.IsUserAdmin()).ReturnsAsync(false);
        _auth.Setup(a => a.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .ReturnsAsync((Dataset ds, AccessType access) => BobCan(ds.Organization, access));
        _auth.Setup(a => a.RequestAccess(It.IsAny<Organization>(), It.IsAny<AccessType>()))
            .ReturnsAsync((Organization org, AccessType access) => BobCan(org, access));
        _auth.Setup(a => a.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .ReturnsAsync((Organization org, PermissionAction action) => BobCan(org, action));
        _auth.Setup(a => a.RequestAccess(It.IsAny<Dataset>(), It.IsAny<PermissionAction>()))
            .ReturnsAsync((Dataset ds, PermissionAction action) => BobCan(ds.Organization, action));

        // The datasets manager adds the dataset where asked, and deletes it only with delete access, as the
        // real one does
        _datasets = new Mock<IDatasetsManager>();
        _datasets.Setup(d => d.AddNew(It.IsAny<string>(), It.IsAny<DatasetNewDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string orgSlug, DatasetNewDto dto, CancellationToken _) =>
            {
                // The share names the dataset it creates
                var slug = dto.Slug.ShouldNotBeNull();
                _context.Datasets.Add(new Dataset
                {
                    Slug = slug, Organization = _context.Organizations.Single(o => o.Slug == orgSlug),
                    InternalRef = Guid.NewGuid(), CreationDate = DateTime.UtcNow
                });
                _context.SaveChanges();
                return new DatasetDto { Slug = slug };
            });
        _datasets.Setup(d => d.Delete(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string orgSlug, string dsSlug, CancellationToken _) =>
            {
                var ds = _context.Datasets.Include(x => x.Organization)
                    .Single(x => x.Slug == dsSlug && x.Organization.Slug == orgSlug);
                if (!await _auth.Object.RequestAccess(ds, AccessType.Delete))
                    throw new UnauthorizedException("The current user cannot delete this dataset");
            });
        _objects = new Mock<IObjectsManager>();

        var settings = Microsoft.Extensions.Options.Options.Create(new AppSettings());
        var utils = TestPorts.All(_context, TestSettings.Options<AccountOptions>(settings), TestSettings.Options<HttpHostOptions>(settings), Mock.Of<IHttpContextAccessor>(), Mock.Of<IDatasetSummaryProvider>());

        var tokens = new Mock<IBatchTokenGenerator>();
        tokens.Setup(t => t.GenerateToken()).Returns(() => Guid.NewGuid().ToString("N"));
        var names = new Mock<INameGenerator>();
        names.Setup(n => n.GenerateName()).Returns(() => "gen-" + Guid.NewGuid().ToString("N")[..8]);

        _manager = TestShares.Manager(_objects.Object,
            _datasets.Object, Mock.Of<IOrganizationsManager>(), utils.Datasets, utils.Quota, _auth.Object,
            new DatasetAccessResolver(utils.Datasets, _auth.Object, Mock.Of<IDdbManager>(), TestPaths.Policy), tokens.Object,
            names.Object, _context, new FileSystem(), _time, Mock.Of<IEntryCommandService>());
    }

    [TearDown]
    public void TearDown() => _context.Dispose();

    // DatasetAccessControl for a non-admin: the owner can do anything, a member what its permission allows
    private bool BobCan(Organization org, AccessType access) =>
        org.OwnerId == BobId || (org.Slug == AliceOrg && _bobOnAliceOrg?.HasAccess(access) == true);

    private bool BobCan(Organization org, PermissionAction action) =>
        org.OwnerId == BobId || (org.Slug == AliceOrg && _bobOnAliceOrg is { } level && action.Capability.IsGrantedBy(level));

    private BatchStatus AliceBatchStatus() =>
        _context.Batches.AsNoTracking().Single(b => b.Token == AliceToken).Status;

    private Batch BatchOf(string token) =>
        _context.Batches.AsNoTracking().Include(b => b.Dataset.Organization).Single(b => b.Token == token);

    // The batch that Bob started on a dataset it created: its rollback drops the dataset (FR-UPL-01)
    private void BobOwnsTheRunningBatch()
    {
        var batch = _context.Batches.Single(b => b.Token == AliceToken);
        batch.UserName = "bob";
        batch.CreatedDataset = true;
        _context.SaveChanges();
    }

    [TestCase(null)]
    [TestCase(OrganizationPermissions.ReadOnly)]
    public async Task Initialize_ExistingDatasetWithoutWriteAccess_IsDeniedAndKeepsTheRunningBatch(
        OrganizationPermissions? bobPermissions)
    {
        _bobOnAliceOrg = bobPermissions;

        await Should.ThrowAsync<ForbiddenException>(() =>
            _manager.Initialize(new ShareInitDto { Tag = $"{AliceOrg}/{SharedSlug}" }));

        AliceBatchStatus().ShouldBe(BatchStatus.Running);
        _context.Batches.Count().ShouldBe(1, "no batch may be created for a denied user");
    }

    /// <summary>
    /// Replacing the running batch of another user rolls it back, which deletes the files it created: a writer who may not
    /// delete files of the dataset (entry.delete) is refused, with a detail that says why, and nothing is touched.
    /// </summary>
    [Test]
    public async Task Initialize_ExistingDatasetWithWriteAccess_DoesNotReplaceTheRunningBatchOfAnotherUser()
    {
        _bobOnAliceOrg = OrganizationPermissions.ReadWrite;

        var ex = await Should.ThrowAsync<ForbiddenException>(() =>
            _manager.Initialize(new ShareInitDto { Tag = $"{AliceOrg}/{SharedSlug}" }));

        ex.Message.ShouldBe(AccessDeniedMessages.RunningShareOfAnotherUser);
        AliceBatchStatus().ShouldBe(BatchStatus.Running);
        _context.Batches.Count().ShouldBe(1, "no batch is started when the running one stays");
    }

    [Test]
    public async Task Initialize_ExistingDatasetWithDeleteAccess_SupersedesTheRunningBatchOfAnotherUser()
    {
        _bobOnAliceOrg = OrganizationPermissions.ReadWriteDelete;

        var result = await _manager.Initialize(new ShareInitDto { Tag = $"{AliceOrg}/{SharedSlug}" });

        AliceBatchStatus().ShouldBe(BatchStatus.Rolledback);
        var batch = BatchOf(result.Token);
        batch.Dataset.Organization.Slug.ShouldBe(AliceOrg);
        batch.Status.ShouldBe(BatchStatus.Running);
    }

    /// <summary>The caller's own running batch is replaced with the right to upload alone, as before.</summary>
    [Test]
    public async Task Initialize_ExistingDatasetWithWriteAccess_SupersedesTheCallersOwnRunningBatch()
    {
        _bobOnAliceOrg = OrganizationPermissions.ReadWrite;
        var own = _context.Batches.Single(b => b.Token == AliceToken);
        own.UserName = "bob";
        _context.SaveChanges();

        var result = await _manager.Initialize(new ShareInitDto { Tag = $"{AliceOrg}/{SharedSlug}" });

        AliceBatchStatus().ShouldBe(BatchStatus.Rolledback);
        BatchOf(result.Token).Status.ShouldBe(BatchStatus.Running);
    }

    // The batch start is UTC from the injected clock (it was DateTime.Now, the server's local
    // time, which the API served as UTC once read back from the database)
    [Test]
    public async Task Initialize_StoresTheBatchStartInUtcFromTheClock()
    {
        var result = await _manager.Initialize(new ShareInitDto { Tag = $"{BobOrg}/{SharedSlug}" });

        BatchOf(result.Token).Start.ShouldBe(_time.Now);
    }

    [Test]
    public async Task Initialize_NewDatasetWithSlugTakenInAnotherOrg_UsesTheRequestedOrg()
    {
        // "shared" exists in Alice's organization only: Bob's new "bob/shared" must not resolve to it
        var result = await _manager.Initialize(new ShareInitDto { Tag = $"{BobOrg}/{SharedSlug}" });

        var batch = BatchOf(result.Token);
        batch.Dataset.Organization.Slug.ShouldBe(BobOrg);
        batch.Dataset.Slug.ShouldBe(SharedSlug);
        AliceBatchStatus().ShouldBe(BatchStatus.Running);
    }

    [Test]
    public async Task Rollback_AnotherUsersBatch_IsDeniedAndKeepsItRunning()
    {
        _bobOnAliceOrg = OrganizationPermissions.ReadWriteDelete;

        await Should.ThrowAsync<BadRequestException>(() => _manager.Rollback(AliceToken));

        AliceBatchStatus().ShouldBe(BatchStatus.Running);
        _datasets.Verify(d => d.Delete(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task Rollback_OwnBatchWithoutDeleteAccess_IsDeniedBeforeTheStatusChanges()
    {
        // Bob may write (so he could start the batch) but not delete the dataset the rollback drops
        _bobOnAliceOrg = OrganizationPermissions.ReadWrite;
        BobOwnsTheRunningBatch();

        await Should.ThrowAsync<ForbiddenException>(() => _manager.Rollback(AliceToken));

        AliceBatchStatus().ShouldBe(BatchStatus.Running);
        BatchOf(AliceToken).End.ShouldBeNull();
    }

    [Test]
    public async Task Rollback_OwnBatchWithDeleteAccess_RollsBack()
    {
        _bobOnAliceOrg = OrganizationPermissions.ReadWriteDelete;
        BobOwnsTheRunningBatch();

        await _manager.Rollback(AliceToken);

        AliceBatchStatus().ShouldBe(BatchStatus.Rolledback);
        _datasets.Verify(d => d.Delete(AliceOrg, SharedSlug), Times.Once);
    }
}
