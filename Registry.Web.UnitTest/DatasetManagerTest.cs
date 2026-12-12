using System;
using System.Threading;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Moq;
using System.Text.Json;
using NUnit.Framework;
using Registry.Adapters;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Models.DTO;
using Entry = Registry.Ports.DroneDB.Entry;
using Registry.Web.Test.Support;
using Registry.Web.Services.Caching;

namespace Registry.Web.Test;

[TestFixture]
public class DatasetManagerTest : TestBase
{

    private Mock<IAuthManager> _authManagerMock;
    private MutableOptions<AppSettings> _settingsOptions;
    private Mock<IDdbManager> _ddbFactoryMock;
    private Mock<IHttpContextAccessor> _httpContextAccessorMock;
    private Mock<IDatasetListingInvalidator> _listingsMock;
    private Mock<IBackgroundJobsProcessor> _backgroundJobMock;
    private IFileSystem _fileSystem;

    /// <summary>The manager over the test's collaborators; the listing invalidator is the mock.</summary>
    private DatasetsManager CreateManager(RegistryContext context, WebPorts utils, IFileSystem? fileSystem = null) =>
        TestDatasets.Manager(context, utils, _ddbFactoryMock.WithFolders(() => _settingsOptions.Value.DatasetsPath).Object,
            _authManagerMock.Object, _listingsMock.Object, fileSystem ?? _fileSystem, _backgroundJobMock.Object,
            TestSettings.Options<ThumbnailOptions>(_settingsOptions));

    [SetUp]
    public void Setup()
    {
        _settingsOptions = TestSettings.Mutable();
        _authManagerMock = new Mock<IAuthManager>();

        // Every dataset is listed unless a test says otherwise: which ones a listing shows is covered over the real
        // rules by the listing tests
        _authManagerMock.Setup(o => o.CanListDataset(It.IsAny<Dataset>())).ReturnsAsync(true);
        _ddbFactoryMock = new Mock<IDdbManager>();
        _listingsMock = new Mock<IDatasetListingInvalidator>();
        _httpContextAccessorMock = new Mock<IHttpContextAccessor>();
        _backgroundJobMock = new Mock<IBackgroundJobsProcessor>();
        _fileSystem = new FileSystem();
    }

    [Test]
    public async Task List_Default_Ok()
    {
        const string expectedSlug = MagicStrings.DefaultDatasetSlug;
        const string expectedName = "Default";


        await using var context = GetTest1Context();
        _settingsOptions.Value = _settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetDatasetPermissions(It.IsAny<Dataset>()))
            .Returns(Task.FromResult(new DatasetPermissionsDto
            {
                CanRead = true,
                CanWrite = true,
                CanDelete = true
            }));

        var utils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbMock = new Mock<IDDB>();
        ddbMock.Setup(x => x.GetInfo()).Returns(new Entry{
                Properties = TestJson.Props(new Dictionary<string, object?>
                {
                    {"public", true },
                    {"name", expectedName}
                }),
                Size = 1000,
                ModifiedTime = DateTime.Now
            }
        );

        _ddbFactoryMock.Setup(x => x.Get(It.IsAny<string>(), It.IsAny<Guid>())).Returns(ddbMock.Object);

        var datasetsManager = CreateManager(context, utils);

        var list = (await datasetsManager.List(MagicStrings.PublicOrganizationSlug)).ToArray();

        list.Length.ShouldBe(1);

        var pub = list.First();

        pub.Slug.ShouldBe(expectedSlug);

