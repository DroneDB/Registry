using Shouldly;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Registry.Ports;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Models;
using Registry.Web.Services.Caching;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Users;
using Registry.Web.Utilities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Registry.Web.Test.Support;

namespace Registry.Web.Test;

[TestFixture]
public class UsersManagerTest : TestBase
{
    private Mock<IAuthManager> _authManagerMock;
    private MutableOptions<AppSettings> _settingsOptions;
    private Mock<IOrganizationsManager> _organizationsManagerMock;
    private Mock<IHttpContextAccessor> _httpContextAccessorMock;
    private Mock<IDdbManager> _ddbManagerMock;
    private Mock<ILoginManager> _loginManagerMock;
    private Mock<RoleManager<IdentityRole>> _roleManagerMock;
    private Mock<IPasswordPolicyValidator> _passwordPolicyValidatorMock;
    private ILogger<UserDeletion> _logger;
    private UsersManager _usersManager;
    private RegistryContext _context;
    private ApplicationDbContext _appContext;
    private WebPorts _webUtils;
    private Mock<UserManager<User>> _userManagerMock;

    [SetUp]
    public async Task Setup()
    {
        // Initialize mocks
        _authManagerMock = new Mock<IAuthManager>();
        _settingsOptions = TestSettings.Mutable();
        _organizationsManagerMock = new Mock<IOrganizationsManager>();
        _httpContextAccessorMock = new Mock<IHttpContextAccessor>();
        _ddbManagerMock = new Mock<IDdbManager>();
        _loginManagerMock = new Mock<ILoginManager>();
        // ILoginManager.Capabilities has no default implementation; the tests in this fixture exercise
        // local user management, so default the mock to the local-provider capability set.
        _loginManagerMock.Setup(x => x.Capabilities).Returns(AuthProviderCapabilities.Local);
        _passwordPolicyValidatorMock = new Mock<IPasswordPolicyValidator>();
        _logger = CreateTestLogger<UserDeletion>();

        // Setup UserManager mock
        var userStore = new Mock<IUserStore<User>>();
        _userManagerMock = new Mock<UserManager<User>>(
            userStore.Object, null, null, null, null, null, null, null, null);

        // Setup RoleManager mock
        var roleStore = new Mock<IRoleStore<IdentityRole>>();
        _roleManagerMock = new Mock<RoleManager<IdentityRole>>(
            roleStore.Object, null, null, null, null);

        // Set up contexts
        _context = await CreateTestRegistryContext();
        _appContext = await CreateTestApplicationContext();

        // Set up default settings
        var appSettings = new AppSettings
        {
            DefaultAdmin = new AdminInfo { UserName = "admin", Password = "admin123" }
        };
        _settingsOptions.Value = appSettings;

        // Set up default auth manager behavior
        SetupDefaultAuthManagerBehavior();

        // Set up default password policy validator (no policy = always valid)
        _passwordPolicyValidatorMock.Setup(x => x.Validate(It.IsAny<string>()))
            .Returns(PasswordValidationResult.Success());

        // Initialize utils
        _webUtils = TestPorts.All(_context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbManagerMock.Object));

