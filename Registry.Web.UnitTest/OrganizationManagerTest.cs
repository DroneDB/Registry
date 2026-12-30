using Shouldly;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Moq;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Registry.Common;
using Registry.Web.Data;
using Registry.Web.Identity.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Models;
using Registry.Web.Services.Caching;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Test.Support;

namespace Registry.Web.Test;

[TestFixture]
public class OrganizationManagerTest : TestBase
{
    private Mock<IAuthManager> _authManagerMock;
    private MutableOptions<AppSettings> _settingsOptions;
    private Mock<IDatasetsManager> _datasetManagerMock;
    private Mock<IHttpContextAccessor> _httpContextAccessorMock;
    private Mock<IDdbManager> _ddbManagerMock;
    private OrganizationsManager _organizationsManager;
    private RegistryContext _context;
    private ApplicationDbContext _appContext;
    private WebPorts _webUtils;

    [SetUp]
    public async Task Setup()
    {
        // Initialize mocks
        _authManagerMock = new Mock<IAuthManager>();
        _settingsOptions = TestSettings.Mutable();
        _datasetManagerMock = new Mock<IDatasetsManager>();
        _httpContextAccessorMock = new Mock<IHttpContextAccessor>();
        _ddbManagerMock = new Mock<IDdbManager>();
        // Datasets of the seeded data have no folder unless a test says so
        _ddbManagerMock.Setup(m => m.Open(It.IsAny<string>(), It.IsAny<Guid>()))
            .Throws(new DirectoryNotFoundException("no folder"));

        // Set up contexts
        _context = await CreateTestRegistryContext();
        _appContext = await CreateTestApplicationContext();

        // Set up default auth manager behavior
        SetupDefaultAuthManagerBehavior();

        // Initialize utils and manager
        _webUtils = TestPorts.All(_context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbManagerMock.Object));