        // TODO: Check test data: this should be true
        pub.Properties.ShouldNotBeNull()["public"].GetBoolean().ShouldBeTrue();
        pub.Properties["name"].GetString().ShouldBe(expectedName);


    }

    [Test]
    public async Task AddNew_StoresTheCreationDateInUtc()
    {
        // The dates are sent as UTC (DateTimeZoneHandling.Utc): a local time stored here showed
        // new datasets as created in the future on hosts east of UTC
        await using var context = GetTest1Context();
        _settingsOptions.Value = _settings;
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));
        var utils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));
        var ddbMock = new Mock<IDDB>();
        ddbMock.Setup(x => x.Meta).Returns(new Mock<Registry.Ports.DroneDB.IMetaManager>().Object);
        ddbMock.Setup(x => x.GetInfo()).Returns(new Entry { Properties = TestJson.Props() });
        _ddbFactoryMock.Setup(x => x.Get(It.IsAny<string>(), It.IsAny<Guid>())).Returns(ddbMock.Object);
        var datasetsManager = CreateManager(context, utils);

        var before = DateTime.UtcNow;
        await datasetsManager.AddNew(MagicStrings.PublicOrganizationSlug, new DatasetNewDto { Slug = "utc-check" });

        var stored = context.Datasets.Single(d => d.Slug == "utc-check").CreationDate;
        stored.ShouldBeInRange(before.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1));
    }

    [Test]
    public async Task Get_WithPermissions_PopulatesPermissionsProperty()
    {
        // Arrange
        const string orgSlug = MagicStrings.PublicOrganizationSlug;
        const string dsSlug = MagicStrings.DefaultDatasetSlug;

        await using var context = GetTest1Context();
        _settingsOptions.Value = _settings;

        // Setup auth manager to return specific permissions
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), AccessType.Read))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetDatasetPermissions(It.IsAny<Dataset>()))
            .Returns(Task.FromResult(new DatasetPermissionsDto
            {
                CanRead = true,
                CanWrite = false,
                CanDelete = false
            }));

        var utils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbMock = new Mock<IDDB>();
        ddbMock.Setup(x => x.FindSummaries(It.IsAny<EntryQuery>())).Returns([]);
        ddbMock.Setup(x => x.GetInfo()).Returns(new Entry
        {
            Properties = TestJson.Props(new Dictionary<string, object?>
            {
                {"public", true},
                {"name", "Default"}
            }),
            Size = 1000,
            ModifiedTime = DateTime.Now
        });

        _ddbFactoryMock.Setup(x => x.Get(It.IsAny<string>(), It.IsAny<Guid>()))
            .Returns(ddbMock.Object);

        var datasetsManager = CreateManager(context, utils);

        // Act
        var result = await datasetsManager.Get(orgSlug, dsSlug);

        // Assert
        result.ShouldNotBeNull();
        result.Permissions.ShouldNotBeNull();
        result.Permissions.CanRead.ShouldBeTrue();
        result.Permissions.CanWrite.ShouldBeFalse();
        result.Permissions.CanDelete.ShouldBeFalse();

        // Verify GetDatasetPermissions was called
        _authManagerMock.Verify(x => x.GetDatasetPermissions(It.IsAny<Dataset>()), Times.Once);
    }

    [Test]
    public async Task Get_WithFullAccess_PopulatesAllPermissions()
    {
        // Arrange
        const string orgSlug = MagicStrings.PublicOrganizationSlug;
        const string dsSlug = MagicStrings.DefaultDatasetSlug;

        await using var context = GetTest1Context();
        _settingsOptions.Value = _settings;

        // Setup auth manager to return full access
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), AccessType.Read))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetDatasetPermissions(It.IsAny<Dataset>()))
            .Returns(Task.FromResult(new DatasetPermissionsDto
            {
                CanRead = true,
                CanWrite = true,
                CanDelete = true
            }));

        var utils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbMock = new Mock<IDDB>();
        ddbMock.Setup(x => x.FindSummaries(It.IsAny<EntryQuery>())).Returns([]);
        ddbMock.Setup(x => x.GetInfo()).Returns(new Entry
        {
            Properties = TestJson.Props(new Dictionary<string, object?>
            {
                {"public", true},
                {"name", "Default"}
            }),
            Size = 1000,
            ModifiedTime = DateTime.Now
        });

        _ddbFactoryMock.Setup(x => x.Get(It.IsAny<string>(), It.IsAny<Guid>()))
            .Returns(ddbMock.Object);

        var datasetsManager = CreateManager(context, utils);

        // Act
        var result = await datasetsManager.Get(orgSlug, dsSlug);

        // Assert
        result.ShouldNotBeNull();
        result.Permissions.ShouldNotBeNull();
        result.Permissions.CanRead.ShouldBeTrue();
        result.Permissions.CanWrite.ShouldBeTrue();
        result.Permissions.CanDelete.ShouldBeTrue();
    }

    [Test]
    public async Task GetEntry_IncludesPermissionsInProperties()
    {
        // Arrange
        const string orgSlug = MagicStrings.PublicOrganizationSlug;
        const string dsSlug = MagicStrings.DefaultDatasetSlug;

        await using var context = GetTest1Context();
        _settingsOptions.Value = _settings;

        // Setup auth manager to return specific permissions
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), AccessType.Read))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetDatasetPermissions(It.IsAny<Dataset>()))
            .Returns(Task.FromResult(new DatasetPermissionsDto
            {
                CanRead = true,
                CanWrite = true,
                CanDelete = false
            }));

        var utils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbMock = new Mock<IDDB>();
        ddbMock.Setup(x => x.GetInfo()).Returns(new Entry
        {
            Properties = TestJson.Props(new Dictionary<string, object?>
            {
                {"public", true},
                {"name", "Default"}
            }),
            Size = 1000,
            ModifiedTime = DateTime.Now,
            Path = "."
        });

        // No cover candidate at the root
        ddbMock.Setup(x => x.EntryExists(It.IsAny<string>())).Returns(false);

        _ddbFactoryMock.Setup(x => x.Get(It.IsAny<string>(), It.IsAny<Guid>()))
            .Returns(ddbMock.Object);

        var datasetsManager = CreateManager(context, utils);

        // Act
        var result = await datasetsManager.GetEntry(orgSlug, dsSlug);

        // Assert
        result.ShouldNotBeNull();
        result.Length.ShouldBe(1);

        var entry = result.First();
        entry.Properties.ShouldNotBeNull();
        entry.Properties.ShouldContainKey("permissions");

        var permissions = entry.Properties["permissions"];

        var permissionsDict = permissions.Deserialize<Dictionary<string, bool>>();
        permissionsDict.ShouldNotBeNull();

        permissionsDict.ShouldContainKey("canRead");
        permissionsDict.ShouldContainKey("canWrite");
        permissionsDict.ShouldContainKey("canDelete");
        permissionsDict["canRead"].ShouldBeTrue();
        permissionsDict["canWrite"].ShouldBeTrue();
        permissionsDict["canDelete"].ShouldBeFalse();

        // Verify GetDatasetPermissions was called
        _authManagerMock.Verify(x => x.GetDatasetPermissions(It.IsAny<Dataset>()), Times.Once);
    }

    [Test]
    public async Task GetEntry_WithNoAccess_IncludesPermissionsAsFalse()
    {
        // Arrange
        const string orgSlug = MagicStrings.PublicOrganizationSlug;
        const string dsSlug = MagicStrings.DefaultDatasetSlug;

        await using var context = GetTest1Context();
        _settingsOptions.Value = _settings;

        // Setup auth manager to return read-only access
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), AccessType.Read))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetDatasetPermissions(It.IsAny<Dataset>()))
            .Returns(Task.FromResult(new DatasetPermissionsDto
            {
                CanRead = true,
                CanWrite = false,
                CanDelete = false
            }));

        var utils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbMock = new Mock<IDDB>();
        ddbMock.Setup(x => x.GetInfo()).Returns(new Entry
        {
            Properties = TestJson.Props(new Dictionary<string, object?>
            {
                {"public", true},
                {"name", "Default"}
            }),
            Size = 1000,
            ModifiedTime = DateTime.Now,
            Path = "."
        });

        // No cover candidate at the root
        ddbMock.Setup(x => x.EntryExists(It.IsAny<string>())).Returns(false);

        _ddbFactoryMock.Setup(x => x.Get(It.IsAny<string>(), It.IsAny<Guid>()))
            .Returns(ddbMock.Object);

        var datasetsManager = CreateManager(context, utils);

        // Act
        var result = await datasetsManager.GetEntry(orgSlug, dsSlug);

        // Assert
        result.ShouldNotBeNull();
        result.Length.ShouldBe(1);

        var entry = result.First();
        var permissionsDict = entry.Properties.ShouldNotBeNull()["permissions"].Deserialize<Dictionary<string, bool>>()!;

        permissionsDict["canRead"].ShouldBeTrue();
        permissionsDict["canWrite"].ShouldBeFalse();
        permissionsDict["canDelete"].ShouldBeFalse();
    }

    [Test]
    public async Task List_IncludesPermissionsInDatasets()
    {
        // Arrange
        const string orgSlug = MagicStrings.PublicOrganizationSlug;

        await using var context = GetTest1Context();
        _settingsOptions.Value = _settings;

        // Setup auth manager to return specific permissions
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), AccessType.Read))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetDatasetPermissions(It.IsAny<Dataset>()))
            .Returns(Task.FromResult(new DatasetPermissionsDto
            {
                CanRead = true,
                CanWrite = true,
                CanDelete = false
            }));

        var utils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbMock = new Mock<IDDB>();
        ddbMock.Setup(x => x.GetInfo()).Returns(new Entry
        {
            Properties = TestJson.Props(new Dictionary<string, object?>
            {
                {"public", true},
                {"name", "Default"}
            }),
            Size = 1000,
            ModifiedTime = DateTime.Now,
            Path = "."
        });

        _ddbFactoryMock.Setup(x => x.Get(It.IsAny<string>(), It.IsAny<Guid>()))
            .Returns(ddbMock.Object);

        var datasetsManager = CreateManager(context, utils);

        // Act
        var result = await datasetsManager.List(orgSlug);

        // Assert
        result.ShouldNotBeNull();
        var datasets = result.ToList();
        datasets.Count.ShouldBe(1);

        var dataset = datasets.First();
        dataset.Permissions.ShouldNotBeNull();
        dataset.Permissions.CanRead.ShouldBeTrue();
        dataset.Permissions.CanWrite.ShouldBeTrue();
        dataset.Permissions.CanDelete.ShouldBeFalse();

        // Verify GetDatasetPermissions was called
        _authManagerMock.Verify(x => x.GetDatasetPermissions(It.IsAny<Dataset>()), Times.Once);
    }

    [Test]
    public async Task List_WithReadOnlyAccess_ReturnsCorrectPermissions()
    {
        // Arrange
        const string orgSlug = MagicStrings.PublicOrganizationSlug;

        await using var context = GetTest1Context();
        _settingsOptions.Value = _settings;

        // Setup auth manager to return read-only permissions
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), AccessType.Read))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetDatasetPermissions(It.IsAny<Dataset>()))
            .Returns(Task.FromResult(new DatasetPermissionsDto
            {
                CanRead = true,
                CanWrite = false,
                CanDelete = false
            }));

        var utils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbMock = new Mock<IDDB>();
        ddbMock.Setup(x => x.GetInfo()).Returns(new Entry
        {
            Properties = TestJson.Props(new Dictionary<string, object?>
            {
                {"public", true},
                {"name", "Default"}
            }),
            Size = 1000,
            ModifiedTime = DateTime.Now,
            Path = "."
        });

        _ddbFactoryMock.Setup(x => x.Get(It.IsAny<string>(), It.IsAny<Guid>()))
            .Returns(ddbMock.Object);

        var datasetsManager = CreateManager(context, utils);

        // Act
        var result = await datasetsManager.List(orgSlug);

        // Assert
        result.ShouldNotBeNull();
        var datasets = result.ToList();
        datasets.Count.ShouldBe(1);

        var dataset = datasets.First();
        dataset.Permissions.ShouldNotBeNull();
        dataset.Permissions.CanRead.ShouldBeTrue();
        dataset.Permissions.CanWrite.ShouldBeFalse();
        dataset.Permissions.CanDelete.ShouldBeFalse();
    }

    [Test]
    public async Task List_ExcludesPrivateDatasetsUserCannotRead()
    {
        // Arrange
        const string orgSlug = MagicStrings.PublicOrganizationSlug;

        await using var context = GetContextWithMultipleDatasets();
        _settingsOptions.Value = _settings;

        // Setup auth manager to allow org access
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), AccessType.Read))
            .Returns(Task.FromResult(true));

        // Setup permissions: the public dataset is readable, the other not (by slug: the order in which the database
        // returns the datasets of an organization is not a contract)
        _authManagerMock.Setup(o => o.GetDatasetPermissions(It.IsAny<Dataset>()))
            .ReturnsAsync((Dataset dataset) => new DatasetPermissionsDto
            {
                CanRead = dataset.Slug == "public-dataset", CanWrite = false, CanDelete = false
            });
        _authManagerMock.Setup(o => o.CanListDataset(It.IsAny<Dataset>()))
            .ReturnsAsync((Dataset dataset) => dataset.Slug == "public-dataset");

        var utils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbMock = new Mock<IDDB>();
        ddbMock.Setup(x => x.GetInfo()).Returns(new Entry
        {
            Properties = TestJson.Props(new Dictionary<string, object?>
            {
                {"public", true},
                {"name", "Test"}
            }),
            Size = 1000,
            ModifiedTime = DateTime.Now,
            Path = "."
        });

        _ddbFactoryMock.Setup(x => x.Get(It.IsAny<string>(), It.IsAny<Guid>()))
            .Returns(ddbMock.Object);

        var datasetsManager = CreateManager(context, utils);

        // Act
        var result = await datasetsManager.List(orgSlug);

        // Assert
        result.ShouldNotBeNull();
        var datasets = result.ToList();
        // Should only include the dataset the user can read
        datasets.Count.ShouldBe(1);
        datasets.First().Slug.ShouldBe("public-dataset");
    }

    [Test]
    public async Task List_ReturnsEmptyWhenNoReadableDatasets()
    {
        // Arrange
        const string orgSlug = MagicStrings.PublicOrganizationSlug;

        await using var context = GetTest1Context();
        _settingsOptions.Value = _settings;

        // Setup auth manager to allow org access but deny dataset read
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), AccessType.Read))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetDatasetPermissions(It.IsAny<Dataset>()))
            .Returns(Task.FromResult(new DatasetPermissionsDto
            {
                CanRead = false,
                CanWrite = false,
                CanDelete = false
            }));
        _authManagerMock.Setup(o => o.CanListDataset(It.IsAny<Dataset>())).ReturnsAsync(false);

        var utils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var datasetsManager = CreateManager(context, utils);

        // Act
        var result = await datasetsManager.List(orgSlug);

        // Assert
        result.ShouldNotBeNull();
        result.ShouldBeEmpty();

        // DDB should never be called for non-readable datasets
        _ddbFactoryMock.Verify(x => x.Get(It.IsAny<string>(), It.IsAny<Guid>()), Times.Never);
    }

    #region MoveToOrganization Tests

    [Test]
    public async Task MoveToOrganization_SourceSlugEmpty_ThrowsBadRequestException()
    {
        // Arrange
        await using var context = GetMoveTestContext();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act & Assert
        Task<IEnumerable<MoveDatasetResultDto>> Action() => datasetsManager.MoveToOrganization("", ["dataset-1"], "dest-org");
        await Should.ThrowAsync<BadRequestException>((Func<Task<IEnumerable<MoveDatasetResultDto>>>)Action);
    }

    [Test]
    public async Task MoveToOrganization_SourceSlugNull_ThrowsBadRequestException()
    {
        // Arrange
        await using var context = GetMoveTestContext();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act & Assert
        var action = () => datasetsManager.MoveToOrganization(null!, ["dataset-1"], "dest-org");
        await Should.ThrowAsync<BadRequestException>(action);
    }

    [Test]
    public async Task MoveToOrganization_DestSlugEmpty_ThrowsBadRequestException()
    {
        // Arrange
        await using var context = GetMoveTestContext();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act & Assert
        var action = () => datasetsManager.MoveToOrganization("source-org", ["dataset-1"], "");
        await Should.ThrowAsync<BadRequestException>(action);
    }

    [Test]
    public async Task MoveToOrganization_DatasetSlugsNull_ThrowsBadRequestException()
    {
        // Arrange
        await using var context = GetMoveTestContext();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act & Assert
        var action = () => datasetsManager.MoveToOrganization("source-org", null!, "dest-org");
        await Should.ThrowAsync<BadRequestException>(action);
    }

    [Test]
    public async Task MoveToOrganization_DatasetSlugsEmpty_ThrowsBadRequestException()
    {
        // Arrange
        await using var context = GetMoveTestContext();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act & Assert
        var action = () => datasetsManager.MoveToOrganization("source-org", [], "dest-org");
        await Should.ThrowAsync<BadRequestException>(action);
    }

    [Test]
    public async Task MoveToOrganization_SourceEqualsDestination_ThrowsBadRequestException()
    {
        // Arrange
        await using var context = GetMoveTestContext();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act & Assert
        var action = () => datasetsManager.MoveToOrganization("source-org", ["dataset-1"], "source-org");
        await Should.ThrowAsync<BadRequestException>(action);
    }

    [Test]
    public async Task MoveToOrganization_SingleDatasetNoConflict_MovesSuccessfully()
    {
        // Arrange
        await using var context = GetMoveTestContext();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        fileSystemMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(true);
        fileSystemMock.Setup(x => x.FolderCopy(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()));
        fileSystemMock.Setup(x => x.FolderDelete(It.IsAny<string>(), It.IsAny<bool>()));
        

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act
        var results = (await datasetsManager.MoveToOrganization("source-org", ["dataset-1"], "dest-org")).ToArray();

        // Assert
        results.Length.ShouldBe(1);
        results[0].Success.ShouldBeTrue();
        results[0].OriginalSlug.ShouldBe("dataset-1");
        results[0].NewSlug.ShouldBe("dataset-1");

        // Verify dataset was moved in database
        var movedDataset = await context.Datasets
            .Include(d => d.Organization)
            .FirstOrDefaultAsync(d => d.Slug == "dataset-1");
        movedDataset.ShouldNotBeNull();
        movedDataset.Organization.Slug.ShouldBe("dest-org");

        // Verify file system operations
        fileSystemMock.Verify(x => x.FolderCopy(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Once);
        fileSystemMock.Verify(x => x.FolderDelete(It.IsAny<string>(), It.IsAny<bool>()), Times.Once);
    }

    [Test]
    public async Task MoveToOrganization_MultipleDatasets_MovesAllSuccessfully()
    {
        // Arrange
        await using var context = GetMoveTestContext();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        fileSystemMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(true);
        fileSystemMock.Setup(x => x.FolderCopy(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()));
        fileSystemMock.Setup(x => x.FolderDelete(It.IsAny<string>(), It.IsAny<bool>()));
        

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act
        var results = (await datasetsManager.MoveToOrganization("source-org", ["dataset-1", "dataset-2"], "dest-org")).ToArray();

        // Assert
        results.Length.ShouldBe(2);
        results.ShouldAllBe(r => r.Success);

        // Verify both datasets were moved in database
        var movedDatasets = await context.Datasets
            .Include(d => d.Organization)
            .Where(d => d.Slug == "dataset-1" || d.Slug == "dataset-2")
            .ToListAsync();

        movedDatasets.ShouldAllBe(d => d.Organization.Slug == "dest-org");
    }

    [Test]
    public async Task MoveToOrganization_DatasetNotFound_ReturnsErrorInResult()
    {
        // Arrange
        await using var context = GetMoveTestContext();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act
        var results = (await datasetsManager.MoveToOrganization("source-org", ["non-existent-dataset"], "dest-org")).ToArray();

        // Assert
        results.Length.ShouldBe(1);
        results[0].Success.ShouldBeFalse();
        results[0].OriginalSlug.ShouldBe("non-existent-dataset");
        results[0].Error.ShouldNotBeNull().ShouldContain("not found");
    }

    [Test]
    public async Task MoveToOrganization_PartialSuccess_ReturnsCorrectResults()
    {
        // Arrange
        await using var context = GetMoveTestContext();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        fileSystemMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(true);
        fileSystemMock.Setup(x => x.FolderCopy(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()));
        fileSystemMock.Setup(x => x.FolderDelete(It.IsAny<string>(), It.IsAny<bool>()));
        

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act - Mix of existing and non-existing datasets
        var results = (await datasetsManager.MoveToOrganization("source-org",
            ["dataset-1", "non-existent", "dataset-2"], "dest-org")).ToArray();

        // Assert
        results.Length.ShouldBe(3);
        results.Count(r => r.Success).ShouldBe(2);
        results.Count(r => !r.Success).ShouldBe(1);
        results.First(r => !r.Success).OriginalSlug.ShouldBe("non-existent");
    }

    [Test]
    public async Task MoveToOrganization_ConflictWithHaltOnConflict_ReturnsError()
    {
        // Arrange
        await using var context = GetMoveTestContextWithConflict();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act
        var results = (await datasetsManager.MoveToOrganization("source-org",
            ["conflicting-dataset"], "dest-org", ConflictResolutionStrategy.HaltOnConflict)).ToArray();

        // Assert
        results.Length.ShouldBe(1);
        results[0].Success.ShouldBeFalse();
        results[0].Error.ShouldNotBeNull().ShouldContain("already exists");
    }

    [Test]
    public async Task MoveToOrganization_ConflictWithRename_RenamesDataset()
    {
        // Arrange
        await using var context = GetMoveTestContextWithConflict();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        fileSystemMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(true);
        fileSystemMock.Setup(x => x.FolderCopy(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()));
        fileSystemMock.Setup(x => x.FolderDelete(It.IsAny<string>(), It.IsAny<bool>()));
        

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act
        var results = (await datasetsManager.MoveToOrganization("source-org",
            ["conflicting-dataset"], "dest-org", ConflictResolutionStrategy.Rename)).ToArray();

        // Assert
        results.Length.ShouldBe(1);
        results[0].Success.ShouldBeTrue();
        results[0].OriginalSlug.ShouldBe("conflicting-dataset");
        results[0].NewSlug.ShouldBe("conflicting-dataset_1");

        // Verify dataset was renamed in database
        var renamedDataset = await context.Datasets
            .Include(d => d.Organization)
            .FirstOrDefaultAsync(d => d.Slug == "conflicting-dataset_1");
        renamedDataset.ShouldNotBeNull();
        renamedDataset.Organization.Slug.ShouldBe("dest-org");
    }

    [Test]
    public async Task MoveToOrganization_ConflictWithRename_IncrementsSuffixUntilUnique()
    {
        // Arrange
        await using var context = GetMoveTestContextWithMultipleConflicts();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        fileSystemMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(true);
        fileSystemMock.Setup(x => x.FolderCopy(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()));
        fileSystemMock.Setup(x => x.FolderDelete(It.IsAny<string>(), It.IsAny<bool>()));
        

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act
        var results = (await datasetsManager.MoveToOrganization("source-org",
            ["conflicting-dataset"], "dest-org", ConflictResolutionStrategy.Rename)).ToArray();

        // Assert
        results.Length.ShouldBe(1);
        results[0].Success.ShouldBeTrue();
        // Should be _3 since _1 and _2 already exist
        results[0].NewSlug.ShouldBe("conflicting-dataset_3");
    }

    [Test]
    public async Task MoveToOrganization_ConflictWithOverwrite_DeletesExistingAndMoves()
    {
        // Arrange
        await using var context = GetMoveTestContextWithConflict();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        fileSystemMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(true);
        fileSystemMock.Setup(x => x.FolderCopy(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()));
        fileSystemMock.Setup(x => x.FolderDelete(It.IsAny<string>(), It.IsAny<bool>()));
        

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act
        var results = (await datasetsManager.MoveToOrganization("source-org",
            ["conflicting-dataset"], "dest-org", ConflictResolutionStrategy.Overwrite)).ToArray();

        // Assert
        results.Length.ShouldBe(1);
        results[0].Success.ShouldBeTrue();
        results[0].OriginalSlug.ShouldBe("conflicting-dataset");
        results[0].NewSlug.ShouldBe("conflicting-dataset");

        // Verify the dataset in destination is now the one from source
        var datasets = await context.Datasets
            .Include(d => d.Organization)
            .Where(d => d.Slug == "conflicting-dataset")
            .ToListAsync();

        datasets.Count.ShouldBe(1);
        datasets[0].Organization.Slug.ShouldBe("dest-org");
    }

    [Test]
    public async Task MoveToOrganization_FilesNotExist_StillMovesDatabase()
    {
        // Arrange
        await using var context = GetMoveTestContext();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        fileSystemMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(false);
        

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act
        var results = (await datasetsManager.MoveToOrganization("source-org", ["dataset-1"], "dest-org")).ToArray();

        // Assert
        results.Length.ShouldBe(1);
        results[0].Success.ShouldBeTrue();

        // Verify file operations were not called
        fileSystemMock.Verify(x => x.FolderCopy(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        fileSystemMock.Verify(x => x.FolderDelete(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
    }

    [Test]
    public async Task MoveToOrganization_SourceOrganizationNotFound_ThrowsNotFoundException()
    {
        // Arrange
        await using var context = GetMoveTestContext();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act & Assert
        var action = () => datasetsManager.MoveToOrganization("non-existent-org", ["dataset-1"], "dest-org");
        await Should.ThrowAsync<NotFoundException>(action);
    }

    [Test]
    public async Task MoveToOrganization_DestinationOrganizationNotFound_ThrowsNotFoundException()
    {
        // Arrange
        await using var context = GetMoveTestContext();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act & Assert
        var action = () => datasetsManager.MoveToOrganization("source-org", ["dataset-1"], "non-existent-org");
        await Should.ThrowAsync<NotFoundException>(action);
    }

    [Test]
    public async Task MoveToOrganization_ClearsStacCache_AfterSuccessfulMove()
    {
        // Arrange
        await using var context = GetMoveTestContext();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        fileSystemMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(true);
        fileSystemMock.Setup(x => x.FolderCopy(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()));
        fileSystemMock.Setup(x => x.FolderDelete(It.IsAny<string>(), It.IsAny<bool>()));
        

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act
        await datasetsManager.MoveToOrganization("source-org", ["dataset-1", "dataset-2"], "dest-org");

        // Assert - Verify ClearCache was called for each moved dataset
        _listingsMock.Verify(x => x.ListingChangedAsync("source-org", It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Test]
    public async Task MoveToOrganization_BatchConflictHandling_HandlesMultipleConflictsCorrectly()
    {
        // Arrange
        await using var context = GetMoveTestContextWithMixedConflicts();
        var (utils, fileSystemMock) = SetupMoveTestDependencies(context);
        SetupAdminUser();

        fileSystemMock.Setup(x => x.FolderExists(It.IsAny<string>())).Returns(true);
        fileSystemMock.Setup(x => x.FolderCopy(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()));
        fileSystemMock.Setup(x => x.FolderDelete(It.IsAny<string>(), It.IsAny<bool>()));
        

        var datasetsManager = CreateManager(context, utils, fileSystemMock.Object);

        // Act - Move datasets, some will conflict, some won't
        var results = (await datasetsManager.MoveToOrganization("source-org",
            ["unique-dataset", "conflicting-dataset"], "dest-org", ConflictResolutionStrategy.Rename)).ToArray();

        // Assert
        results.Length.ShouldBe(2);

        var uniqueResult = results.First(r => r.OriginalSlug == "unique-dataset");
        uniqueResult.Success.ShouldBeTrue();
        uniqueResult.NewSlug.ShouldBe("unique-dataset"); // No rename needed

        var conflictResult = results.First(r => r.OriginalSlug == "conflicting-dataset");
        conflictResult.Success.ShouldBeTrue();
        conflictResult.NewSlug.ShouldBe("conflicting-dataset_1"); // Renamed due to conflict
    }

    #region MoveToOrganization Helper Methods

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
        _authManagerMock.Setup(x => x.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>())).ReturnsAsync(true);
    }

    private (WebPorts utils, Mock<IFileSystem> fileSystemMock) SetupMoveTestDependencies(RegistryContext context)
    {
        _settingsOptions.Value = _settings;
        var fileSystemMock = new Mock<IFileSystem>();
        var utils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));
        return (utils, fileSystemMock);
    }

    /// <summary>A private source and destination organization (owner "admin-id") with the given datasets.</summary>
    private static RegistryContext GetMoveTestContext(string[] sourceDatasets, string[] destDatasets)
    {
        return TestDb.CreateContext<RegistryContext>(context =>
        {
            var sourceOrg = Seed.Organization(context, "source-org", "Source Organization", ownerId: "admin-id",
                description: "Source organization for testing");
            foreach (var slug in sourceDatasets)
                Seed.Dataset(context, sourceOrg, slug);

            var destOrg = Seed.Organization(context, "dest-org", "Destination Organization", ownerId: "admin-id",
                description: "Destination organization for testing");
            foreach (var slug in destDatasets)
                Seed.Dataset(context, destOrg, slug);

            context.SaveChanges();
        });
    }

    private static RegistryContext GetMoveTestContext() =>
        GetMoveTestContext(["dataset-1", "dataset-2"], Array.Empty<string>());

    private static RegistryContext GetMoveTestContextWithConflict() =>
        GetMoveTestContext(["conflicting-dataset"], ["conflicting-dataset"]);

    private static RegistryContext GetMoveTestContextWithMultipleConflicts() =>
        GetMoveTestContext(["conflicting-dataset"], ["conflicting-dataset", "conflicting-dataset_1", "conflicting-dataset_2"]);

    private static RegistryContext GetMoveTestContextWithMixedConflicts() =>
        GetMoveTestContext(["unique-dataset", "conflicting-dataset"], ["conflicting-dataset"]);

    #endregion

    #endregion


    #region Test Data

    private readonly AppSettings _settings = TestSettings.Create(s => s.DatasetsPath = "./test-datasets");

    #endregion

    #region TestContexts

    private static RegistryContext GetTest1Context()
    {
        // Insert seed data into the database using one instance of the context
        return TestDb.CreateContext<RegistryContext>(context =>
        {
            Seed.PublicDefaultDataset(context);

            context.SaveChanges();
        });
    }

    private static RegistryContext GetContextWithMultipleDatasets()
    {
        return TestDb.CreateContext<RegistryContext>(context =>
        {
            var organization = Seed.PublicOrganization(context);

            // One public dataset and one private dataset
            Seed.Dataset(context, organization, "public-dataset");
            Seed.Dataset(context, organization, "private-dataset");
            context.SaveChanges();
        });
    }

    #endregion

    #region Saved map views and reports

    // The root meta of a dataset that has saved map views, as libddb writes it: single keys as { data }, lists as arrays
    private static Entry InfoWithViews() => new()
    {
        Properties = TestJson.Props(
            ("entries", 3),
            ("meta", TestJson.Parse("""
                {
                  "name": { "data": "Default" },
                  "tagline": { "data": "A tagline" },
                  "views": [ { "id": "a", "data": { "name": "View A" } }, { "id": "b", "data": { "name": "View B" } } ],
                  "reports": [ { "id": "r_k3x9q2m7", "data": { "name": "North pit" } } ]
                }
                """))),
        Size = 1000,
        ModifiedTime = DateTime.Now,
        Path = "."
    };

    private DatasetsManager ManagerOverInfoWithViews(RegistryContext context, bool canWrite = true)
    {
        _settingsOptions.Value = _settings;
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetDatasetPermissions(It.IsAny<Dataset>()))
            .Returns(Task.FromResult(new DatasetPermissionsDto { CanRead = true, CanWrite = canWrite, CanDelete = false }));

        var utils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbMock = new Mock<IDDB>();
        ddbMock.Setup(x => x.Meta).Returns(new Mock<Registry.Ports.DroneDB.IMetaManager>().Object);
        ddbMock.Setup(x => x.FindSummaries(It.IsAny<EntryQuery>())).Returns([]);
        ddbMock.Setup(x => x.GetInfo()).Returns(InfoWithViews);
        _ddbFactoryMock.Setup(x => x.Get(It.IsAny<string>(), It.IsAny<Guid>())).Returns(ddbMock.Object);

        return CreateManager(context, utils);
    }

    private static void ShouldKeepTheMetaWithoutViews(Dictionary<string, JsonElement>? properties)
    {
        var meta = properties.ShouldNotBeNull()["meta"];
        meta.TryGetProperty("views", out _).ShouldBeFalse();
        meta.TryGetProperty("reports", out _).ShouldBeFalse();
        meta.GetProperty("name").GetProperty("data").GetString().ShouldBe("Default");
        meta.GetProperty("tagline").GetProperty("data").GetString().ShouldBe("A tagline");
        properties["entries"].GetInt32().ShouldBe(3);
    }

    [Test]
    public async Task GetEntry_LeavesTheSavedViewsAndReportsOutOfTheMeta()
    {
        await using var context = GetTest1Context();
        var manager = ManagerOverInfoWithViews(context);

        var entry = (await manager.GetEntry(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug)).Single();

        ShouldKeepTheMetaWithoutViews(entry.Properties);
        entry.Properties!.ShouldContainKey("permissions");
    }

    [Test]
    public async Task Get_LeavesTheSavedViewsAndReportsOutOfTheMeta()
    {
        await using var context = GetTest1Context();
        var manager = ManagerOverInfoWithViews(context);

        var dataset = await manager.Get(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug);

        ShouldKeepTheMetaWithoutViews(dataset.Properties);
    }

    [Test]
    public async Task List_LeavesTheSavedViewsAndReportsOutOfTheMeta()
    {
        await using var context = GetTest1Context();
        var manager = ManagerOverInfoWithViews(context);

        var listed = (await manager.List(MagicStrings.PublicOrganizationSlug)).Single();

        ShouldKeepTheMetaWithoutViews(listed.Properties);
    }

    [Test]
    public async Task AddNew_LeavesTheSavedViewsAndReportsOutOfTheMeta()
    {
        await using var context = GetTest1Context();
        var manager = ManagerOverInfoWithViews(context);

        var created = await manager.AddNew(MagicStrings.PublicOrganizationSlug, new DatasetNewDto { Slug = "with-views" });

        ShouldKeepTheMetaWithoutViews(created.Properties);
    }

    #endregion
}