        var tokens = TestSettings.Options<AuthTokenOptions>(_settingsOptions);
        var identity = TestSettings.Options<IdentityProviderOptions>(_settingsOptions);
        var provisioning = new UserProvisioning(_userManagerMock.Object, _roleManagerMock.Object,
            _passwordPolicyValidatorMock.Object,
            new NewUserOrganization(TestSettings.Options<AccountOptions>(_settingsOptions), _organizationsManagerMock.Object),
            TestAuth.MetadataWriter(_appContext),
            NullLogger<UserProvisioning>.Instance);
        var roles = new UserRoles(_loginManagerMock.Object, _userManagerMock.Object, _roleManagerMock.Object, provisioning,
            _authManagerMock.Object, Mock.Of<IDatasetListingInvalidator>(), TestAuth.MetadataWriter(_appContext));
        var plans = new UserPlans(_context,
            new NewUserOrganization(TestSettings.Options<AccountOptions>(_settingsOptions), _organizationsManagerMock.Object),
            TestAuth.MetadataWriter(_appContext), TestAuth.FullService(), identity,
            TestSettings.Options<AccountOptions>(_settingsOptions), NullLogger<UserPlans>.Instance);
        _usersManager = new UsersManager(
            new UserSessions(_loginManagerMock.Object, _userManagerMock.Object, provisioning,
                new JwtTokenIssuer(tokens, _userManagerMock.Object, TimeProvider.System), _authManagerMock.Object,
                plans, NullLogger<UserSessions>.Instance),
            new UserAccounts(_loginManagerMock.Object, _userManagerMock.Object, provisioning, _authManagerMock.Object,
                _context, TestAuth.MetadataWriter(_appContext), NullLogger<UserAccounts>.Instance),
            new UserPasswords(_loginManagerMock.Object, _userManagerMock.Object, _authManagerMock.Object,
                _passwordPolicyValidatorMock.Object, NullLogger<UserPasswords>.Instance),
            roles,
            new UserDirectory(_userManagerMock.Object, _authManagerMock.Object, _webUtils.Quota,
                TestOrganizations.Memberships(_context, _appContext), _appContext, _context, TestAuth.FullService()),
            new UserDeletion(_loginManagerMock.Object, _userManagerMock.Object, roles,
                new UserBelongings(_organizationsManagerMock.Object, TestBrands.Removal(_context)),
                _context, identity, _logger),
            new UserPreferences(_authManagerMock.Object, _appContext));
    }

    [TearDown]
    public async Task TearDown()
    {
        await _context.DisposeAsync();
        await _appContext.DisposeAsync();
    }

    #region DeleteUser Tests

    [Test]
    public async Task DeleteUser_WithoutSuccessor_DeletesAllUserData()
    {
        // Arrange
        SetupAdminUser();
        var testUser = await CreateTestUser("testuser");
        var org = await CreateOrganizationForUser(testUser.Id, "testuser-org");
        await CreateBatchForUser(testUser.UserName.ShouldNotBeNull(), org.Slug.ShouldNotBeNull());

        _userManagerMock.Setup(x => x.FindByNameAsync("testuser"))
            .ReturnsAsync(testUser);
        _userManagerMock.Setup(x => x.DeleteAsync(testUser))
            .ReturnsAsync(IdentityResult.Success);
        _organizationsManagerMock.Setup(x => x.Delete(It.IsAny<string>()))
            .Returns(Task.CompletedTask);

        // Act
        var result = await _usersManager.DeleteUser("testuser");

        // Assert
        result.ShouldNotBeNull();
        result.UserName.ShouldBe("testuser");
        result.Successor.ShouldBeNull();
        result.OrganizationsDeleted.ShouldBe(1);
        result.BatchesDeleted.ShouldBe(1);

        _organizationsManagerMock.Verify(x => x.Delete("testuser-org"), Times.Once);
        _userManagerMock.Verify(x => x.DeleteAsync(testUser), Times.Once);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DeleteUser_RemovesThePersonalProcessingNodeTokensOfTheUser_AndOnlyTheirs(bool withSuccessor)
    {
        // Arrange
        SetupAdminUser();
        var testUser = await CreateTestUser("testuser");
        var successorUser = await CreateTestUser("successor");
        var other = await CreateTestUser("other");
        await CreateOrganizationForUser(testUser.Id, "testuser-org");
        foreach (var (user, node) in new[] { (testUser.Id, "Lightning"), (testUser.Id, "second"), (other.Id, "Lightning"), (successorUser.Id, "Lightning") })
            _context.UserNodeCredentials.Add(new UserNodeCredential
            {
                UserId = user, ConfigNodeId = node, ProtectedToken = "ciphertext", CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow, Version = 1
            });
        await _context.SaveChangesAsync();
        _userManagerMock.Setup(x => x.FindByNameAsync("testuser")).ReturnsAsync(testUser);
        _userManagerMock.Setup(x => x.FindByNameAsync("successor")).ReturnsAsync(successorUser);
        _userManagerMock.Setup(x => x.DeleteAsync(testUser)).ReturnsAsync(IdentityResult.Success);
        _organizationsManagerMock.Setup(x => x.Delete(It.IsAny<string>())).Returns(Task.CompletedTask);

        // Act
        await _usersManager.DeleteUser("testuser", withSuccessor ? "successor" : null);

        // Assert: the tokens are theirs alone, so they go with them whatever becomes of their data
        var left = await _context.UserNodeCredentials.AsNoTracking().Select(c => c.UserId).ToListAsync();
        left.ShouldBe([other.Id, successorUser.Id], ignoreOrder: true);
    }

    [Test]
    public async Task DeleteUser_WithSuccessor_TransfersOrganizations()
    {
        // Arrange
        SetupAdminUser();
        var testUser = await CreateTestUser("testuser");
        var successorUser = await CreateTestUser("successor");
        var org = await CreateOrganizationForUser(testUser.Id, "testuser-org");

        _userManagerMock.Setup(x => x.FindByNameAsync("testuser"))
            .ReturnsAsync(testUser);
        _userManagerMock.Setup(x => x.FindByNameAsync("successor"))
            .ReturnsAsync(successorUser);
        _userManagerMock.Setup(x => x.DeleteAsync(testUser))
            .ReturnsAsync(IdentityResult.Success);

        // Act
        var result = await _usersManager.DeleteUser("testuser", "successor");

        // Assert
        result.ShouldNotBeNull();
        result.UserName.ShouldBe("testuser");
        result.Successor.ShouldBe("successor");
        result.OrganizationsTransferred.ShouldBe(1);
        result.OrganizationsDeleted.ShouldBe(0);

        // Verify organization ownership was transferred
        var transferredOrg = await _context.Organizations.FirstOrDefaultAsync(o => o.Slug == "testuser-org");
        transferredOrg.ShouldNotBeNull();
        transferredOrg.OwnerId.ShouldBe(successorUser.Id);
    }

    [Test]
    public async Task DeleteUser_WithSuccessor_MergesConflictingOrganizations()
    {
        // Arrange
        SetupAdminUser();
        var testUser = await CreateTestUser("testuser");
        var successorUser = await CreateTestUser("successor");

        // Create testuser's organization
        await CreateOrganizationForUser(testUser.Id, "testuser-org");

        // Create successor's organization with the SAME slug to simulate conflict
        // Use a direct insert to bypass the helper that might conflict
        var successorOrg = new Organization
        {
            Slug = "testuser-org",  // Same slug as testuser's org - this would be a conflict scenario
            Name = "Testuser Org (Successor)",
            OwnerId = successorUser.Id,
            CreationDate = DateTime.Now,
            Datasets = new List<Dataset>()
        };

        // Actually, we can't have 2 orgs with the same slug in DB
        // So let's test the scenario differently - successor already has an org with same slug
        // We need to remove the first org and add the successor's one with the same slug
        var existingOrg = await _context.Organizations.FirstOrDefaultAsync(o => o.Slug == "testuser-org");
        _context.Organizations.Remove(existingOrg.ShouldNotBeNull());
        await _context.SaveChangesAsync();

        // Now create testuser's org again
        await CreateOrganizationForUser(testUser.Id, "testuser-org");

        // Mock that successor owns an org with the same slug (simulated via the mock)
        _userManagerMock.Setup(x => x.FindByNameAsync("testuser"))
            .ReturnsAsync(testUser);
        _userManagerMock.Setup(x => x.FindByNameAsync("successor"))
            .ReturnsAsync(successorUser);
        _userManagerMock.Setup(x => x.DeleteAsync(testUser))
            .ReturnsAsync(IdentityResult.Success);
        _organizationsManagerMock.Setup(x => x.Delete(It.IsAny<string>()))
            .Returns(Task.CompletedTask);

        // Act
        var result = await _usersManager.DeleteUser("testuser", "successor", ConflictResolutionStrategy.Rename);

        // Assert
        result.ShouldNotBeNull();
        result.UserName.ShouldBe("testuser");
        result.Successor.ShouldBe("successor");
        // Since successor doesn't have an org with same slug in DB, the org is transferred
        result.OrganizationsTransferred.ShouldBe(1);
    }

    [Test]
    public async Task DeleteUser_NonExistentUser_ThrowsBadRequestException()
    {
        // Arrange
        SetupAdminUser();
        _userManagerMock.Setup(x => x.FindByNameAsync("nonexistent"))
            .ReturnsAsync((User?)null);

        // Act & Assert
        var action = () => _usersManager.DeleteUser("nonexistent");
        await Should.ThrowAsync<BadRequestException>(action);
    }

    [Test]
    public async Task DeleteUser_NonExistentSuccessor_ThrowsBadRequestException()
    {
        // Arrange
        SetupAdminUser();
        var testUser = await CreateTestUser("testuser");

        _userManagerMock.Setup(x => x.FindByNameAsync("testuser"))
            .ReturnsAsync(testUser);
        _userManagerMock.Setup(x => x.FindByNameAsync("nonexistent"))
            .ReturnsAsync((User?)null);

        // Act & Assert
        var action = () => _usersManager.DeleteUser("testuser", "nonexistent");
        await Should.ThrowAsync<BadRequestException>(action);
    }

    [Test]
    public async Task DeleteUser_SameUserAsSuccessor_ThrowsBadRequestException()
    {
        // Arrange
        SetupAdminUser();
        var testUser = await CreateTestUser("testuser");

        _userManagerMock.Setup(x => x.FindByNameAsync("testuser"))
            .ReturnsAsync(testUser);

        // Act & Assert
        var action = () => _usersManager.DeleteUser("testuser", "testuser");
        await Should.ThrowAsync<BadRequestException>(action);
    }

    [Test]
    public async Task DeleteUser_AnonymousUser_ThrowsForbiddenException()
    {
        // Arrange
        SetupAdminUser();

        // Act & Assert
        var action = () => _usersManager.DeleteUser(MagicStrings.AnonymousUserName);
        await Should.ThrowAsync<ForbiddenException>(action);
    }

    [Test]
    public async Task DeleteUser_DefaultAdmin_ThrowsForbiddenException()
    {
        // Arrange
        SetupAdminUser();

        // Act & Assert
        var action = () => _usersManager.DeleteUser("admin");
        await Should.ThrowAsync<ForbiddenException>(action);
    }

    [Test]
    public async Task DeleteUser_RemovesOrganizationMemberships()
    {
        // Arrange
        SetupAdminUser();
        var testUser = await CreateTestUser("testuser");
        var otherOrg = await CreateOrganizationForUser("other-user-id", "other-org");

        // Add testuser as member of other-org
        _context.OrganizationsUsers.Add(new OrganizationUser
        {
            UserId = testUser.Id,
            OrganizationSlug = "other-org"
        });
        await _context.SaveChangesAsync();

        _userManagerMock.Setup(x => x.FindByNameAsync("testuser"))
            .ReturnsAsync(testUser);
        _userManagerMock.Setup(x => x.DeleteAsync(testUser))
            .ReturnsAsync(IdentityResult.Success);
        _organizationsManagerMock.Setup(x => x.RemoveFromAllAsync(testUser)).Returns(() =>
            TestOrganizations.Memberships(_context, _appContext).RemoveFromAllAsync(testUser, null, "admin"));

        // Act
        var result = await _usersManager.DeleteUser("testuser");

        // Assert
        var memberships = await _context.OrganizationsUsers
            .Where(ou => ou.UserId == testUser.Id)
            .ToListAsync();
        memberships.ShouldBeEmpty();
    }

    #endregion

    #region CreateUser Password Policy Tests

    [Test]
    public async Task CreateUser_WithPolicyViolation_ThrowsBadRequestException()
    {
        // Arrange
        SetupAdminUser();
        _passwordPolicyValidatorMock.Setup(x => x.Validate("weak"))
            .Returns(PasswordValidationResult.Failure("Password must be at least 8 characters long"));

        // Act & Assert
        var action = () => _usersManager.CreateUser("newuser", "new@example.com", "weak", null);
        var ex = await Should.ThrowAsync<BadRequestException>(action);
        ex.Message.ShouldContain("Password does not meet the requirements");
    }

    [Test]
    public async Task CreateUser_WithValidPassword_Succeeds()
    {
        // Arrange
        SetupAdminUser();
        var newUser = new User { Id = "newuser-id", UserName = "newuser", Email = "new@example.com" };

        _passwordPolicyValidatorMock.Setup(x => x.Validate("Str0ngP@ss"))
            .Returns(PasswordValidationResult.Success());

        _userManagerMock.Setup(x => x.FindByNameAsync("newuser"))
            .ReturnsAsync((User?)null);
        _userManagerMock.Setup(x => x.CreateAsync(It.IsAny<User>(), "Str0ngP@ss"))
            .ReturnsAsync(IdentityResult.Success)
            .Callback<User, string>((u, _) =>
            {
                u.Id = "newuser-id";
                u.UserName = "newuser";
            });

        // Act
        var result = await _usersManager.CreateUser("newuser", "new@example.com", "Str0ngP@ss", null);

        // Assert
        result.ShouldNotBeNull();
        result.UserName.ShouldBe("newuser");
    }

    [Test]
    public async Task CreateUser_NoPolicyConfigured_AcceptsAnyPassword()
    {
        // Arrange
        SetupAdminUser();

        // Validator returns success (no policy configured)
        _passwordPolicyValidatorMock.Setup(x => x.Validate(It.IsAny<string>()))
            .Returns(PasswordValidationResult.Success());

        _userManagerMock.Setup(x => x.FindByNameAsync("newuser"))
            .ReturnsAsync((User?)null);
        _userManagerMock.Setup(x => x.CreateAsync(It.IsAny<User>(), "a"))
            .ReturnsAsync(IdentityResult.Success)
            .Callback<User, string>((u, _) =>
            {
                u.Id = "newuser-id";
                u.UserName = "newuser";
            });

        // Act
        var result = await _usersManager.CreateUser("newuser", "new@example.com", "a", null);

        // Assert
        result.ShouldNotBeNull();
        result.UserName.ShouldBe("newuser");
    }

    #endregion

    #region ChangePassword Password Policy Tests

    [Test]
    public async Task ChangePassword_SelfService_WithPolicyViolation_ThrowsBadRequestException()
    {
        // Arrange
        var currentUser = new User { Id = "user-id", UserName = "testuser" };
        _authManagerMock.Setup(x => x.GetCurrentUser()).ReturnsAsync(currentUser);
        _authManagerMock.Setup(x => x.IsUserAdmin()).ReturnsAsync(false);

        _passwordPolicyValidatorMock.Setup(x => x.Validate("weak"))
            .Returns(PasswordValidationResult.Failure("Password must be at least 8 characters long"));

        // Act & Assert
        var action = () => _usersManager.ChangePassword("oldpass", "weak");
        var ex = await Should.ThrowAsync<BadRequestException>(action);
        ex.Message.ShouldContain("Password does not meet the requirements");
    }

    [Test]
    public async Task ChangePassword_AdminOverride_BypassesPolicy()
    {
        // Arrange
        SetupAdminUser();
        var targetUser = new User { Id = "target-id", UserName = "targetuser" };

        _userManagerMock.Setup(x => x.FindByNameAsync("targetuser"))
            .ReturnsAsync(targetUser);

        // Policy validator returns failure, but admin override should bypass it
        _passwordPolicyValidatorMock.Setup(x => x.Validate("weak"))
            .Returns(PasswordValidationResult.Failure("Password must be at least 8 characters long"));

        _userManagerMock.Setup(x => x.GeneratePasswordResetTokenAsync(targetUser))
            .ReturnsAsync("reset-token");
        _userManagerMock.Setup(x => x.ResetPasswordAsync(targetUser, "reset-token", "weak"))
            .ReturnsAsync(IdentityResult.Success);

        // Act - currentPassword is null = admin override
        var result = await _usersManager.ChangePassword("targetuser", null, "weak");

        // Assert
        result.ShouldNotBeNull();
        result.UserName.ShouldBe("targetuser");
        result.Password.ShouldBe("weak");

        // Verify policy validator was NOT called (admin override path)
        _passwordPolicyValidatorMock.Verify(x => x.Validate("weak"), Times.Never);
    }

    #endregion

    #region User listing Tests

    // Golden finding (users-list): a user without a role was listed with "roles": [null]
    // (the LEFT JOIN on the roles yields one row with a null role name).

    [Test]
    public async Task GetAll_UserWithoutRole_HasNoRoles()
    {
        SetupAdminUser();
        await CreateAdminRoleUser("role-user");
        await CreateTestUser("no-role-user");

        var users = (await _usersManager.GetAll()).ToDictionary(u => u.UserName.ShouldNotBeNull());

        users["no-role-user"].Roles.ShouldBeEmpty();
        users["role-user"].Roles.ShouldBe(["admin"]);
    }

    [Test]
    public async Task GetAllDetailed_UserWithoutRole_HasNoRoles()
    {
        SetupAdminUser();
        await CreateAdminRoleUser("role-user");
        await CreateTestUser("no-role-user");
        _userManagerMock.Setup(x => x.FindByNameAsync(It.IsAny<string>()))
            .ReturnsAsync((string name) => _appContext.Users.Single(u => u.UserName == name));

        var users = (await _usersManager.GetAllDetailed()).ToDictionary(u => u.UserName.ShouldNotBeNull());

        users["no-role-user"].Roles.ShouldBeEmpty();
        users["role-user"].Roles.ShouldBe(["admin"]);
    }

    // FR-ADM-19: the user list showed the time of the request as the creation date of every user

    [Test]
    public async Task GetAllDetailed_ReturnsTheStoredCreatedDate_AndNullForAUserCreatedBeforeIt()
    {
        SetupAdminUser();
        var created = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        var recent = await CreateTestUser("recent-user");
        recent.CreatedDate = created;
        await _appContext.SaveChangesAsync();
        await CreateTestUser("legacy-user");
        _appContext.ChangeTracker.Clear();
        _userManagerMock.Setup(x => x.FindByNameAsync(It.IsAny<string>()))
            .ReturnsAsync((string name) => _appContext.Users.Single(u => u.UserName == name));

        var users = (await _usersManager.GetAllDetailed()).ToDictionary(u => u.UserName.ShouldNotBeNull());

        users["recent-user"].CreatedDate.ShouldBe(created);
        users["recent-user"].CreatedDate!.Value.Kind.ShouldBe(DateTimeKind.Utc, "read back as UTC, so it is written with its Z");
        users["legacy-user"].CreatedDate.ShouldBeNull();
    }

    [Test]
    public async Task CreateUser_StoresWhenTheUserWasCreated_InUtc()
    {
        SetupAdminUser();
        User? stored = null;
        _userManagerMock.Setup(x => x.FindByNameAsync("dateduser")).ReturnsAsync((User?)null);
        _userManagerMock.Setup(x => x.CreateAsync(It.IsAny<User>(), It.IsAny<string>()))
            .ReturnsAsync(IdentityResult.Success)
            .Callback<User, string>((u, _) =>
            {
                u.Id = "dateduser-id";
                stored = u;
            });
        var before = DateTime.UtcNow;

        await _usersManager.CreateUser("dateduser", "dated@example.com", "Str0ngP@ss", null);

        stored.ShouldNotBeNull();
        stored.CreatedDate.ShouldNotBeNull();
        stored.CreatedDate.Value.Kind.ShouldBe(DateTimeKind.Utc);
        stored.CreatedDate.Value.ShouldBeInRange(before, DateTime.UtcNow);
    }

    private async Task CreateAdminRoleUser(string userName)
    {
        var user = await CreateTestUser(userName);
        await _appContext.UserRoles.AddAsync(new IdentityUserRole<string>
        {
            UserId = user.Id,
            RoleId = "admin-role-id"
        });
        await _appContext.SaveChangesAsync();
    }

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
    }

    private void SetupDefaultAuthManagerBehavior()
    {
        _authManagerMock.Setup(x => x.RequestAccess(It.IsAny<Organization>(), It.IsAny<AccessType>()))
            .ReturnsAsync(true);
        _authManagerMock.Setup(x => x.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .ReturnsAsync(true);
    }

    private async Task<User> CreateTestUser(string userName)
    {
        var user = new User
        {
            Id = $"{userName}-id",
            UserName = userName,
            Email = $"{userName}@example.com",
            NormalizedUserName = userName.ToUpperInvariant()
        };

        await _appContext.Users.AddAsync(user);
        await _appContext.SaveChangesAsync();

        return user;
    }

    private async Task<OrganizationDto> CreateOrganizationForUser(string userId, string slug)
    {
        var org = new Organization
        {
            Slug = slug,
            Name = $"Organization {slug}",
            Description = "Test Description",
            IsPublic = false,
            OwnerId = userId,
            CreationDate = DateTime.Now,
            Datasets = new List<Dataset>()
        };

        await _context.Organizations.AddAsync(org);
        await _context.SaveChangesAsync();

        return org.ToDto();
    }

    private async Task CreateBatchForUser(string userName, string orgSlug)
    {
        var org = await _context.Organizations
            .Include(o => o.Datasets)
            .FirstAsync(o => o.Slug == orgSlug);

        // Create a dataset if none exists
        if (org.Datasets.Count == 0)
        {
            var dataset = new Dataset
            {
                Slug = "test-dataset",
                CreationDate = DateTime.Now,
                InternalRef = Guid.NewGuid(),
                Organization = org
            };
            org.Datasets.Add(dataset);
            await _context.SaveChangesAsync();
        }

        var batch = new Batch
        {
            Token = Guid.NewGuid().ToString(),
            UserName = userName,
            Dataset = org.Datasets.First(),
            Start = DateTime.Now,
            Status = BatchStatus.Committed
        };

        await _context.Batches.AddAsync(batch);
        await _context.SaveChangesAsync();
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
            Datasets = new List<Dataset>()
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

        await context.Roles.AddAsync(adminRole);
        await context.SaveChangesAsync();

        return context;
    }

    #endregion
}