        _organizationsManager = TestOrganizations.Create(_authManagerMock.Object, new DatasetAccessResolver(_webUtils.Datasets, _authManagerMock.Object, Mock.Of<IDdbManager>(), TestPaths.Policy), _context, _webUtils.Datasets, _datasetManagerMock.Object, _appContext, TestSettings.Options<AccountOptions>(_settingsOptions), new OrganizationMembershipService(_context, _appContext, new UpperInvariantLookupNormalizer(),
                NullLogger<OrganizationMembershipService>.Instance), _ddbManagerMock.Object);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _context.DisposeAsync();
        await _appContext.DisposeAsync();
    }

    #region Tests

    [Test]
    public async Task List_AsAdmin_ReturnsAllOrganizations()
    {
        // Arrange
        SetupAdminUser();

        // Act
        var organizations = (await _organizationsManager.List()).ToArray();

        // Assert
        organizations.Length.ShouldBe(1);
        var publicOrg = organizations.First();
        AssertPublicOrganization(publicOrg);
    }

    [Test]
    public async Task AddNew_ValidOrganization_CreatesSuccessfully()
    {
        // Arrange
        SetupAdminUser();
        var newOrg = CreateTestOrganizationDto("test-org");

        // Act
        var result = await _organizationsManager.AddNew(newOrg);

        // Assert
        result.ShouldNotBeNull();
        result.Slug.ShouldBe(newOrg.Slug);
        result.Name.ShouldBe(newOrg.Name);
        result.Description.ShouldBe(newOrg.Description);
    }

    // Golden finding (orgs-create): POST /orgs answered the owner's user id, GET /orgs and
    // GET /orgs/{org} the owner's user name. The user id and name differ on purpose here.

    [Test]
    public async Task AddNew_AnswersTheOwnerLikeGetAndList()
    {
        var owner = await AddUser("owner-user-id", "owner-name");
        _authManagerMock.Setup(x => x.GetCurrentUser()).ReturnsAsync(owner);
        _authManagerMock.Setup(x => x.IsUserAdmin()).ReturnsAsync(false);

        var created = await _organizationsManager.AddNew(CreateTestOrganizationDto("owned-org"));

        created.Owner.ShouldBe("owner-name");
        (await _organizationsManager.Get("owned-org")).Owner.ShouldBe(created.Owner);
        (await _organizationsManager.List()).Single(o => o.Slug == "owned-org").Owner.ShouldBe(created.Owner);
    }

    [Test]
    public async Task AddNew_AsAdminForAnotherUser_AnswersTheOwnerName()
    {
        SetupAdminUser();
        await AddUser("other-user-id", "other-name");
        var newOrg = CreateTestOrganizationDto("other-org", owner: "other-user-id");

        var created = await _organizationsManager.AddNew(newOrg);

        created.Owner.ShouldBe("other-name");
        _context.Organizations.Single(o => o.Slug == "other-org").OwnerId.ShouldBe("other-user-id");
    }

    private async Task<User> AddUser(string id, string userName)
    {
        var user = new User { Id = id, UserName = userName, NormalizedUserName = userName.ToUpperInvariant(), Email = $"{userName}@example.com" };
        await _appContext.Users.AddAsync(user);
        await _appContext.SaveChangesAsync();
        return user;
    }

    [Test]
    public async Task Get_ExistingOrganization_ReturnsCorrectOrganization()
    {
        // Arrange
        SetupAdminUser();

        // Act
        var result = await _organizationsManager.Get(MagicStrings.PublicOrganizationSlug);

        // Assert
        result.ShouldNotBeNull();
        AssertPublicOrganization(result);
    }

    [Test]
    public async Task Edit_ValidUpdate_UpdatesSuccessfully()
    {
        // Arrange
        SetupAdminUser();
        var updateDto = new OrganizationRequestDto
        {
            Name = "Updated Public Org",
            Description = "Updated description",
            IsPublic = true
        };

        // Act
        await _organizationsManager.Edit(MagicStrings.PublicOrganizationSlug, updateDto);
        var updated = await _organizationsManager.Get(MagicStrings.PublicOrganizationSlug);

        // Assert
        updated.Name.ShouldBe(updateDto.Name);
        updated.Description.ShouldBe(updateDto.Description);
    }

    [Test]
    public async Task Delete_ExistingOrganization_DeletesSuccessfully()
    {
        // Arrange
        SetupAdminUser();
        _datasetManagerMock.Setup(x => x.Delete(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(Task.CompletedTask);

        // Act
        await _organizationsManager.Delete(MagicStrings.PublicOrganizationSlug);
        var organizations = await _organizationsManager.List();

        // Assert
        organizations.ShouldBeEmpty();
    }

    #region Authorization Tests

    // The default organization has no owner: only a server administrator (or a member of it) reads it, so a standard
    // user who is neither does not see it listed, as any other organization they cannot read
    [Test]
    public async Task List_StandardUser_ReturnsOnlyTheOrganizationsItCanRead()
    {
        // Arrange
        var standardUser = SetupStandardUser("standard-user");
        var ownedOrg = await CreateOrganizationForUser(standardUser.Id);

        // Act
        var organizations = (await _organizationsManager.List()).ToArray();

        // Assert
        organizations.Select(org => org.Slug).ShouldBe([ownedOrg.Slug]);
    }

    [Test]
    public async Task List_AnonymousUser_ThrowsUnauthorizedException()
    {
        // Arrange
        SetupAnonymousUser();

        // Act & Assert
        var action = () => _organizationsManager.List();
        await Should.ThrowAsync<UnauthorizedException>(action);
    }

    [Test]
    public async Task AddNew_StandardUser_CanOnlyCreateOwnOrganization()
    {
        // Arrange
        var standardUser = SetupStandardUser("standard-user");
        // Trying to create org for different user
        var newOrg = CreateTestOrganizationDto("test-org", owner: "different-user");

        // Act & Assert
        var action = () => _organizationsManager.AddNew(newOrg);
        await Should.ThrowAsync<ForbiddenException>(action);
    }

    [Test]
    public async Task AddNew_AnonymousUser_ThrowsUnauthorizedException()
    {
        // Arrange
        SetupAnonymousUser();
        var newOrg = CreateTestOrganizationDto("test-org");

        // Act & Assert
        var action = () => _organizationsManager.AddNew(newOrg);
        await Should.ThrowAsync<UnauthorizedException>(action);
    }

    [Test]
    public async Task Edit_StandardUser_CanOnlyEditOwnOrganization()
    {
        // Arrange
        var standardUser = SetupStandardUser("standard-user");
        var ownedOrg = await CreateOrganizationForUser(standardUser.Id);
        var updateDto = new OrganizationRequestDto
        {
            Name = "Updated Org",
            Description = "Updated description",
            IsPublic = false
        };

        // Act
        await _organizationsManager.Edit(ownedOrg.Slug.ShouldNotBeNull(), updateDto);
        var updated = await _organizationsManager.Get(ownedOrg.Slug);

        // Assert
        updated.Name.ShouldBe(updateDto.Name);
        updated.Description.ShouldBe(updateDto.Description);
        updated.Owner.ShouldBe(standardUser.UserName);
    }

    [Test]
    public async Task Delete_StandardUser_CanOnlyDeleteOwnOrganization()
    {
        // Arrange
        var standardUser = SetupStandardUser("standard-user");
        var ownedOrg = await CreateOrganizationForUser(standardUser.Id);
        _datasetManagerMock.Setup(x => x.Delete(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(Task.CompletedTask);

        // Act
        await _organizationsManager.Delete(ownedOrg.Slug.ShouldNotBeNull());

        // Assert
        var organizations = await _organizationsManager.List();
        organizations.ShouldNotContain(org => org.Slug == ownedOrg.Slug);
    }

    #endregion

    #region Merge Tests

    [Test]
    public async Task Merge_SourceSlugEmpty_ThrowsBadRequestException()
    {
        // Arrange
        SetupAdminUser();

        // Act & Assert
        var action = () => _organizationsManager.Merge("", "dest-org");
        await Should.ThrowAsync<BadRequestException>(action);
    }

    [Test]
    public async Task Merge_SourceSlugNull_ThrowsBadRequestException()
    {
        // Arrange
        SetupAdminUser();

        // Act & Assert
        var action = () => _organizationsManager.Merge(null!, "dest-org");
        await Should.ThrowAsync<BadRequestException>(action);
    }

    [Test]
    public async Task Merge_DestSlugEmpty_ThrowsBadRequestException()
    {
        // Arrange
        SetupAdminUser();

        // Act & Assert
        var action = () => _organizationsManager.Merge("source-org", "");
        await Should.ThrowAsync<BadRequestException>(action);
    }

    [Test]
    public async Task Merge_DestSlugNull_ThrowsBadRequestException()
    {
        // Arrange
        SetupAdminUser();

        // Act & Assert
        var action = () => _organizationsManager.Merge("source-org", null!);
        await Should.ThrowAsync<BadRequestException>(action);
    }

    [Test]
    public async Task Merge_SourceEqualsDestination_ThrowsBadRequestException()
    {
        // Arrange
        SetupAdminUser();

        // Act & Assert
        var action = () => _organizationsManager.Merge("same-org", "same-org");
        await Should.ThrowAsync<BadRequestException>(action);
    }

    [Test]
    public async Task Merge_PublicOrganizationAsSource_ThrowsBadRequestException()
    {
        // Arrange
        SetupAdminUser();
        await CreateOrganizationWithDatasets("dest-org", "admin-id", 0);

        // Act & Assert
        var action = () => _organizationsManager.Merge(MagicStrings.PublicOrganizationSlug, "dest-org");
        await Should.ThrowAsync<BadRequestException>(action);
    }

    [Test]
    public async Task Merge_WithDatasetsNoConflicts_MovesAllDatasets()
    {
        // Arrange
        SetupAdminUser();
        await CreateOrganizationWithDatasets("source-org", "admin-id", 3);
        await CreateOrganizationWithDatasets("dest-org", "admin-id", 0);

        _datasetManagerMock.Setup(x => x.MoveToOrganization(
            "source-org",
            It.Is<string[]>(slugs => slugs.Length == 3),
            "dest-org",
            ConflictResolutionStrategy.HaltOnConflict))
            .ReturnsAsync([
                new MoveDatasetResultDto { OriginalSlug = "dataset-0", NewSlug = "dataset-0", Success = true },
                new MoveDatasetResultDto { OriginalSlug = "dataset-1", NewSlug = "dataset-1", Success = true },
                new MoveDatasetResultDto { OriginalSlug = "dataset-2", NewSlug = "dataset-2", Success = true }
            ]);

        // Act
        var result = await _organizationsManager.Merge("source-org", "dest-org");

        // Assert
        result.ShouldNotBeNull();
        result.SourceOrgSlug.ShouldBe("source-org");
        result.DestinationOrgSlug.ShouldBe("dest-org");
        result.DatasetsMovedCount.ShouldBe(3);
        result.DatasetsFailedCount.ShouldBe(0);
        result.DatasetResults.ShouldNotBeNull().Length.ShouldBe(3);
        result.SourceOrganizationDeleted.ShouldBeTrue();

        // Verify MoveToOrganization was called
        _datasetManagerMock.Verify(x => x.MoveToOrganization(
            "source-org",
            It.IsAny<string[]>(),
            "dest-org",
            ConflictResolutionStrategy.HaltOnConflict), Times.Once);
    }

    [Test]
    public async Task Merge_WithConflictsHaltOnConflict_ReportsFailedDatasets()
    {
        // Arrange
        SetupAdminUser();
        await CreateOrganizationWithDatasets("source-org", "admin-id", 2);
        await CreateOrganizationWithDatasets("dest-org", "admin-id", 0);

        _datasetManagerMock.Setup(x => x.MoveToOrganization(
            "source-org",
            It.IsAny<string[]>(),
            "dest-org",
            ConflictResolutionStrategy.HaltOnConflict))
            .ReturnsAsync([
                new MoveDatasetResultDto { OriginalSlug = "dataset-0", Success = true },
                new MoveDatasetResultDto { OriginalSlug = "dataset-1", Success = false, Error = "Conflict detected" }
            ]);

        // Act
        var result = await _organizationsManager.Merge("source-org", "dest-org");

        // Assert
        result.DatasetsMovedCount.ShouldBe(1);
        result.DatasetsFailedCount.ShouldBe(1);
        result.SourceOrganizationDeleted.ShouldBeFalse(); // Should not delete when there are failures
    }

    [Test]
    public async Task Merge_WithConflictsRenameStrategy_MovesWithRenamedSlugs()
    {
        // Arrange
        SetupAdminUser();
        await CreateOrganizationWithDatasets("source-org", "admin-id", 2);
        await CreateOrganizationWithDatasets("dest-org", "admin-id", 0);

        _datasetManagerMock.Setup(x => x.MoveToOrganization(
            "source-org",
            It.IsAny<string[]>(),
            "dest-org",
            ConflictResolutionStrategy.Rename))
            .ReturnsAsync([
                new MoveDatasetResultDto { OriginalSlug = "dataset-0", NewSlug = "dataset-0_1", Success = true },
                new MoveDatasetResultDto { OriginalSlug = "dataset-1", NewSlug = "dataset-1", Success = true }
            ]);

        // Act
        var result = await _organizationsManager.Merge("source-org", "dest-org", ConflictResolutionStrategy.Rename);

        // Assert
        result.DatasetsMovedCount.ShouldBe(2);
        result.DatasetsFailedCount.ShouldBe(0);
        result.SourceOrganizationDeleted.ShouldBeTrue();
        result.DatasetResults.ShouldNotBeNull().ShouldContain(r => r.NewSlug == "dataset-0_1");
    }

    [Test]
    public async Task Merge_WithConflictsOverwriteStrategy_OverwritesExistingDatasets()
    {
        // Arrange
        SetupAdminUser();
        await CreateOrganizationWithDatasets("source-org", "admin-id", 2);
        await CreateOrganizationWithDatasets("dest-org", "admin-id", 0);

        _datasetManagerMock.Setup(x => x.MoveToOrganization(
            "source-org",
            It.IsAny<string[]>(),
            "dest-org",
            ConflictResolutionStrategy.Overwrite))
            .ReturnsAsync([
                new MoveDatasetResultDto { OriginalSlug = "dataset-0", NewSlug = "dataset-0", Success = true },
                new MoveDatasetResultDto { OriginalSlug = "dataset-1", NewSlug = "dataset-1", Success = true }
            ]);

        // Act
        var result = await _organizationsManager.Merge("source-org", "dest-org", ConflictResolutionStrategy.Overwrite);

        // Assert
        result.DatasetsMovedCount.ShouldBe(2);
        result.DatasetsFailedCount.ShouldBe(0);
        result.SourceOrganizationDeleted.ShouldBeTrue();

        // Verify MoveToOrganization was called with Overwrite strategy
        _datasetManagerMock.Verify(x => x.MoveToOrganization(
            "source-org",
            It.IsAny<string[]>(),
            "dest-org",
            ConflictResolutionStrategy.Overwrite), Times.Once);
    }

    [Test]
    public async Task Merge_WithDeleteSourceOrganizationFalse_PreservesSourceOrganization()
    {
        // Arrange
        SetupAdminUser();
        await CreateOrganizationWithDatasets("source-org", "admin-id", 1);
        await CreateOrganizationWithDatasets("dest-org", "admin-id", 0);

        _datasetManagerMock.Setup(x => x.MoveToOrganization(
            "source-org",
            It.IsAny<string[]>(),
            "dest-org",
            It.IsAny<ConflictResolutionStrategy>()))
            .ReturnsAsync([
                new MoveDatasetResultDto { OriginalSlug = "dataset-0", NewSlug = "dataset-0", Success = true }
            ]);

        // Act
        var result = await _organizationsManager.Merge("source-org", "dest-org", deleteSourceOrganization: false);

        // Assert
        result.SourceOrganizationDeleted.ShouldBeFalse();

        // Verify the organization still exists
        var orgs = await _context.Organizations.ToListAsync();
        orgs.ShouldContain(o => o.Slug == "source-org");
    }

    [Test]
    public async Task Merge_EmptySourceOrganization_SucceedsWithNoDatasetsMoved()
    {
        // Arrange
        SetupAdminUser();
        await CreateOrganizationWithDatasets("source-org", "admin-id", 0);
        await CreateOrganizationWithDatasets("dest-org", "admin-id", 0);

        // Act
        var result = await _organizationsManager.Merge("source-org", "dest-org");

        // Assert
        result.DatasetsMovedCount.ShouldBe(0);
        result.DatasetsFailedCount.ShouldBe(0);
        result.DatasetResults.ShouldBeEmpty();
        result.SourceOrganizationDeleted.ShouldBeTrue();

        // MoveToOrganization should not be called for empty organization
        _datasetManagerMock.Verify(x => x.MoveToOrganization(
            It.IsAny<string>(),
            It.IsAny<string[]>(),
            It.IsAny<string>(),
            It.IsAny<ConflictResolutionStrategy>()), Times.Never);
    }

    [Test]
    public async Task Merge_TransfersUsersToDestinationOrganization()
    {
        // Arrange
        SetupAdminUser();
        var sourceOrg = await CreateOrganizationWithDatasets("source-org", "admin-id", 0);
        await CreateOrganizationWithDatasets("dest-org", "admin-id", 0);

        // Add users to source organization
        var sourceOrgEntity = await _context.Organizations
            .Include(o => o.Users)
            .FirstAsync(o => o.Slug == "source-org");

        sourceOrgEntity.Users = new List<OrganizationUser>
        {
            new OrganizationUser { UserId = "user-1", OrganizationSlug = "source-org" },
            new OrganizationUser { UserId = "user-2", OrganizationSlug = "source-org" }
        };
        await _context.SaveChangesAsync();

        // Act
        var result = await _organizationsManager.Merge("source-org", "dest-org");

        // Assert
        result.SourceOrganizationDeleted.ShouldBeTrue();

        // Verify users were transferred to destination organization
        var destOrgEntity = await _context.Organizations
            .Include(o => o.Users)
            .FirstAsync(o => o.Slug == "dest-org");

        destOrgEntity.Users.ShouldContain(u => u.UserId == "user-1");
        destOrgEntity.Users.ShouldContain(u => u.UserId == "user-2");
    }

    [Test]
    public async Task Merge_DoesNotDuplicateUsersInDestination()
    {
        // Arrange
        SetupAdminUser();
        await CreateOrganizationWithDatasets("source-org", "admin-id", 0);
        await CreateOrganizationWithDatasets("dest-org", "admin-id", 0);

        // Add user to both organizations
        var sourceOrgEntity = await _context.Organizations
            .Include(o => o.Users)
            .FirstAsync(o => o.Slug == "source-org");
        var destOrgEntity = await _context.Organizations
            .Include(o => o.Users)
            .FirstAsync(o => o.Slug == "dest-org");

        sourceOrgEntity.Users = new List<OrganizationUser>
        {
            new OrganizationUser { UserId = "shared-user", OrganizationSlug = "source-org" }
        };
        destOrgEntity.Users = new List<OrganizationUser>
        {
            new OrganizationUser { UserId = "shared-user", OrganizationSlug = "dest-org" }
        };
        await _context.SaveChangesAsync();

        // Act
        var result = await _organizationsManager.Merge("source-org", "dest-org");

        // Assert
        // Reload and verify no duplicates
        destOrgEntity = await _context.Organizations
            .Include(o => o.Users)
            .FirstAsync(o => o.Slug == "dest-org");

        destOrgEntity.Users.Count(u => u.UserId == "shared-user").ShouldBe(1);
    }

    [Test]
    public async Task Merge_SourceOrganizationNotFound_ThrowsNotFoundException()
    {
        // Arrange
        SetupAdminUser();
        await CreateOrganizationWithDatasets("dest-org", "admin-id", 0);

        // Act & Assert
        var action = () => _organizationsManager.Merge("non-existent-org", "dest-org");
        await Should.ThrowAsync<NotFoundException>(action);
    }

    [Test]
    public async Task Merge_DestinationOrganizationNotFound_ThrowsNotFoundException()
    {
        // Arrange
        SetupAdminUser();
        await CreateOrganizationWithDatasets("source-org", "admin-id", 0);

        // Act & Assert
        var action = () => _organizationsManager.Merge("source-org", "non-existent-org");
        await Should.ThrowAsync<NotFoundException>(action);
    }

    [Test]
    public async Task Merge_AllDatasetsFail_DoesNotDeleteSourceOrganization()
    {
        // Arrange
        SetupAdminUser();
        await CreateOrganizationWithDatasets("source-org", "admin-id", 2);
        await CreateOrganizationWithDatasets("dest-org", "admin-id", 0);

        _datasetManagerMock.Setup(x => x.MoveToOrganization(
            "source-org",
            It.IsAny<string[]>(),
            "dest-org",
            It.IsAny<ConflictResolutionStrategy>()))
            .ReturnsAsync([
                new MoveDatasetResultDto { OriginalSlug = "dataset-0", Success = false, Error = "Error 1" },
                new MoveDatasetResultDto { OriginalSlug = "dataset-1", Success = false, Error = "Error 2" }
            ]);

        // Act
        var result = await _organizationsManager.Merge("source-org", "dest-org");

        // Assert
        result.DatasetsMovedCount.ShouldBe(0);
        result.DatasetsFailedCount.ShouldBe(2);
        result.SourceOrganizationDeleted.ShouldBeFalse();

        // Verify source organization still exists
        var orgs = await _context.Organizations.ToListAsync();
        orgs.ShouldContain(o => o.Slug == "source-org");
    }

    #endregion

    #region ListPublic Tests

    [Test]
    public async Task ListPublic_ReturnsAllPublicOrganizations()
    {
        // Arrange
        SetupAdminUser();

        // Create a public organization
        var publicOrg = new Organization
        {
            Slug = "public-test-org",
            Name = "Public Test Organization",
            Description = "A public organization for testing",
            IsPublic = true,
            OwnerId = "admin-id",
            CreationDate = DateTime.Now
        };

        // Create a private organization
        var privateOrg = new Organization
        {
            Slug = "private-test-org",
            Name = "Private Test Organization",
            Description = "A private organization for testing",
            IsPublic = false,
            OwnerId = "admin-id",
            CreationDate = DateTime.Now
        };

        await _context.Organizations.AddRangeAsync(publicOrg, privateOrg);
        await _context.SaveChangesAsync();

        // Act
        var organizations = (await _organizationsManager.ListPublic()).ToArray();

        // Assert: the Public organizations that anyone reads (their owner is active); the default organization has no
        // owner, so nobody reads it without signing in
        organizations.Select(org => org.Slug).ShouldBe(["public-test-org"]);
    }

    [Test]
    public async Task ListPublic_CanBeCalledWithoutAuthentication()
    {
        // Arrange - Setup anonymous user (simulating unauthenticated request)
        SetupAnonymousUser();

        // Act - Should not throw even without authentication
        var organizations = (await _organizationsManager.ListPublic()).ToArray();

        // Assert: the default organization has no owner, so it is not one that anyone reads
        organizations.ShouldBeEmpty();
    }

    [Test]
    public async Task ListPublic_ResolvesOwnerNames()
    {
        // Arrange
        SetupAdminUser();

        // Create a public organization with an owner
        var publicOrg = new Organization
        {
            Slug = "public-test-org",
            Name = "Public Test Organization",
            Description = "A public organization for testing",
            IsPublic = true,
            OwnerId = "admin-user-id", // This exists in the test app context
            CreationDate = DateTime.Now
        };

        await _context.Organizations.AddAsync(publicOrg);
        await _context.SaveChangesAsync();

        // Act
        var organizations = (await _organizationsManager.ListPublic()).ToArray();

        // Assert
        var org = organizations.FirstOrDefault(o => o.Slug == "public-test-org");
        org.ShouldNotBeNull();
        org.Owner.ShouldBe("admin"); // The username from the app context
    }

    // D-003, FR-ORG-02: a Public organization of another user is listed to every signed-in user (it was not)
    [Test]
    public async Task List_IncludesPublicOrganizationsOfOtherUsers()
    {
        // Arrange
        var standardUser = SetupStandardUser("standard-user");

        // Create a public organization owned by another user
        var otherUserPublicOrg = new Organization
        {
            Slug = "other-user-public-org",
            Name = "Other User Public Org",
            Description = "A public organization owned by another user",
            IsPublic = true,
            OwnerId = "different-user",
            CreationDate = DateTime.Now
        };

        await _context.Organizations.AddAsync(otherUserPublicOrg);
        await _context.SaveChangesAsync();

        // Act
        var organizations = (await _organizationsManager.List()).ToArray();

        // Assert
        organizations.ShouldContain(org => org.Slug == "other-user-public-org");
    }

    #endregion

    #region Permissions Tests

    [Test]
    public async Task List_Owner_HasAdminPermissions()
    {
        // Arrange
        var owner = SetupStandardUser("owner-user");
        var ownedOrg = await CreateOrganizationForUser(owner.Id, "owner-org", isPublic: false);

        // Act
        var organizations = (await _organizationsManager.List()).ToArray();
        var org = organizations.FirstOrDefault(o => o.Slug == "owner-org");

        // Assert
        org.ShouldNotBeNull();
        org.Permissions.ShouldNotBeNull();
        org.Permissions.CanRead.ShouldBeTrue();
        org.Permissions.CanWrite.ShouldBeTrue();
        org.Permissions.CanDelete.ShouldBeTrue();
        org.Permissions.CanManageMembers.ShouldBeTrue();
    }

    [Test]
    public async Task List_Admin_HasAdminPermissionsOnAllOrgs()
    {
        // Arrange
        SetupAdminUser();

        // Create an org owned by someone else
        var otherOrg = new Organization
        {
            Slug = "other-user-org",
            Name = "Other User Org",
            Description = "Owned by someone else",
            IsPublic = false,
            OwnerId = "other-user-id",
            CreationDate = DateTime.Now
        };
        await _context.Organizations.AddAsync(otherOrg);
        await _context.SaveChangesAsync();

        // Act
        var organizations = (await _organizationsManager.List()).ToArray();
        var org = organizations.FirstOrDefault(o => o.Slug == "other-user-org");

        // Assert - admin should see this org and have admin permissions
        org.ShouldNotBeNull();
        org.Permissions.ShouldNotBeNull();
        org.Permissions.CanRead.ShouldBeTrue();
        org.Permissions.CanWrite.ShouldBeTrue();
        org.Permissions.CanDelete.ShouldBeTrue();
        org.Permissions.CanManageMembers.ShouldBeTrue();
    }

    [Test]
    public async Task List_MemberReadOnly_HasReadOnlyPermissions()
    {
        // Arrange
        var member = SetupStandardUser("member-user");

        var org = new Organization
        {
            Slug = "member-org",
            Name = "Member Org",
            Description = "Test",
            IsPublic = false,
            OwnerId = "other-owner",
            CreationDate = DateTime.Now,
            Users = new List<OrganizationUser>
            {
                new() { UserId = member.Id, Permissions = OrganizationPermissions.ReadOnly,
                         OrganizationSlug = "member-org" }
            }
        };
        await _context.Organizations.AddAsync(org);
        await _context.SaveChangesAsync();

        // Act
        var organizations = (await _organizationsManager.List()).ToArray();
        var result = organizations.FirstOrDefault(o => o.Slug == "member-org");

        // Assert
        result.ShouldNotBeNull();
        result.Permissions.ShouldNotBeNull();
        result.Permissions.CanRead.ShouldBeTrue();
        result.Permissions.CanWrite.ShouldBeFalse();
        result.Permissions.CanDelete.ShouldBeFalse();
        result.Permissions.CanManageMembers.ShouldBeFalse();
    }

    [Test]
    public async Task List_MemberReadWrite_HasReadWritePermissions()
    {
        // Arrange
        var member = SetupStandardUser("member-user");

        var org = new Organization
        {
            Slug = "rw-org",
            Name = "RW Org",
            Description = "Test",
            IsPublic = false,
            OwnerId = "other-owner",
            CreationDate = DateTime.Now,
            Users = new List<OrganizationUser>
            {
                new() { UserId = member.Id, Permissions = OrganizationPermissions.ReadWrite,
                         OrganizationSlug = "rw-org" }
            }
        };
        await _context.Organizations.AddAsync(org);
        await _context.SaveChangesAsync();

        // Act
        var organizations = (await _organizationsManager.List()).ToArray();
        var result = organizations.FirstOrDefault(o => o.Slug == "rw-org");

        // Assert
        result.ShouldNotBeNull();
        result.Permissions.ShouldNotBeNull();
        result.Permissions.CanRead.ShouldBeTrue();
        result.Permissions.CanWrite.ShouldBeTrue();
        result.Permissions.CanDelete.ShouldBeFalse();
        result.Permissions.CanManageMembers.ShouldBeFalse();
    }

    [Test]
    public async Task List_MemberReadWriteDelete_HasFullDataPermissions()
    {
        // Arrange
        var member = SetupStandardUser("member-user");

        var org = new Organization
        {
            Slug = "rwd-org",
            Name = "RWD Org",
            Description = "Test",
            IsPublic = false,
            OwnerId = "other-owner",
            CreationDate = DateTime.Now,
            Users = new List<OrganizationUser>
            {
                new() { UserId = member.Id, Permissions = OrganizationPermissions.ReadWriteDelete,
                         OrganizationSlug = "rwd-org" }
            }
        };
        await _context.Organizations.AddAsync(org);
        await _context.SaveChangesAsync();

        // Act
        var organizations = (await _organizationsManager.List()).ToArray();
        var result = organizations.FirstOrDefault(o => o.Slug == "rwd-org");

        // Assert
        result.ShouldNotBeNull();
        result.Permissions.ShouldNotBeNull();
        result.Permissions.CanRead.ShouldBeTrue();
        result.Permissions.CanWrite.ShouldBeTrue();
        result.Permissions.CanDelete.ShouldBeTrue();
        result.Permissions.CanManageMembers.ShouldBeFalse();
    }

    [Test]
    public async Task List_NonMemberPublicOrg_HasReadOnlyPermissions()
    {
        // Arrange
        SetupStandardUser("non-member");

        var org = new Organization
        {
            Slug = "public-org-test",
            Name = "Public Org Test",
            Description = "Test",
            IsPublic = true,
            OwnerId = "other-owner",
            CreationDate = DateTime.Now
        };
        await _context.Organizations.AddAsync(org);
        await _context.SaveChangesAsync();

        // Act
        var organizations = (await _organizationsManager.List()).ToArray();

        // A Public organization of an active owner is listed to a non-member, read-only
        var publicOrg = organizations.FirstOrDefault(o => o.Slug == "public-org-test");
        publicOrg.ShouldNotBeNull();
        publicOrg.Permissions.ShouldNotBeNull();
        publicOrg.Permissions.CanRead.ShouldBeTrue();
        publicOrg.Permissions.CanWrite.ShouldBeFalse();
    }

    [Test]
    public async Task List_NonMemberPrivateOrg_NullPermissions()
    {
        // Arrange - Admin sees all orgs, including private ones they don't own/aren't member of
        // But we need a non-admin who somehow sees a private org - this doesn't happen in List.
        // So we test via Get() instead
        var owner = SetupStandardUser("owner-user");
        var privateOrg = await CreateOrganizationForUser(owner.Id, "private-org", isPublic: false);

        // Switch to a different user who has access (e.g. via RequestAccess)
        var otherUser = SetupStandardUser("other-user");

        // The private org won't appear in other-user's List (they're not owner/member)
        var organizations = (await _organizationsManager.List()).ToArray();
        organizations.ShouldNotContain(o => o.Slug == "private-org");
    }

    // ownedOnly is the user's own list, the organizations it owns or belongs to (a new member finds its organization);
    // the Public ones of others are only in the full list
    [Test]
    public async Task List_OwnedOnly_ReturnsOwnedAndMemberOrganizations()
    {
        // Arrange
        var user = SetupStandardUser("filter-user");
        await CreateOrganizationForUser(user.Id, "my-org-1", isPublic: false);
        await CreateOrganizationForUser(user.Id, "my-org-2", isPublic: false);
        await CreateOrganizationForUser("someone-else", "others-public-org", isPublic: true);
        await CreateOrganizationForUser("someone-else", "others-private-org", isPublic: false);

        // Also create org where user is member but not owner
        var memberOrg = new Organization
        {
            Slug = "member-only-org",
            Name = "Member Only Org",
            Description = "Test",
            IsPublic = false,
            OwnerId = "someone-else",
            CreationDate = DateTime.Now,
            Users = new List<OrganizationUser>
            {
                new() { UserId = user.Id, Permissions = OrganizationPermissions.ReadWrite,
                         OrganizationSlug = "member-only-org" }
            }
        };
        await _context.Organizations.AddAsync(memberOrg);
        await _context.SaveChangesAsync();

        // Act - without ownedOnly
        var allOrgs = (await _organizationsManager.List()).ToArray();
        // Act - with ownedOnly
        var ownedOrgs = (await _organizationsManager.List(ownedOnly: true)).ToArray();

        // Assert
        // For a user who is not a server administrator the full list adds the Public organizations it can read
        allOrgs.Select(o => o.Slug).ShouldBe(ownedOrgs.Select(o => o.Slug).Append("others-public-org"), ignoreOrder: true);
        allOrgs.ShouldContain(o => o.Slug == "member-only-org");
        allOrgs.ShouldContain(o => o.Slug == "others-public-org");
        allOrgs.ShouldNotContain(o => o.Slug == "others-private-org");
        allOrgs.ShouldNotContain(o => o.Slug == MagicStrings.PublicOrganizationSlug);

        ownedOrgs.ShouldContain(o => o.Slug == "my-org-1");
        ownedOrgs.ShouldContain(o => o.Slug == "my-org-2");
        ownedOrgs.ShouldContain(o => o.Slug == "member-only-org");
        ownedOrgs.ShouldNotContain(o => o.Slug == "others-public-org");
        ownedOrgs.ShouldNotContain(o => o.Slug == "others-private-org");
        // The default organization has no owner: not readable by those who are not members, so not in their list
        ownedOrgs.ShouldNotContain(o => o.Slug == MagicStrings.PublicOrganizationSlug);
    }

    // The full list has the Public organizations for every signed-in user, read-only, without their activity
    [Test]
    public async Task List_PublicOrganizationOfAnotherUser_IsListedReadOnly()
    {
        SetupStandardUser("public-reader");
        await CreateOrganizationForUser("someone-else", "others-public-org", isPublic: true);

        var listed = (await _organizationsManager.List()).Single(o => o.Slug == "others-public-org");

        var permissions = listed.Permissions.ShouldNotBeNull();
        permissions.CanRead.ShouldBeTrue();
        permissions.CanWrite.ShouldBeFalse();
        permissions.CanDelete.ShouldBeFalse();
        permissions.CanManageMembers.ShouldBeFalse();
        listed.DatasetCount.ShouldBeNull();
        listed.LastModified.ShouldBeNull();
    }

    // The list and the access check share IsOwnerActive: a Public organization of a deactivated owner is neither
    // readable nor listed by those who are not its members; a member still finds it
    [TestCase(false)]
    [TestCase(true)]
    public async Task List_PublicOrganizationOfDeactivatedOwner_IsListedToItsMembersOnly(bool ownedOnly)
    {
        var member = SetupStandardUser("member-of-gone");
        _authManagerMock.Setup(x => x.IsOwnerActive("gone-owner")).ReturnsAsync(false);
        await CreateOrganizationForUser("gone-owner", "gone-public-org", isPublic: true);
        var withMember = new Organization
        {
            Slug = "gone-public-member-org", Name = "Gone Member", Description = "Test", IsPublic = true,
            OwnerId = "gone-owner", CreationDate = DateTime.Now,
            Users = new List<OrganizationUser>
            {
                new() { UserId = member.Id, Permissions = OrganizationPermissions.ReadOnly,
                        OrganizationSlug = "gone-public-member-org" }
            }
        };
        await _context.Organizations.AddAsync(withMember);
        await _context.SaveChangesAsync();

        var organizations = (await _organizationsManager.List(ownedOnly)).ToArray();

        organizations.ShouldNotContain(o => o.Slug == "gone-public-org");
        organizations.ShouldContain(o => o.Slug == "gone-public-member-org");
        // The user's own list has no organization listed only because it is Public: nothing to look up
        _authManagerMock.Verify(x => x.IsOwnerActive("gone-owner"), ownedOnly ? Times.Never() : Times.Once(),
            "one look-up per owner");
    }

    [Test]
    public async Task List_AdminOwnedOnly_ReturnsOnlyOwnedOrganizations()
    {
        // Arrange
        SetupAdminUser();
        var adminOwnedOrg = new Organization
        {
            Slug = "admin-owned",
            Name = "Admin Owned",
            Description = "Test",
            IsPublic = false,
            OwnerId = "admin-id",
            CreationDate = DateTime.Now
        };
        var otherOrg = new Organization
        {
            Slug = "other-owned",
            Name = "Other Owned",
            Description = "Test",
            IsPublic = false,
            OwnerId = "other-id",
            CreationDate = DateTime.Now
        };
        await _context.Organizations.AddRangeAsync(adminOwnedOrg, otherOrg);
        await _context.SaveChangesAsync();
        await CreateOrganizationForUser("other-id", "other-public", isPublic: true);

        // Act
        var allOrgs = (await _organizationsManager.List()).ToArray();
        var ownedOrgs = (await _organizationsManager.List(ownedOnly: true)).ToArray();

        // Assert - admin sees all without ownedOnly
        allOrgs.ShouldContain(o => o.Slug == "admin-owned");
        allOrgs.ShouldContain(o => o.Slug == "other-owned");
        allOrgs.ShouldContain(o => o.Slug == "other-public");

        // With ownedOnly, only owned orgs
        ownedOrgs.ShouldContain(o => o.Slug == "admin-owned");
        ownedOrgs.ShouldNotContain(o => o.Slug == "other-owned");
        ownedOrgs.ShouldNotContain(o => o.Slug == "other-public");
    }

    [Test]
    public async Task Get_Owner_HasAdminPermissions()
    {
        // Arrange
        var owner = SetupStandardUser("owner-user");
        await CreateOrganizationForUser(owner.Id, "get-owner-org", isPublic: false);

        // Act
        var result = await _organizationsManager.Get("get-owner-org");

        // Assert
        result.ShouldNotBeNull();
        result.Permissions.ShouldNotBeNull();
        result.Permissions.CanRead.ShouldBeTrue();
        result.Permissions.CanWrite.ShouldBeTrue();
        result.Permissions.CanDelete.ShouldBeTrue();
        result.Permissions.CanManageMembers.ShouldBeTrue();
    }

    [Test]
    public async Task Get_Admin_HasAdminPermissions()
    {
        // Arrange
        SetupAdminUser();

        // Act
        var result = await _organizationsManager.Get(MagicStrings.PublicOrganizationSlug);

        // Assert
        result.ShouldNotBeNull();
        result.Permissions.ShouldNotBeNull();
        result.Permissions.CanRead.ShouldBeTrue();
        result.Permissions.CanWrite.ShouldBeTrue();
        result.Permissions.CanDelete.ShouldBeTrue();
        result.Permissions.CanManageMembers.ShouldBeTrue();
    }

    [Test]
    public async Task Get_Member_HasMemberPermissions()
    {
        // Arrange
        var member = SetupStandardUser("member-user");

        var org = new Organization
        {
            Slug = "get-member-org",
            Name = "Get Member Org",
            Description = "Test",
            IsPublic = false,
            OwnerId = "other-owner",
            CreationDate = DateTime.Now,
            Users = new List<OrganizationUser>
            {
                new() { UserId = member.Id, Permissions = OrganizationPermissions.ReadWrite,
                         OrganizationSlug = "get-member-org" }
            }
        };
        await _context.Organizations.AddAsync(org);
        await _context.SaveChangesAsync();

        // Override RequestAccess for this org - member has access via membership
        _authManagerMock.Setup(x => x.RequestAccess(
            It.Is<Organization>(o => o.Slug == "get-member-org"), It.IsAny<AccessType>()))
            .ReturnsAsync(true);

        // Act
        var result = await _organizationsManager.Get("get-member-org");

        // Assert
        result.ShouldNotBeNull();
        result.Permissions.ShouldNotBeNull();
        result.Permissions.CanRead.ShouldBeTrue();
        result.Permissions.CanWrite.ShouldBeTrue();
        result.Permissions.CanDelete.ShouldBeFalse();
        result.Permissions.CanManageMembers.ShouldBeFalse();
    }

    [Test]
    public async Task Get_NonMemberPublicOrg_HasReadOnlyPermissions()
    {
        // Arrange
        SetupStandardUser("non-member-user");

        // Act - the public org has no owner and no membership, but is public
        var result = await _organizationsManager.Get(MagicStrings.PublicOrganizationSlug);

        // Assert
        result.ShouldNotBeNull();
        result.Permissions.ShouldNotBeNull();
        result.Permissions.CanRead.ShouldBeTrue();
        result.Permissions.CanWrite.ShouldBeFalse();
        result.Permissions.CanDelete.ShouldBeFalse();
        result.Permissions.CanManageMembers.ShouldBeFalse();
    }

    #endregion

    #region Last modified and dataset count

    private static readonly DateTime Monday = new(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>An organization with one dataset per entry of <paramref name="datasets"/> (its internal references).</summary>
    private async Task<Organization> AddOrganization(string slug, string name, string ownerId, bool isPublic = false,
        IEnumerable<Guid>? datasets = null, OrganizationPermissions? memberPermission = null, string? memberId = null)
    {
        var org = new Organization
        {
            Slug = slug,
            Name = name,
            Description = "Test",
            IsPublic = isPublic,
            OwnerId = ownerId,
            CreationDate = Monday.AddDays(-30),
            Datasets = (datasets ?? []).Select((internalRef, i) => new Dataset
            {
                Slug = $"ds-{i}",
                CreationDate = Monday.AddDays(-20),
                InternalRef = internalRef
            }).ToList(),
            Users = memberPermission == null
                ? new List<OrganizationUser>()
                : new List<OrganizationUser> { new() { UserId = memberId!, Permissions = memberPermission.Value, OrganizationSlug = slug } }
        };

        await _context.Organizations.AddAsync(org);
        await _context.SaveChangesAsync();
        return org;
    }

    /// <summary>A dataset whose index files were last written at <paramref name="lastWrite"/> (null: they cannot be read).</summary>
    private Guid IndexWrittenAt(DateTime? lastWrite)
    {
        var internalRef = Guid.NewGuid();
        var ddb = new Mock<IDDB>();
        ddb.Setup(d => d.GetIndexFileState()).Returns(lastWrite is { } at ? new IndexFileState("fingerprint", at) : null);
        _ddbManagerMock.Setup(m => m.Open(It.IsAny<string>(), internalRef)).Returns(ddb.Object);
        return internalRef;
    }

    /// <summary>A dataset row whose folder is gone.</summary>
    private Guid FolderMissing()
    {
        var internalRef = Guid.NewGuid();
        _ddbManagerMock.Setup(m => m.Open(It.IsAny<string>(), internalRef))
            .Throws(new DirectoryNotFoundException("no folder"));
        return internalRef;
    }

    [Test]
    public async Task List_LastModified_IsTheNewestWriteOverTheDatasets_AndTheyAreCounted()
    {
        SetupAdminUser();
        await AddOrganization("busy-org", "Busy", "admin-id",
            datasets: [IndexWrittenAt(Monday.AddHours(1)), IndexWrittenAt(Monday.AddHours(5)), IndexWrittenAt(Monday.AddHours(3))]);

        var busy = (await _organizationsManager.List()).Single(o => o.Slug == "busy-org");

        busy.DatasetCount.ShouldBe(3);
        busy.LastModified.ShouldBe(Monday.AddHours(5));
        _ddbManagerMock.Verify(m => m.Get(It.IsAny<string>(), It.IsAny<Guid>()), Times.Never,
            "reading the list must not create the folder of a dataset");
    }

    [Test]
    public async Task List_LastModified_OfAnOrganizationWithoutDatasets_IsItsCreationDate()
    {
        SetupAdminUser();
        var empty = await AddOrganization("empty-org", "Empty", "admin-id");

        var listed = (await _organizationsManager.List()).Single(o => o.Slug == "empty-org");

        listed.DatasetCount.ShouldBe(0);
        listed.LastModified.ShouldBe(empty.CreationDate);
    }

    [Test]
    public async Task List_LastModified_SkipsTheDatasetsThatCannotBeRead()
    {
        SetupAdminUser();
        await AddOrganization("partly-org", "Partly", "admin-id",
            datasets: [FolderMissing(), IndexWrittenAt(Monday.AddHours(2)), IndexWrittenAt(null)]);
        var unreadable = await AddOrganization("lost-org", "Lost", "admin-id", datasets: [FolderMissing(), IndexWrittenAt(null)]);

        var organizations = (await _organizationsManager.List()).ToArray();

        var partly = organizations.Single(o => o.Slug == "partly-org");
        partly.LastModified.ShouldBe(Monday.AddHours(2));
        partly.DatasetCount.ShouldBe(3, "an unreadable dataset is still a dataset");

        var lost = organizations.Single(o => o.Slug == "lost-org");
        lost.LastModified.ShouldBe(unreadable.CreationDate);
        lost.DatasetCount.ShouldBe(2);
    }

    [Test]
    public async Task List_AnswersByNameThenSlug()
    {
        SetupAdminUser();
        await AddOrganization("zulu-1", "Bravo", "admin-id");
        await AddOrganization("yankee", "Alpha", "admin-id");
        await AddOrganization("xray", "Alpha", "admin-id");
        await AddOrganization("alpha-2", "Bravo", "admin-id");

        var slugs = (await _organizationsManager.List()).Select(o => o.Slug!)
            .Where(slug => slug is "zulu-1" or "yankee" or "xray" or "alpha-2")
            .ToArray();

        slugs.ShouldBe(["xray", "yankee", "alpha-2", "zulu-1"]);
    }

    [Test]
    public async Task List_ShowsTheDatesToTheOwnerAndTheMembers_NotToOtherCallers()
    {
        var user = SetupStandardUser("some-user");
        await AddOrganization("owned-org", "Owned", user.Id, datasets: [IndexWrittenAt(Monday)]);
        await AddOrganization("member-org", "Member", "other-owner", memberPermission: OrganizationPermissions.ReadOnly,
            memberId: user.Id, datasets: [IndexWrittenAt(Monday.AddHours(1)), IndexWrittenAt(Monday.AddHours(2))]);
        // The shared public organization, with an active owner, is listed for everybody, whose datasets are not theirs
        // to count
        var publicOrganization = _context.Organizations.Single(o => o.Slug == MagicStrings.PublicOrganizationSlug);
        publicOrganization.OwnerId = "public-owner";
        publicOrganization.Datasets
            .Add(new Dataset { Slug = "shared", CreationDate = Monday, InternalRef = IndexWrittenAt(Monday) });
        await _context.SaveChangesAsync();

        var organizations = (await _organizationsManager.List()).ToArray();

        organizations.Single(o => o.Slug == "owned-org").LastModified.ShouldBe(Monday);
        organizations.Single(o => o.Slug == "owned-org").DatasetCount.ShouldBe(1);
        organizations.Single(o => o.Slug == "member-org").LastModified.ShouldBe(Monday.AddHours(2));
        organizations.Single(o => o.Slug == "member-org").DatasetCount.ShouldBe(2);

        var shared = organizations.Single(o => o.Slug == MagicStrings.PublicOrganizationSlug);
        shared.LastModified.ShouldBeNull();
        shared.DatasetCount.ShouldBeNull();
    }

    [Test]
    public async Task List_TheSharedPublicOrganization_ShowsItsDatesToItsMembers_NotToTheOtherUsers()
    {
        var shared = await _context.Organizations.Include(o => o.Users).Include(o => o.Datasets)
            .SingleAsync(o => o.Slug == MagicStrings.PublicOrganizationSlug);
        // An active owner: the other users read it, so it is listed to them too
        shared.OwnerId = "public-owner";
        shared.Datasets.Add(new Dataset { Slug = "shared-written", CreationDate = Monday, InternalRef = IndexWrittenAt(Monday.AddHours(6)) });
        shared.Users.Add(new OrganizationUser
        {
            UserId = "public-member", Permissions = OrganizationPermissions.ReadOnly, OrganizationSlug = shared.Slug
        });
        await _context.SaveChangesAsync();
        var datasets = shared.Datasets.Count;

        SetupStandardUser("public-member");
        var asMember = (await _organizationsManager.List()).Single(o => o.Slug == MagicStrings.PublicOrganizationSlug);

        asMember.DatasetCount.ShouldBe(datasets);
        asMember.LastModified.ShouldBe(Monday.AddHours(6), "the other datasets of the seeded data have no folder");

        SetupStandardUser("not-a-member");
        var asOther = (await _organizationsManager.List()).Single(o => o.Slug == MagicStrings.PublicOrganizationSlug);

        asOther.DatasetCount.ShouldBeNull();
        asOther.LastModified.ShouldBeNull();
    }

    [Test]
    public async Task ListPublic_AnonymousCallersGetNoDatesAndNoCounts_AndTheDatasetsAreNotTouched()
    {
        SetupAnonymousUser();
        await AddOrganization("open-org", "Open", "admin-id", isPublic: true,
            datasets: [IndexWrittenAt(Monday), IndexWrittenAt(Monday.AddHours(1))]);

        var open = (await _organizationsManager.ListPublic()).Single(o => o.Slug == "open-org");

        open.LastModified.ShouldBeNull();
        open.DatasetCount.ShouldBeNull();
        _ddbManagerMock.Verify(m => m.Open(It.IsAny<string>(), It.IsAny<Guid>()), Times.Never);
    }

    [Test]
    public async Task ListPublic_AnswersByNameThenSlug()
    {
        SetupAnonymousUser();
        await AddOrganization("pub-b", "Same name", "admin-id", isPublic: true);
        await AddOrganization("pub-a", "Same name", "admin-id", isPublic: true);
        await AddOrganization("pub-first", "A first one", "admin-id", isPublic: true);

        var slugs = (await _organizationsManager.ListPublic()).Select(o => o.Slug!)
            .Where(slug => slug.StartsWith("pub-", StringComparison.Ordinal)).ToArray();

        slugs.ShouldBe(["pub-first", "pub-a", "pub-b"]);
    }

    [Test]
    public async Task Get_ShowsTheDatesToTheOwner_AndNotToACallerThatOnlyReadsIt()
    {
        var owner = SetupStandardUser("owner-user");
        await AddOrganization("get-dates", "Dates", owner.Id, isPublic: true,
            datasets: [IndexWrittenAt(Monday), IndexWrittenAt(Monday.AddHours(4))]);

        var asOwner = await _organizationsManager.Get("get-dates");
        asOwner.LastModified.ShouldBe(Monday.AddHours(4));
        asOwner.DatasetCount.ShouldBe(2);

        SetupStandardUser("reader");
        var asReader = await _organizationsManager.Get("get-dates");
        asReader.Permissions.ShouldNotBeNull().CanWrite.ShouldBeFalse();
        asReader.LastModified.ShouldBeNull();
        asReader.DatasetCount.ShouldBeNull();
    }

    [Test]
    public async Task AddNew_AnswersAnEmptyOrganizationModifiedWhenItWasCreated()
    {
        SetupAdminUser();

        var created = await _organizationsManager.AddNew(CreateTestOrganizationDto("fresh-org"));

        created.DatasetCount.ShouldBe(0);
        created.LastModified.ShouldBe(created.CreationDate);
    }

    #endregion

    #region Additional Helper Methods

    private User SetupStandardUser(string userId)
    {
        var standardUser = new User
        {
            Id = userId,
            UserName = userId,
            Email = "standard@example.com"
        };

        // Add user to ApplicationDbContext so owner resolution works
        if (!_appContext.Users.Any(u => u.Id == userId))
        {
            _appContext.Users.Add(standardUser);
            _appContext.SaveChanges();
        }

        _authManagerMock.Setup(x => x.GetCurrentUser()).ReturnsAsync(standardUser);
        _authManagerMock.Setup(x => x.IsUserAdmin()).ReturnsAsync(false);
        _authManagerMock.Setup(x => x.UserExists(It.IsAny<string>())).ReturnsAsync(true);
        _authManagerMock.Setup(x => x.CanListOrganizations(It.IsAny<User>())).ReturnsAsync(true);

        // Only allow access to owned organizations
        _authManagerMock.Setup(x => x.RequestAccess(It.IsAny<Organization>(), It.IsAny<AccessType>()))
            .ReturnsAsync((Organization org, AccessType _) => org.OwnerId == userId || org.IsPublic);
        _authManagerMock.Setup(x => x.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .ReturnsAsync((Organization org, PermissionAction _) => org.OwnerId == userId || org.IsPublic);

        return standardUser;
    }

    private void SetupAnonymousUser()
    {
        _authManagerMock.Setup(x => x.GetCurrentUser()).ReturnsAsync((User?)null);
        _authManagerMock.Setup(x => x.IsUserAdmin()).ReturnsAsync(false);
        _authManagerMock.Setup(x => x.CanListOrganizations(It.IsAny<User>())).ReturnsAsync(false);
        _authManagerMock.Setup(x => x.RequestAccess(It.IsAny<Organization>(), It.IsAny<AccessType>()))
            .ReturnsAsync(false);
        _authManagerMock.Setup(x => x.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .ReturnsAsync(false);
    }

    private async Task<OrganizationDto> CreateOrganizationForUser(string userId)
    {
        return await CreateOrganizationForUser(userId, "test-org", false);
    }

    private async Task<OrganizationDto> CreateOrganizationForUser(string userId, string slug, bool isPublic)
    {
        var org = new Organization
        {
            Slug = slug,
            Name = $"Organization {slug}",
            Description = "Test Description",
            IsPublic = isPublic,
            OwnerId = userId,
            CreationDate = DateTime.Now
        };

        await _context.Organizations.AddAsync(org);
        await _context.SaveChangesAsync();

        return org.ToDto();
    }

    private async Task<OrganizationDto> CreateOrganizationWithDatasets(string slug, string ownerId, int datasetCount)
    {
        var datasets = new List<Dataset>();
        for (var i = 0; i < datasetCount; i++)
        {
            datasets.Add(new Dataset
            {
                Slug = $"dataset-{i}",
                CreationDate = DateTime.Now,
                InternalRef = Guid.NewGuid()
            });
        }

        var org = new Organization
        {
            Slug = slug,
            Name = $"Organization {slug}",
            Description = $"Description for {slug}",
            IsPublic = false,
            OwnerId = ownerId,
            CreationDate = DateTime.Now,
            Datasets = datasets
        };

        await _context.Organizations.AddAsync(org);
        await _context.SaveChangesAsync();

        return org.ToDto();
    }

    #endregion

    #endregion

    #region Helper Methods

    private void SetupAdminUser()
    {
        var adminUser = new User
        {
            UserName = "admin",
            Email = "admin@example.com",
            Id = "admin-id"
        };

        _authManagerMock.Setup(x => x.GetCurrentUser()).ReturnsAsync(adminUser);
        _authManagerMock.Setup(x => x.IsUserAdmin()).ReturnsAsync(true);
        _authManagerMock.Setup(x => x.UserExists(It.IsAny<string>())).ReturnsAsync(true);
    }

    private void SetupDefaultAuthManagerBehavior()
    {
        _authManagerMock.Setup(x => x.CanListOrganizations(It.IsAny<User>())).ReturnsAsync(true);
        _authManagerMock.Setup(x => x.RequestAccess(It.IsAny<Organization>(), It.IsAny<AccessType>()))
            .ReturnsAsync(true);
        _authManagerMock.Setup(x => x.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .ReturnsAsync(true);
        _authManagerMock.Setup(x => x.IsOwnerActive(It.IsAny<string?>())).ReturnsAsync(true);
    }

    private static OrganizationRequestDto CreateTestOrganizationDto(string slug, string? owner = null)
    {
        return new OrganizationRequestDto
        {
            Slug = slug,
            Name = "Test Organization",
            Description = "Test Description",
            IsPublic = false,
            Owner = owner
        };
    }

    private static void AssertPublicOrganization(OrganizationDto org)
    {
        org.Description.ShouldBe("Public organization");
        org.Slug.ShouldBe(MagicStrings.PublicOrganizationSlug);
        org.IsPublic.ShouldBeTrue();
        org.Owner.ShouldBeNull();
        org.Name.ShouldBe("Public");
    }

    private static async Task<RegistryContext> CreateTestRegistryContext()
    {
        var context = TestDb.CreateContext<RegistryContext>();

        var publicOrg = new Organization
        {
            Slug = MagicStrings.PublicOrganizationSlug,
            Name = "Public",
            CreationDate = DateTime.Now,
            Description = "Public organization",
            IsPublic = true,
            OwnerId = null,
            Datasets = new List<Dataset>
            {
                new Dataset
                {
                    Slug = MagicStrings.DefaultDatasetSlug,
                    CreationDate = DateTime.Now,
                    InternalRef = Guid.Parse("0a223495-84a0-4c15-b425-c7ef88110e75")
                }
            }
        };

        await context.Organizations.AddAsync(publicOrg);
        await context.SaveChangesAsync();

        return context;
    }

    private static async Task<ApplicationDbContext> CreateTestApplicationContext()
    {
        var context = TestDb.CreateContext<ApplicationDbContext>();

        var adminRole = new IdentityRole
        {
            Id = "admin-role-id",
            Name = "admin",
            NormalizedName = "ADMIN"
        };

        var standardRole = new IdentityRole
        {
            Id = "standard-role-id",
            Name = "standard",
            NormalizedName = "STANDARD"
        };

        var adminUser = new User
        {
            Id = "admin-user-id",
            UserName = "admin",
            Email = "admin@example.com",
            NormalizedUserName = "ADMIN"
        };

        await context.Roles.AddRangeAsync(adminRole, standardRole);
        await context.Users.AddAsync(adminUser);
        await context.UserRoles.AddAsync(new IdentityUserRole<string>
        {
            RoleId = adminRole.Id,
            UserId = adminUser.Id
        });

        await context.SaveChangesAsync();

        return context;
    }

    #endregion
}