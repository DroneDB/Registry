using Shouldly;
using Microsoft.EntityFrameworkCore;
using Moq;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Registry.Ports;
using Registry.Web.Services.Caching;
using Registry.Web.Services.Adapters;
using Registry.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Identity.Models;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Test.Common;
using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Registry.Web.Exceptions;
using Registry.Web.Identity;
using Registry.Web.Test.Support;

namespace Registry.Web.Test;

[TestFixture]
public class OrganizationMemberPermissionsTest : TestBase
{
    private Mock<IAuthManager> _authManagerMock;
    private MutableOptions<AppSettings> _settingsOptions;
    private Mock<IDatasetsManager> _datasetManagerMock;
    private Mock<IDatasetResolver> _utilsMock;
    private RegistryContext _context;
    private ApplicationDbContext _appContext;
    private AppSettings _appSettings;

    private User _adminUser;
    private User _ownerUser;
    private User _memberUser;
    private User _readOnlyUser;
    private Organization _testOrg;

    [SetUp]
    public async Task Setup()
    {
        _authManagerMock = new Mock<IAuthManager>();
        _appSettings = new AppSettings { EnableOrganizationMemberManagement = true };
        _settingsOptions = TestSettings.Mutable();
        _settingsOptions.Value = _appSettings;
        _datasetManagerMock = new Mock<IDatasetsManager>();
        _utilsMock = new Mock<IDatasetResolver>();

        _context = await CreateTestRegistryContext();
        _appContext = await CreateTestApplicationContext();

        await SetupTestData();

        // Set up default auth manager behavior
        _authManagerMock.Setup(x => x.CanListOrganizations(It.IsAny<User>())).ReturnsAsync(true);
        _authManagerMock.Setup(x => x.RequestAccess(It.IsAny<Organization>(), It.IsAny<AccessType>()))
            .ReturnsAsync(true);
        _authManagerMock.Setup(x => x.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .ReturnsAsync(true);
    }

    private async Task SetupTestData()
    {
        // Create users
        _adminUser = new User { Id = "admin-id", UserName = "admin", NormalizedUserName = "admin".ToUpperInvariant(), Email = "admin@test.com" };
        _ownerUser = new User { Id = "owner-id", UserName = "owner", NormalizedUserName = "owner".ToUpperInvariant(), Email = "owner@test.com" };
        _memberUser = new User { Id = "member-id", UserName = "member", NormalizedUserName = "member".ToUpperInvariant(), Email = "member@test.com" };
        _readOnlyUser = new User { Id = "readonly-id", UserName = "readonly", NormalizedUserName = "readonly".ToUpperInvariant(), Email = "readonly@test.com" };

        _appContext.Users.AddRange(_adminUser, _ownerUser, _memberUser, _readOnlyUser);
        await _appContext.SaveChangesAsync();

        // Create organization
        _testOrg = new Organization
        {
            Slug = "test-org",
            Name = "Test Organization",
            OwnerId = _ownerUser.Id,
            CreationDate = DateTime.UtcNow,
            IsPublic = false
        };
        _context.Organizations.Add(_testOrg);
        await _context.SaveChangesAsync();

        // Add members with different permission levels
        _context.Set<OrganizationUser>().AddRange(
            new OrganizationUser
            {
                OrganizationSlug = _testOrg.Slug,
                UserId = _memberUser.Id,
                Permissions = OrganizationPermissions.ReadWrite,
                GrantedAt = DateTime.UtcNow,
                GrantedBy = _ownerUser.Id
            },
            new OrganizationUser
            {
                OrganizationSlug = _testOrg.Slug,
                UserId = _readOnlyUser.Id,
                Permissions = OrganizationPermissions.ReadOnly,
                GrantedAt = DateTime.UtcNow,
                GrantedBy = _ownerUser.Id
            }
        );
        await _context.SaveChangesAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _context.DisposeAsync();
        await _appContext.DisposeAsync();
    }

    #region Permission Level Tests

    [Test]
    public void OrganizationPermission_ReadOnly_AllowsOnlyRead()
    {
        const OrganizationPermissions permission = OrganizationPermissions.ReadOnly;

        permission.HasAccess(AccessType.Read).ShouldBeTrue();
        permission.HasAccess(AccessType.Write).ShouldBeFalse();
        permission.HasAccess(AccessType.Delete).ShouldBeFalse();
        permission.CanManageMembers().ShouldBeFalse();
    }

    [Test]
    public void OrganizationPermission_ReadWrite_AllowsReadAndWrite()
    {
        const OrganizationPermissions permission = OrganizationPermissions.ReadWrite;

        permission.HasAccess(AccessType.Read).ShouldBeTrue();
        permission.HasAccess(AccessType.Write).ShouldBeTrue();
        permission.HasAccess(AccessType.Delete).ShouldBeFalse();
        permission.CanManageMembers().ShouldBeFalse();
    }

    [Test]
    public void OrganizationPermission_ReadWriteDelete_AllowsReadWriteDelete()
    {
        const OrganizationPermissions permission = OrganizationPermissions.ReadWriteDelete;

        permission.HasAccess(AccessType.Read).ShouldBeTrue();
        permission.HasAccess(AccessType.Write).ShouldBeTrue();
        permission.HasAccess(AccessType.Delete).ShouldBeTrue();
        permission.CanManageMembers().ShouldBeFalse();
    }

    [Test]
    public void OrganizationPermission_Admin_AllowsEverything()
    {
        var permission = OrganizationPermissions.Admin;

        permission.HasAccess(AccessType.Read).ShouldBeTrue();
        permission.HasAccess(AccessType.Write).ShouldBeTrue();
        permission.HasAccess(AccessType.Delete).ShouldBeTrue();
        permission.CanManageMembers().ShouldBeTrue();
    }

    #endregion

    #region GetMembers Tests

    [Test]
    public async Task GetMembers_AsOwner_ReturnsAllMembers()
    {
        SetupAsUser(_ownerUser);
        var manager = CreateManager();

        var members = (await manager.GetMembers(_testOrg.Slug)).ToList();

        members.Count.ShouldBe(2);
        members.ShouldContain(m => m.UserName == "member" && m.Permissions == OrganizationPermissions.ReadWrite);
        members.ShouldContain(m => m.UserName == "readonly" && m.Permissions == OrganizationPermissions.ReadOnly);
    }

    [Test]
    public async Task GetMembers_AsAdmin_ReturnsAllMembers()
    {
        SetupAsAdmin(_adminUser);
        var manager = CreateManager();

        var members = (await manager.GetMembers(_testOrg.Slug)).ToList();

        members.Count.ShouldBe(2);
    }

    private static readonly string[] AddedOutOfOrder = ["Zed", "Bob", "alice"];
    private static readonly string[] MembersByName = ["alice", "Bob", "member", "readonly", "Zed"];

    // The table has no order of its own: the members come back by user name, upper and lower case alike (FR-ORG-26)
    [Test]
    public async Task GetMembers_ReturnsTheMembersByUserNameIgnoringCase()
    {
        // Added in the reverse of the expected order, with mixed case: an ordinal sort would put Zed and Bob first
        foreach (var name in AddedOutOfOrder)
        {
            var user = new User { Id = $"{name}-id", UserName = name, NormalizedUserName = name.ToUpperInvariant(), Email = $"{name}@test.com" };
            _appContext.Users.Add(user);
            _context.Set<OrganizationUser>().Add(new OrganizationUser
            {
                OrganizationSlug = _testOrg.Slug,
                UserId = user.Id,
                Permissions = OrganizationPermissions.ReadOnly,
                GrantedAt = DateTime.UtcNow,
                GrantedBy = _ownerUser.Id
            });
        }
        await _appContext.SaveChangesAsync();
        await _context.SaveChangesAsync();

        SetupAsUser(_ownerUser);
        var manager = CreateManager();

        var members = (await manager.GetMembers(_testOrg.Slug)).Select(m => m.UserName).ToList();

        members.ShouldBe(MembersByName);
    }

    // The member list (user names, e-mails, levels) is the row organization.manageMembers: not for a ReadWrite member
    [Test]
    public async Task GetMembers_AsMember_IsRefused()
    {
        SetupAsUser(_memberUser);
        var manager = CreateManager();

        await Should.ThrowAsync<ForbiddenException>(() => manager.GetMembers(_testOrg.Slug));
    }

    [Test]
    public async Task GetMembers_NonExistentOrg_ThrowsNotFoundException()
    {
        SetupAsUser(_ownerUser);
        var manager = CreateManager();

        var action = () => manager.GetMembers("non-existent-org");
        await Should.ThrowAsync<NotFoundException>(action);
    }

    #endregion

    #region AddMember Tests

    [Test]
    public async Task AddMember_AsOwner_Succeeds()
    {
        var newUser = new User { Id = "new-user-id", UserName = "newuser", NormalizedUserName = "newuser".ToUpperInvariant(), Email = "new@test.com" };
        _appContext.Users.Add(newUser);
        await _appContext.SaveChangesAsync();

        SetupAsUser(_ownerUser);
        var manager = CreateManager();

        await manager.AddMember(_testOrg.Slug, newUser.UserName, OrganizationPermissions.ReadWrite);

        var orgUser = await _context.Set<OrganizationUser>()
            .FirstOrDefaultAsync(u => u.UserId == newUser.Id && u.OrganizationSlug == _testOrg.Slug);

        orgUser.ShouldNotBeNull();
        orgUser.Permissions.ShouldBe(OrganizationPermissions.ReadWrite);
        orgUser.GrantedBy.ShouldBe(_ownerUser.Id);
    }

    [Test]
    public async Task AddMember_WhenFeatureDisabled_ThrowsException()
    {
        _appSettings.EnableOrganizationMemberManagement = false;
        SetupAsUser(_ownerUser);
        var manager = CreateManager();

        var ex = await Should.ThrowAsync<ForbiddenException>(
            manager.AddMember(_testOrg.Slug, "some-user-id", OrganizationPermissions.ReadWrite)
        );

        ex.Message.ShouldContain("disabled");
    }

    [Test]
    public async Task AddMember_AsReadOnlyMember_ThrowsForbidden()
    {
        SetupAsUser(_readOnlyUser);
        var manager = CreateManager();

        await Should.ThrowAsync<ForbiddenException>(
            manager.AddMember(_testOrg.Slug, "some-user-id", OrganizationPermissions.ReadWrite)
        );
    }

    [Test]
    public async Task AddMember_OwnerAsTarget_ThrowsException()
    {
        SetupAsUser(_ownerUser);
        var manager = CreateManager();

        await Should.ThrowAsync<BadRequestException>(
            manager.AddMember(_testOrg.Slug, _ownerUser.UserName.ShouldNotBeNull(), OrganizationPermissions.ReadWrite)
        );
    }

    [Test]
    public async Task AddMember_AlreadyMember_ThrowsConflict()
    {
        SetupAsUser(_ownerUser);
        var manager = CreateManager();

        await Should.ThrowAsync<ConflictException>(
            manager.AddMember(_testOrg.Slug, _memberUser.UserName.ShouldNotBeNull(), OrganizationPermissions.ReadWrite)
        );
    }

    #endregion

    #region UpdateMemberPermission Tests

    [Test]
    public async Task UpdateMemberPermission_AsOwner_Succeeds()
    {
        SetupAsUser(_ownerUser);
        var manager = CreateManager();

        await manager.UpdateMemberPermission(_testOrg.Slug, _memberUser.UserName.ShouldNotBeNull(), OrganizationPermissions.Admin);

        var orgUser = await _context.Set<OrganizationUser>()
            .FirstOrDefaultAsync(u => u.UserId == _memberUser.Id);

        orgUser.ShouldNotBeNull().Permissions.ShouldBe(OrganizationPermissions.Admin);
    }

    [Test]
    public async Task UpdateMemberPermission_AsAdmin_Succeeds()
    {
        SetupAsAdmin(_adminUser);
        var manager = CreateManager();

        await manager.UpdateMemberPermission(_testOrg.Slug, _memberUser.UserName.ShouldNotBeNull(), OrganizationPermissions.ReadWriteDelete);

        var orgUser = await _context.Set<OrganizationUser>()
            .FirstOrDefaultAsync(u => u.UserId == _memberUser.Id);

        orgUser.ShouldNotBeNull().Permissions.ShouldBe(OrganizationPermissions.ReadWriteDelete);
    }

    [Test]
    public async Task UpdateMemberPermission_NonMember_ThrowsNotFound()
    {
        SetupAsUser(_ownerUser);
        var manager = CreateManager();

        await Should.ThrowAsync<NotFoundException>(
            manager.UpdateMemberPermission(_testOrg.Slug, "non-existent-user", OrganizationPermissions.ReadWrite)
        );
    }

    #endregion

    #region RemoveMember Tests

    [Test]
    public async Task RemoveMember_AsOwner_Succeeds()
    {
        SetupAsUser(_ownerUser);
        var manager = CreateManager();

        await manager.RemoveMember(_testOrg.Slug, _memberUser.UserName.ShouldNotBeNull());

        var orgUser = await _context.Set<OrganizationUser>()
            .FirstOrDefaultAsync(u => u.UserId == _memberUser.Id);

        orgUser.ShouldBeNull();
    }

    [Test]
    public async Task RemoveMember_NonExistentUser_ThrowsNotFound()
    {
        SetupAsUser(_ownerUser);
        var manager = CreateManager();

        await Should.ThrowAsync<NotFoundException>(
            manager.RemoveMember(_testOrg.Slug, "non-existent-user")
        );
    }

    [Test]
    public async Task RemoveMember_WhenFeatureDisabled_ThrowsException()
    {
        _appSettings.EnableOrganizationMemberManagement = false;
        SetupAsUser(_ownerUser);
        var manager = CreateManager();

        await Should.ThrowAsync<ForbiddenException>(
            manager.RemoveMember(_testOrg.Slug, _memberUser.UserName.ShouldNotBeNull())
        );
    }

    #endregion

    #region Helper Methods

    private OrganizationsManager CreateManager()
    {
        return TestOrganizations.Create(_authManagerMock.Object, new DatasetAccessResolver(_utilsMock.Object, _authManagerMock.Object, Mock.Of<IDdbManager>(), TestPaths.Policy), _context, _utilsMock.Object, _datasetManagerMock.Object, _appContext, TestSettings.Options<AccountOptions>(_settingsOptions), new OrganizationMembershipService(_context, _appContext, new UpperInvariantLookupNormalizer(),
                NullLogger<OrganizationMembershipService>.Instance));
    }

    // Who may manage the members is the row organization.manageMembers, which the access rules answer (their cases are
    // in PermissionMatrixHttpTests): here the owner of the test organization and an administrator of the instance; no
    // member of it has the Admin level
    private void SetupAsUser(User user)
    {
        _authManagerMock.Setup(x => x.GetCurrentUser()).ReturnsAsync(user);
        _authManagerMock.Setup(x => x.IsUserAdmin()).ReturnsAsync(false);
        ManagesMembers(user.Id == _testOrg.OwnerId);
    }

    private void SetupAsAdmin(User user)
    {
        _authManagerMock.Setup(x => x.GetCurrentUser()).ReturnsAsync(user);
        _authManagerMock.Setup(x => x.IsUserAdmin()).ReturnsAsync(true);
        ManagesMembers(true);
    }

    private void ManagesMembers(bool may) =>
        _authManagerMock.Setup(x => x.RequestAccess(It.IsAny<Organization>(), PermissionMatrix.OrganizationManageMembers))
            .ReturnsAsync(may);

    private static async Task<RegistryContext> CreateTestRegistryContext()
    {
        var context = TestDb.CreateContext<RegistryContext>();
        await context.Database.EnsureCreatedAsync();
        return context;
    }

    private static async Task<ApplicationDbContext> CreateTestApplicationContext()
    {
        var context = TestDb.CreateContext<ApplicationDbContext>();
        await context.Database.EnsureCreatedAsync();
        return context;
    }

    #endregion
}
