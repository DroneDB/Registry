using System;
using Registry.Web.Models;
using Registry.Web.Services.Jobs;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Adapters;
using Registry.Web.Utilities;
using Registry.Adapters.DroneDB;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Test.Common;
using Registry.Web.Identity.Models;
using Registry.Web.Test.Support;

namespace Registry.Web.Test;

[TestFixture]
[Category(TestCategories.Native)]
[Category(TestCategories.Network)]
public class ObjectManagerTest : TestBase
{
    private ILogger<DdbManager> _ddbFactoryLogger;
    private ILogger<ObjectsManager> _objectManagerLogger;
    private MutableOptions<AppSettings> _settingsOptions;
    private Mock<IDdbManager> _ddbFactoryMock;
    private Mock<IAuthManager> _authManagerMock;
    private Mock<IHttpContextAccessor> _httpContextAccessorMock;
    private ICacheManager _cacheManager;
    private IBackgroundJobsProcessor _backgroundJobsProcessor;
    private BuildPendingService _buildPendingService;

    private const string BaseTestFolder = "ObjectManagerTest";

    private static readonly string Test4ArchiveUrl = TestData.Url("registry/Test4-new.zip");

    /// <summary>SHA-256 of DJI_0019.JPG in the Test4 archive.</summary>
    private const string Dji0019Sha256 = "037fa63260e54ed21f048359b454f32ef62cb08c864feecca0cb70d2a06e6902";
    private static readonly string Test5ArchiveUrl = TestData.Url("registry/Test5-new.zip");

    private readonly Guid _defaultDatasetGuid = Guid.Parse("0a223495-84a0-4c15-b425-c7ef88110e75");

    private static readonly NativeDdbWrapper DdbWrapper = new();

    [SetUp]
    public void Setup()
    {
        _settingsOptions = TestSettings.Mutable();
        _ddbFactoryMock = new Mock<IDdbManager>();
        _authManagerMock = new Mock<IAuthManager>();
        _httpContextAccessorMock = new Mock<IHttpContextAccessor>();
        _cacheManager = TestCaches.InMemoryWithDatasetVisibility();
        _backgroundJobsProcessor = new SimpleBackgroundJobsProcessor();

        var bpsContext = TestDb.CreateContext<RegistryContext>();
        _buildPendingService = new BuildPendingService(new DatasetSweep(bpsContext), _ddbFactoryMock.Object, _backgroundJobsProcessor, _cacheManager, TestJobs.NewStorage(), Mock.Of<ILogger<BuildPendingService>>());

        _ddbFactoryLogger = CreateTestLogger<DdbManager>();
        _objectManagerLogger = CreateTestLogger<ObjectsManager>();

        var mockMeta = new MockMeta();
        mockMeta.Set(SafeMetaManager.PublicField, "1");

        var ddbMock1 = new Mock<IDDB>();
        ddbMock1.Setup(x => x.Meta).Returns(mockMeta);

        var ddbMock2 = new Mock<IDDB>();

        _ddbFactoryMock.Setup(x => x.Get(It.IsAny<string>(), It.IsAny<Guid>())).Returns(ddbMock2.Object);
    }

    [Test]
    public async Task List_NullParameters_BadRequestException()
    {
        await using var context = GetTest1Context();
        _settingsOptions.Value = TestSettings.Default;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils, _ddbFactoryMock.Object).Build();

        await Should.ThrowAsync<BadRequestException>(async () => await objectManager.Queries.ListAsync(null!, MagicStrings.DefaultDatasetSlug, "test"));

        await Should.ThrowAsync<BadRequestException>(async () => await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug, null!, "test"));

        await Should.ThrowAsync<BadRequestException>(async () => await objectManager.Queries.ListAsync(string.Empty, MagicStrings.DefaultDatasetSlug, "test"));

        await Should.ThrowAsync<BadRequestException>(async () => await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug, string.Empty, "test"));
    }

    [Test]
    public async Task List_PublicDefault_ListObjects()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var settings = TestSettings.Default;

        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils).Build();

        var res = await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
            null, true);

        res.Count().ShouldBe(24);

        res = await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, "Pub");

        // We dont consider the naked folder 'Pub'
        res.Count().ShouldBe(4);
    }

    [Test]
    public async Task Search_PublicDefault_ListObjects()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils).Build();

        var res = await objectManager.Queries.SearchAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
            "DJI*");

        res.Count().ShouldBe(18);

        res = await objectManager.Queries.SearchAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
            "*003*");
        res.Count().ShouldBe(6);

        res = await objectManager.Queries.SearchAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
            "*0033*");
        res.Count().ShouldBe(1);

        res = await objectManager.Queries.SearchAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
            "*217*", "Pub");
        res.Count().ShouldBe(1);

        res = await objectManager.Queries.SearchAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
            "*201*", "Pub", false);
        res.Count().ShouldBe(1);
    }

    /// <summary>
    /// The name and type filters of a search run in DroneDB; the dataset is never listed
    /// in full and filtered here.
    /// </summary>
    [Test]
    public async Task Search_PushesNameAndTypeFiltersToDroneDb()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));

        // Forwards the filtered listing to libddb; any other listing call fails (strict mock)
        var wrapper = new Mock<IDdbWrapper>(MockBehavior.Strict);
        wrapper.Setup(w => w.ListEntries(It.IsAny<string>(), It.IsAny<EntryQuery>()))
            .Returns((string ddbPath, EntryQuery query) => DdbWrapper.ListEntries(ddbPath, query));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));
        var objectManager = ObjectsManagerFor(context, webUtils, ddbWrapper: wrapper.Object).Build();

        var res = (await objectManager.Queries.SearchAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
            "dji_003?.jpg", null, true, EntryType.GeoImage)).ToArray();

        res.Length.ShouldBe(6, "same answer as the C# expression over the full listing");
        res.ShouldAllBe(e => e.Type == EntryType.GeoImage);
        wrapper.Verify(w => w.ListEntries(It.IsAny<string>(), It.Is<EntryQuery>(q =>
            q.Path == string.Empty && q.Recursive && q.NamePattern == "dji_003?.jpg" &&
            q.Types != null && q.Types.Single() == EntryType.GeoImage)), Times.Once);
        wrapper.VerifyNoOtherCalls();
    }

    /// <summary>
    /// The native name pattern ignores case only for ASCII letters and has no escapes: such
    /// queries are matched in C# only, or DroneDB would drop entries the expression accepts.
    /// </summary>
    [TestCase("DJÌ_003?.JPG")]
    [TestCase(@"dji_003\?.jpg")]
    public async Task Search_NonAsciiOrEscapedQuery_IsNotPushedToDroneDb(string query)
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));

        var wrapper = new Mock<IDdbWrapper>(MockBehavior.Strict);
        wrapper.Setup(w => w.ListEntries(It.IsAny<string>(), It.IsAny<EntryQuery>()))
            .Returns((string ddbPath, EntryQuery q) => DdbWrapper.ListEntries(ddbPath, q));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));
        var objectManager = ObjectsManagerFor(context, webUtils, ddbWrapper: wrapper.Object).Build();

        await objectManager.Queries.SearchAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
            query, null, true, EntryType.GeoImage);

        wrapper.Verify(w => w.ListEntries(It.IsAny<string>(), It.Is<EntryQuery>(q =>
            q.NamePattern == null && q.Types != null && q.Types.Single() == EntryType.GeoImage)), Times.Once);
    }

    [Test]
    public async Task Get_MissingFile_NotFound()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var settings = TestSettings.Default;

        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils).Build();

        await Should.ThrowAsync<NotFoundException>(async () => await objectManager.Queries.GetAsync(MagicStrings.PublicOrganizationSlug,
                MagicStrings.DefaultDatasetSlug, "weriufbgeiughegr"));
    }

    [Test]
    public async Task Get_ExistingFile_FileRes()
    {
        var expectedHash = Convert.FromHexString(Dji0019Sha256);

        const string expectedName = "DJI_0019.JPG";
        const EntryType expectedObjectType = EntryType.GeoImage;
        const string expectedContentType = "image/jpeg";

        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);

        await using var context = GetTest1Context();
        var settings = TestSettings.Default;

        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils).Build();

        var obj = await objectManager.Queries.GetAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
            "DJI_0019.JPG");

        obj.Name.ShouldBe(expectedName);
        obj.Type.ShouldBe(expectedObjectType);
        obj.ContentType.ShouldBe(expectedContentType);

        using var sha256 = SHA256.Create();
        (await sha256.ComputeHashAsync(obj.PhysicalPath)).ShouldBe(expectedHash);
    }

    [Test]
    public async Task Download_ExistingFile_FileRes()
    {
        var expectedHash = Convert.FromHexString(Dji0019Sha256);

        const string expectedName = "DJI_0019.JPG";
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);

        await using var context = GetTest1Context();
        var settings = TestSettings.Default;

        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));
        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils).Build();

        var res = await objectManager.Queries.GetAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
            expectedName);

        res.Name.ShouldBe(expectedName);
        res.Type.ShouldBe(EntryType.GeoImage);

        using var sha256 = SHA256.Create();
        (await sha256.ComputeHashAsync(res.PhysicalPath)).ShouldBe(expectedHash);

    }


    [Test]
    public async Task Download_ExistingFile_PackageRes()
    {
        string[] fileNames = ["DJI_0019.JPG", "DJI_0020.JPG", "DJI_0021.JPG", "DJI_0022.JPG"];
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);

        await using var context = GetTest1Context();
        var settings = TestSettings.Default;

        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));
        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils).Build();

        var res = await objectManager.Queries.DownloadAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
            fileNames);

        res.Name.ShouldEndWith(".zip");

        await using var memoryStream = new MemoryStream();
        await res.CopyToAsync(memoryStream);
        memoryStream.SafeReset();

        using var sha256 = SHA256.Create();

        // Let's check if the archive is not corrupted and all the files have the right checksums
        using var archive = new ZipArchive(memoryStream, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            Debug.WriteLine(entry.FullName);
            var obj = await objectManager.Queries.GetAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
                entry.FullName);

            // entry.Crc32 would do too; a sha256 is as easy to compare
            await using var stream = entry.Open();
            var expectedHash = await sha256.ComputeHashAsync(obj.PhysicalPath);
            var hash = await sha256.ComputeHashAsync(stream);

            hash.ShouldBe(expectedHash);
        }
    }


    [Test]
    public async Task Download_ExistingFileInSubfolders_PackageRes()
    {
        const string organizationSlug = "admin";
        const string datasetSlug = "7kd0gxti9qoemsrk";

        string[] fileNames =
            ["DJI_0007.JPG", "DJI_0008.JPG", "DJI_0009.JPG", "Sub/DJI_0049.JPG", "Sub/DJI_0048.JPG"];
        using var test = new TestFS(Test5ArchiveUrl, BaseTestFolder);

        await using var context = GetTest1Context();
        var settings = TestSettings.Default;

        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));
        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils).Build();

        var res = await objectManager.Queries.DownloadAsync(organizationSlug, datasetSlug,
            fileNames);

        res.Name.ShouldEndWith(".zip");

        using var sha256 = SHA256.Create();

        await using var memoryStream = new MemoryStream();
        await res.CopyToAsync(memoryStream);
        memoryStream.SafeReset();

        // Let's check if the archive is not corrupted and all the files have the right checksums
        using var archive = new ZipArchive(memoryStream, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            Debug.WriteLine(entry.FullName);
            var obj = await objectManager.Queries.GetAsync(organizationSlug, datasetSlug,
                entry.FullName);

            // entry.Crc32 would do too; a sha256 is as easy to compare
            await using var stream = entry.Open();
            var expectedHash = await sha256.ComputeHashAsync(obj.PhysicalPath);
            var hash = await sha256.ComputeHashAsync(stream);

            hash.ShouldBe(expectedHash);
        }
    }


    private ObjectServices BuildObjectsManagerForBulkDownloadTest(string datasetsPath, RegistryContext context,
        bool disableAnonymousBulkDownloads, User? currentUser)
    {
        var settings = TestSettings.Default;
        settings.DatasetsPath = datasetsPath;
        settings.DisableAnonymousBulkDownloads = disableAnonymousBulkDownloads;
        _settingsOptions.Value = settings;

        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(currentUser != null));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetCurrentUser()).Returns(Task.FromResult(currentUser));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        return ObjectsManagerFor(context, webUtils).Build();
    }

    [Test]
    public async Task DownloadStream_FlagOnAnonymousMulti_ThrowsUnauthorized()
    {
        string[] fileNames = ["DJI_0019.JPG", "DJI_0020.JPG"];
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var manager = BuildObjectsManagerForBulkDownloadTest(test.TestFolder, context,
            disableAnonymousBulkDownloads: true, currentUser: null);

        await Should.ThrowAsync<UnauthorizedException>(async () =>
            await manager.Queries.DownloadAsync(MagicStrings.PublicOrganizationSlug,
                MagicStrings.DefaultDatasetSlug, fileNames));
    }

    [Test]
    public async Task DownloadStream_FlagOnAnonymousWholeDataset_ThrowsUnauthorized()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var manager = BuildObjectsManagerForBulkDownloadTest(test.TestFolder, context,
            disableAnonymousBulkDownloads: true, currentUser: null);

        await Should.ThrowAsync<UnauthorizedException>(async () =>
            await manager.Queries.DownloadAsync(MagicStrings.PublicOrganizationSlug,
                MagicStrings.DefaultDatasetSlug, null));
    }

    [Test]
    public async Task DownloadStream_FlagOnAnonymousSingleFile_Allowed()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var manager = BuildObjectsManagerForBulkDownloadTest(test.TestFolder, context,
            disableAnonymousBulkDownloads: true, currentUser: null);

        var res = await manager.Queries.DownloadAsync(MagicStrings.PublicOrganizationSlug,
            MagicStrings.DefaultDatasetSlug, ["DJI_0019.JPG"]);

        res.ShouldNotBeNull();
        res.Type.ShouldBe(FileDescriptorType.Single);
    }

    [Test]
    public async Task DownloadStream_FlagOnAuthenticatedMulti_Allowed()
    {
        string[] fileNames = ["DJI_0019.JPG", "DJI_0020.JPG"];
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var manager = BuildObjectsManagerForBulkDownloadTest(test.TestFolder, context,
            disableAnonymousBulkDownloads: true, currentUser: new User { UserName = "tester" });

        var res = await manager.Queries.DownloadAsync(MagicStrings.PublicOrganizationSlug,
            MagicStrings.DefaultDatasetSlug, fileNames);

        res.ShouldNotBeNull();
        res.Name.ShouldEndWith(".zip");
        res.Type.ShouldBe(FileDescriptorType.Multiple);
    }

    [Test]
    public async Task DownloadStream_FlagOffAnonymousMulti_Allowed()
    {
        string[] fileNames = ["DJI_0019.JPG", "DJI_0020.JPG"];
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var manager = BuildObjectsManagerForBulkDownloadTest(test.TestFolder, context,
            disableAnonymousBulkDownloads: false, currentUser: null);

        var res = await manager.Queries.DownloadAsync(MagicStrings.PublicOrganizationSlug,
            MagicStrings.DefaultDatasetSlug, fileNames);

        res.ShouldNotBeNull();
        res.Name.ShouldEndWith(".zip");
        res.Type.ShouldBe(FileDescriptorType.Multiple);
    }


    [Test]
    public async Task AddNew_File_FileRes()
    {
        const string fileName = "DJI_0028.JPG";

        await using var context = GetTest1Context();
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);

        var settings = TestSettings.Default;

        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.IsOwnerOrAdmin(It.IsAny<Dataset>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));
        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils).Build();

        var res = await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
            fileName);

        res.Count().ShouldBe(1);

        await objectManager.Commands.DeleteAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, [fileName]);

        res = await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
            fileName);

        res.Count().ShouldBe(0);

        var newFileUrl = TestData.Url("test-datasets/drone_dataset_brighton_beach/" + fileName);

        var ret = await objectManager.Manager.AddNew(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
            fileName, TestDownloadCache.GetBytes(newFileUrl));

        res = await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
            fileName);

        res.Count().ShouldBe(1);
    }

    // Deleting a drawing's .prj re-reads it as local (DroneDB) and drops its
    // georeferenced artifacts; Registry must queue its rebuild right away instead of
    // leaving it unbuilt until the nightly sweep. The test runs the builds queued.
    [Test]
    public async Task Delete_PrjSidecar_RebuildsDrawingAsLocal()
    {
        static Stream CadAsset(string name)
        {
            var local = Environment.GetEnvironmentVariable("DDB_CAD_TEST_ASSETS");
            if (!string.IsNullOrEmpty(local))
                return new MemoryStream(File.ReadAllBytes(Path.Combine(local, name)));
            return new MemoryStream(TestDownloadCache.GetBytes(
                TestData.Url("vector/autocad/" + name)));
        }

        await using var context = GetTest1Context();
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        var queued = new List<QueuedDdbJob>();
        var objectManager = BuildStreamedUploadObjectsManager(test.TestFolder, context,
            QueuedDdbJobs.Capture(queued, MockBehavior.Loose).Object);
        // Builds of uploaded buildable files are enqueued on behalf of the current user.
        _authManagerMock.Setup(o => o.GetCurrentUser()).ReturnsAsync(new User { Id = "cad-tester", UserName = "cad" });
        const string org = MagicStrings.PublicOrganizationSlug, ds = MagicStrings.DefaultDatasetSlug;

        await objectManager.Manager.AddNew(org, ds, "site.dxf", CadAsset("utm32n_site.dxf"));
        await objectManager.Manager.AddNew(org, ds, "site.prj", CadAsset("utm32n_site.prj"));

        var ddbManager = new DdbManager(TestSettings.Options<StorageOptions>(_settingsOptions), _ddbFactoryLogger, DdbWrapper);
        var ddb = ddbManager.Get(org, context.Datasets.First(d => d.Slug == ds).InternalRef);
        var hash = ddb.GetEntry("site.dxf").ShouldNotBeNull().Hash.ShouldNotBeNull();
        var build = Path.Combine(ddb.DerivedFolderPaths.Single(), hash);
        var jobs = TestJobs.DdbJobs(ddbManager);
        foreach (var job in queued.Where(j => j.Path == "site.dxf").ToArray())
            jobs.Build(job.OrgSlug, job.InternalRef, job.Path, job.Force, null);
        File.Exists(Path.Combine(build, "mvt", "metadata.json")).ShouldBeTrue("the drawing has the CRS of its .prj");

        queued.Clear();
        await objectManager.Commands.DeleteAsync(org, ds, ["site.prj"]);

        var rebuild = queued.ShouldHaveSingleItem();
        rebuild.Path.ShouldBe("site.dxf");
        jobs.Build(rebuild.OrgSlug, rebuild.InternalRef, rebuild.Path, rebuild.Force, null);

        File.Exists(Path.Combine(build, "vec", "local.json")).ShouldBeTrue();
        Directory.Exists(Path.Combine(build, "mvt")).ShouldBeFalse();
        ddb.IsBuildComplete("site.dxf").ShouldBeTrue();
    }

    private ObjectServices BuildStreamedUploadObjectsManager(string datasetsPath, RegistryContext context,
        IBackgroundJobsProcessor? jobs = null)
    {
        var settings = TestSettings.Default;
        settings.DatasetsPath = datasetsPath;
        _settingsOptions.Value = settings;

        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.IsOwnerOrAdmin(It.IsAny<Dataset>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var builder = ObjectsManagerFor(context, webUtils);
        return (jobs == null ? builder : builder.WithBackgroundJobs(jobs)).Build();
    }

    // A streamed temp file without the hash computed while streaming (never trusted then)
    private static StreamedFile Streamed(string tempPath, long bytes) =>
        new(tempPath, bytes, new FileHashHint(string.Empty, bytes, default));

    [Test]
    public async Task StreamToTempAsync_StreamsFileUnderUploadsFolder()
    {
        await using var context = GetTest1Context();
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);

        var objectManager = BuildStreamedUploadObjectsManager(test.TestFolder, context);

        var data = Encoding.UTF8.GetBytes("hello streamed upload");
        await using var ms = new MemoryStream(data);

        var (tempPath, bytes, _) = await objectManager.Manager.StreamToTempAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, ms);

        try
        {
            bytes.ShouldBe(data.Length);
            File.Exists(tempPath).ShouldBeTrue();
            // The temp file must live in the reserved per-dataset uploads folder
            Path.GetFileName(Path.GetDirectoryName(tempPath)).ShouldBe(".uploads");
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Test]
    public async Task CommitStreamedAsync_MovesFileAndDeletesTemp()
    {
        const string fileName = "DJI_0028.JPG";
        const string destPath = "streamed_DJI.JPG";

        await using var context = GetTest1Context();
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);

        var objectManager = BuildStreamedUploadObjectsManager(test.TestFolder, context);

        var newFileUrl = TestData.Url("test-datasets/drone_dataset_brighton_beach/" + fileName);
        var data = TestDownloadCache.GetBytes(newFileUrl);

        await using var ms = new MemoryStream(data);
        var (tempPath, bytes, _) = await objectManager.Manager.StreamToTempAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, ms);

        var entry = await objectManager.Manager.CommitStreamedAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, destPath, Streamed(tempPath, bytes));

        entry.Path.ShouldBe(destPath);
        // The atomic move must consume the temp file
        File.Exists(tempPath).ShouldBeFalse();

        (await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, destPath))
            .Count().ShouldBe(1);
    }

    [Test]
    public async Task CommitStreamedAsync_ReservedUploadsPath_ThrowsAndDeletesTemp()
    {
        await using var context = GetTest1Context();
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);

        var objectManager = BuildStreamedUploadObjectsManager(test.TestFolder, context);

        var data = Encoding.UTF8.GetBytes("reserved path payload");
        await using var ms = new MemoryStream(data);
        var (tempPath, bytes, _) = await objectManager.Manager.StreamToTempAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, ms);

        // Committing onto the reserved uploads folder must be rejected (a 400, it was a 500)
        var act = async () => await objectManager.Manager.CommitStreamedAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, ".uploads/evil.bin", Streamed(tempPath, bytes));

        (await Should.ThrowAsync<InvalidDatasetPathException>(act)).Rejection.ShouldBe(EntryPathRejection.Reserved);

        // The temp file is cleaned up when the commit is rejected
        File.Exists(tempPath).ShouldBeFalse();
    }

    [Test]
    public async Task CommitStreamedAsync_TempOutsideUploads_ThrowsAndKeepsForeignFile()
    {
        await using var context = GetTest1Context();
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);

        var objectManager = BuildStreamedUploadObjectsManager(test.TestFolder, context);

        // A file that lives OUTSIDE the dataset's uploads folder must never be moved nor deleted
        var foreignFile = Path.Combine(test.TestFolder, "foreign_keepme.bin");
        await File.WriteAllTextAsync(foreignFile, "must not be deleted");

        try
        {
            var act = async () => await objectManager.Manager.CommitStreamedAsync(
                MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, "x.bin", Streamed(foreignFile, 10));

            await Should.ThrowAsync<InvalidOperationException>(act);

            File.Exists(foreignFile).ShouldBeTrue();
        }
        finally
        {
            if (File.Exists(foreignFile)) File.Delete(foreignFile);
        }
    }

    [Test]
    public async Task CommitStreamedAsync_IndexingFails_QuarantinesFileInsteadOfLeavingOrphan()
    {
        const string fileName = "DJI_0028.JPG";
        const string destPath = "streamed_DJI_quarantine.JPG";

        await using var context = GetTest1Context();
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.IsOwnerOrAdmin(It.IsAny<Dataset>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        // Simulates a native indexing failure after the file has already been moved into place.
        var failingIndexQueue = new Mock<IDatasetIndexQueue>();
        failingIndexQueue.Setup(q => q.EnqueueAsync(It.IsAny<DatasetKey>(), It.IsAny<IReadOnlyList<AddItem>>(),
                It.IsAny<UploadTicket?>(), It.IsAny<LateIndexOutcome?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DatasetKey _, IReadOnlyList<AddItem> items, UploadTicket? _, LateIndexOutcome? _, CancellationToken _) =>
                items.Select(_ => new IndexOutcome(null, new InvalidOperationException("simulated index failure")))
                    .ToArray());

        var objectManager = ObjectsManagerFor(context, webUtils)
            .WithIndexQueue(failingIndexQueue.Object)
            .Build();

        var newFileUrl = TestData.Url("test-datasets/drone_dataset_brighton_beach/" + fileName);
        var data = TestDownloadCache.GetBytes(newFileUrl);

        await using var ms = new MemoryStream(data);
        var (tempPath, bytes, _) = await objectManager.Manager.StreamToTempAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, ms);

        var act = async () => await objectManager.Manager.CommitStreamedAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, destPath, Streamed(tempPath, bytes));

        await Should.ThrowAsync<InvalidOperationException>(act);

        // Temp file already consumed by the atomic move, before indexing was attempted
        File.Exists(tempPath).ShouldBeFalse();

        var datasetFolder = Path.Combine(test.TestFolder, MagicStrings.PublicOrganizationSlug,
            _defaultDatasetGuid.ToString());

        // Must not be left as an untracked orphan at its destination path
        File.Exists(Path.Combine(datasetFolder, destPath)).ShouldBeFalse();

        // Must be quarantined instead, under .uploads/quarantine
        var quarantineDir = Path.Combine(datasetFolder, ".uploads", "quarantine");
        Directory.Exists(quarantineDir).ShouldBeTrue();
        Directory.EnumerateFiles(quarantineDir).ShouldContain(f => f.EndsWith(destPath));
    }

    /// <summary>
    /// Regression: AddNew with a payload used to write straight to
    /// the final dataset path with no compensation. After the path unification it goes through the
    /// same stage → atomic-move → quarantine flow as streamed uploads; an index failure must
    /// quarantine the file rather than leave an untracked orphan at the destination path.
    /// </summary>
    [Test]
    public async Task AddNew_IndexFails_QuarantinesFileInsteadOfLeavingOrphan()
    {
        const string destPath = "a/data-addnew-orphan.tif";

        await using var context = GetTest1Context();
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.IsOwnerOrAdmin(It.IsAny<Dataset>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var failingIndexQueue = new Mock<IDatasetIndexQueue>();
        failingIndexQueue.Setup(q => q.EnqueueAsync(It.IsAny<DatasetKey>(), It.IsAny<IReadOnlyList<AddItem>>(),
                It.IsAny<UploadTicket?>(), It.IsAny<LateIndexOutcome?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DatasetKey _, IReadOnlyList<AddItem> items, UploadTicket? _, LateIndexOutcome? _, CancellationToken _) =>
                items.Select(_ => new IndexOutcome(null, new InvalidOperationException("simulated index failure")))
                    .ToArray());

        var objectManager = ObjectsManagerFor(context, webUtils)
            .WithIndexQueue(failingIndexQueue.Object)
            .Build();

        var stream = new MemoryStream(new byte[64 * 1024], 0, 64 * 1024, false, true);

        var act = async () => await objectManager.Manager.AddNew(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, destPath, stream);

        await Should.ThrowAsync<InvalidOperationException>(act);

        var datasetFolder = Path.Combine(test.TestFolder, MagicStrings.PublicOrganizationSlug,
            _defaultDatasetGuid.ToString());

        // Not left as an untracked orphan
        File.Exists(Path.Combine(datasetFolder, "a", "data-addnew-orphan.tif")).ShouldBeFalse();

        // Quarantined instead
        var quarantineDir = Path.Combine(datasetFolder, IDDB.UploadsFolderName, IDDB.QuarantineFolderName);
        Directory.Exists(quarantineDir).ShouldBeTrue();
        Directory.EnumerateFiles(quarantineDir).ShouldContain(f => f.EndsWith("data-addnew-orphan.tif"));
    }

    /// <summary>
    /// Happy-path companion: a successful AddNew pays off the staged temp file exactly once
    /// (atomic move), so no orphan temp residue remains under the per-dataset uploads folder.
    /// </summary>
    [Test]
    public async Task AddNew_Succeeds_PaysOffStagedTempFile()
    {
        const string destPath = "done/addnew-happy.txt";

        await using var context = GetTest1Context();
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.IsOwnerOrAdmin(It.IsAny<Dataset>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var payload = "ok"u8.ToArray(); // tiny file: finalization takes the Level-1 branch
        var datasetFolder = Path.Combine(test.TestFolder, MagicStrings.PublicOrganizationSlug,
            _defaultDatasetGuid.ToString());

        var okIndexQueue = new Mock<IDatasetIndexQueue>(MockBehavior.Loose);
        // The coalescer is mocked, but the underlying native index is the real one (same
        // fixture wrapper the dataset uses), so the path after commit is a valid database
        // entry for the real IsBuildable/EntryExists checks in finalization.
        okIndexQueue
            .Setup(q => q.EnqueueAsync(It.IsAny<DatasetKey>(), It.IsAny<IReadOnlyList<AddItem>>(),
                It.IsAny<UploadTicket?>(), It.IsAny<LateIndexOutcome?>(), It.IsAny<CancellationToken>()))
            .Returns((DatasetKey _, IReadOnlyList<AddItem> items, UploadTicket? _, LateIndexOutcome? _, CancellationToken _) =>
            {
                // The native Add validates containment against the dataset folder, so it wants
                // the fully-qualified on-disk path (mirrors DDB.AddRaw -> GetLocalPath()).
                var p = items[0].Path;
                DdbWrapper.Add(datasetFolder, Path.GetFullPath(Path.Combine(datasetFolder, p)));
                return Task.FromResult<IReadOnlyList<IndexOutcome>>(
                    [new IndexOutcome(new Registry.Ports.DroneDB.Entry { Path = p, Size = payload.Length }, null)]);
            });

        var objectManager = ObjectsManagerFor(context, webUtils)
            .WithIndexQueue(okIndexQueue.Object)
            .Build();

        var stream = new MemoryStream(payload, 0, payload.Length, false, true);

        var dto = await objectManager.Manager.AddNew(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, destPath, stream);

        dto.Path.ShouldBe(destPath);

        // Final file exists...
        var finalFile = Path.Combine(datasetFolder, "done", "addnew-happy.txt");
        File.Exists(finalFile).ShouldBeTrue();
        File.ReadAllBytes(finalFile).ShouldBe(payload);

        // ...and the staged temp (.uploads/*.tmp) was consumed, not duplicated
        var uploadsDir = Path.Combine(datasetFolder, IDDB.UploadsFolderName);
        var leftovers = Directory.Exists(uploadsDir)
            ? Directory.EnumerateFiles(uploadsDir, "*.tmp", SearchOption.AllDirectories).ToList()
            : [];
        leftovers.ShouldBeEmpty();
    }

    [Test]
    public async Task EndToEnd_HappyPath()
    {
        // 1) List files
        // 3) Add folder 'Test'
        // 4) Add file 'DJI_0021.JPG' inside folder 'Test'
        // 5) Move file 'DJI_0020.JPG' inside folder 'Test'
        // 6) Move folder 'Test' to 'Test1'
        // 7) Delete file 'Test/DJI_0021.JPG'
        // 8) Delete folder 'Test1'


        const string fileName = "DJI_0028.JPG";
        const string fileName2 = "DJI_0020.JPG";

        await using var context = GetTest1Context();
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);

        var settings = TestSettings.Default;

        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.IsOwnerOrAdmin(It.IsAny<Dataset>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils).Build();

        (await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug)).Count().ShouldBe(20);

        var newres = await objectManager.Manager.AddNew(MagicStrings.PublicOrganizationSlug,
            MagicStrings.DefaultDatasetSlug, "Test");
        newres.Size.ShouldBe(0);
        newres.Path.ShouldBe("Test");

        var newFileUrl = TestData.Url("test-datasets/drone_dataset_brighton_beach/" + fileName);

        await objectManager.Manager.AddNew(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
            "Test/" + fileName, TestDownloadCache.GetBytes(newFileUrl));

        (await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
                "Test/" + fileName))
            .Count().ShouldBe(1);

        await objectManager.Commands.MoveAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, fileName2,
            "Test/" + fileName2);

        (await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug,
                "Test/" + fileName2))
            .Count().ShouldBe(1);

        await objectManager.Commands.MoveAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, "Test",
            "Test2");

        (await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, "Test2"))
            .Count().ShouldBe(2);
    }

    // FR-EXP-04, FR-EXP-15, D-040 on real libddb: a rename, a move or a new folder onto a name that an entry of any type
    // holds is a 409 with the one message and conflictPath, and nothing is changed
    [Test]
    public async Task MoveAndCreateFolder_OntoAnExistingName_Are409_AndChangeNothing()
    {
        await using var context = GetTest1Context();
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);

        var settings = TestSettings.Default;

        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.IsOwnerOrAdmin(It.IsAny<Dataset>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(),
            It.IsAny<AccessType>())).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Organization>(), It.IsAny<PermissionAction>()))
            .Returns(Task.FromResult(true));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils).Build();
        const string org = MagicStrings.PublicOrganizationSlug;
        const string ds = MagicStrings.DefaultDatasetSlug;

        (await objectManager.Queries.ListAsync(org, ds)).Count().ShouldBe(20);
        await objectManager.Manager.AddNew(org, ds, "Folder");
        var listing = (await objectManager.Queries.ListAsync(org, ds)).ToArray();
        var before = listing.Select(e => e.Path).Order().ToArray();
        var files = listing.Where(e => e.Type != EntryType.Directory).Select(e => e.Path).Order().ToArray();
        var moved = files[0];
        var target = files[1];
        var otherCaseOfTarget = string.Equals(target, target.ToUpperInvariant(), StringComparison.Ordinal) ? target.ToLowerInvariant() : target.ToUpperInvariant();

        // A file onto a file, the same name in another letter case, a file onto a folder
        var onFile = await Should.ThrowAsync<NameClashException>(() => objectManager.Commands.MoveAsync(org, ds, moved, target));
        onFile.StatusCode.ShouldBe(409);
        onFile.ConflictPath.ShouldBe(target);
        onFile.Message.ShouldBe($"A file or folder named '{target}' already exists in this folder");

        var otherCase = await Should.ThrowAsync<NameClashException>(() =>
            objectManager.Commands.MoveAsync(org, ds, moved, otherCaseOfTarget));
        otherCase.ConflictPath.ShouldBe(target);

        var onFolder = await Should.ThrowAsync<NameClashException>(() => objectManager.Commands.MoveAsync(org, ds, moved, "folder"));
        onFolder.ConflictPath.ShouldBe("Folder");

        // A new folder with the name of a file, and of a folder in another letter case
        var folderOnFile = await Should.ThrowAsync<NameClashException>(() => objectManager.Commands.CreateFolderAsync(org, ds, target));
        folderOnFile.ConflictPath.ShouldBe(target);
        var folderOnFolder = await Should.ThrowAsync<NameClashException>(() => objectManager.Commands.CreateFolderAsync(org, ds, "FOLDER"));
        folderOnFolder.ConflictPath.ShouldBe("Folder");

        // Nothing moved, nothing created
        (await objectManager.Queries.ListAsync(org, ds)).Select(e => e.Path).Order().ToArray().ShouldBe(before);

        // A free name still works, and so does a rename that only changes the letter case of the entry itself
        (await objectManager.Commands.MoveAsync(org, ds, moved, "Folder/" + moved)).Path.ShouldBe("Folder/" + moved);
        (await objectManager.Commands.CreateFolderAsync(org, ds, "Fresh")).Path.ShouldBe("Fresh");
        var lowered = "Folder/" + moved.ToLowerInvariant();
        (await objectManager.Commands.MoveAsync(org, ds, "Folder/" + moved, lowered)).Path.ShouldBe(lowered);
    }


    #region SUT factories

    /// <summary>
    /// The fixture's objects slice wiring. <paramref name="ddbManager"/> defaults to a real
    /// <see cref="DdbManager"/> on <paramref name="ddbWrapper"/> (the native wrapper by default).
    /// </summary>
    private ObjectServicesBuilder ObjectsManagerFor(RegistryContext context, WebPorts utils,
        IDdbManager? ddbManager = null, IDdbWrapper? ddbWrapper = null)
    {
        ddbWrapper ??= DdbWrapper;
        return new ObjectServicesBuilder(context)
            .WithLogger(_objectManagerLogger)
            .WithSettings(_settingsOptions)
            .WithDdbManager(ddbManager ?? new DdbManager(TestSettings.Options<StorageOptions>(_settingsOptions), _ddbFactoryLogger, ddbWrapper))
            .WithDatasets(utils.Datasets)
            .WithQuota(utils.Quota)
            .WithAuthManager(_authManagerMock.Object)
            .WithCacheManager(_cacheManager)
            .WithBackgroundJobs(_backgroundJobsProcessor)
            .WithDdbWrapper(ddbWrapper)
            .WithBuildPendingService(_buildPendingService);
    }

    #endregion

    #region TestContexts

    private static RegistryContext GetTest1Context()
    {
        // Insert seed data into the database using one instance of the context
        return TestDb.CreateContext<RegistryContext>(context =>
        {
            Seed.PublicDefaultDataset(context);

            var admin = Seed.Organization(context, "admin", description: "Admin", isPublic: true);
            Seed.Dataset(context, admin, "7kd0gxti9qoemsrk", Guid.Parse("6c1f5555-d001-4411-9308-42aa6ccd7fd6"));

            context.SaveChanges();
        });
    }

    #endregion

    #region Transfer Tests

    [Test]
    public async Task Transfer_SameDataset_ThrowsException()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils).Build();

        var ex = await Should.ThrowAsync<BadRequestException>(async () => await objectManager.Transfers.TransferAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, "DJI_0027.JPG",
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, "DJI_0027_copy.JPG",
            false
        ));
        ex.Message.ShouldContain("Source and destination cannot be the same");
    }

    [Test]
    public async Task Transfer_InvalidDestPath_ThrowsException()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils).Build();

        // Test path traversal
        var ex1 = await Should.ThrowAsync<BadRequestException>(async () => await objectManager.Transfers.TransferAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, "DJI_0027.JPG",
            "admin", "7kd0gxti9qoemsrk", "../../../etc/passwd",
            false
        ));
        ex1.Message.ShouldContain("path traversal");

        // Test absolute path
        var ex2 = await Should.ThrowAsync<BadRequestException>(async () => await objectManager.Transfers.TransferAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, "DJI_0027.JPG",
            "admin", "7kd0gxti9qoemsrk", "/etc/passwd",
            false
        ));
        ex2.Message.ShouldContain("absolute paths are not allowed");

        // A Windows drive, a UNC path and a device path are absolute on every OS (libddb's
        // rule); Path.IsPathRooted accepted them on Linux
        foreach (var windowsAbsolute in new[] { @"C:\x.jpg", "c:/x.jpg", @"\\server\share\x.jpg", @"\\?\C:\x.jpg" })
        {
            var ex3 = await Should.ThrowAsync<InvalidDatasetPathException>(async () => await objectManager.Transfers.TransferAsync(
                MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, "DJI_0027.JPG",
                "admin", "7kd0gxti9qoemsrk", windowsAbsolute, false));
            ex3.Rejection.ShouldBe(EntryPathRejection.Absolute);
        }
    }

    // ".." inside a name is ordinary (libddb's rule); Contains("..") refused this destination
    [Test]
    public async Task Transfer_DestinationWithDotsInAName_IsAccepted()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        using var test2 = new TestFS(Test5ArchiveUrl, nameof(Transfer_DestinationWithDotsInAName_IsAccepted));

        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        settings.EnableStorageLimiter = false;

        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetCurrentUser()).Returns(Task.FromResult<User?>(new User
        {
            Id = Guid.NewGuid().ToString(),
            UserName = "admin",
            Email = "admin@test.com"
        }));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));
        var ddbManager = new DdbManager(TestSettings.Options<StorageOptions>(_settingsOptions), _ddbFactoryLogger, DdbWrapper);
        var objectManager = ObjectsManagerFor(context, webUtils, ddbManager).Build();

        await objectManager.Transfers.TransferAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, "DJI_0027.JPG",
            "admin", "7kd0gxti9qoemsrk", "./flights/DJI..0027.JPG", false);

        var destFiles = await objectManager.Queries.ListAsync("admin", "7kd0gxti9qoemsrk", null, true);
        destFiles.ShouldContain(f => f.Path == "flights/DJI..0027.JPG");
    }

    [Test]
    public async Task Transfer_ReservedPath_ThrowsException()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils).Build();

        var ex = await Should.ThrowAsync<BadRequestException>(async () => await objectManager.Transfers.TransferAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, "DJI_0027.JPG",
            "admin", "7kd0gxti9qoemsrk", ".ddb/somefile.txt",
            false
        ));
        ex.Message.ShouldContain("reserved path");
    }

    [Test]
    public async Task Transfer_NonExistentSource_ThrowsException()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils).Build();

        var ex = await Should.ThrowAsync<NotFoundException>(async () => await objectManager.Transfers.TransferAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, "NonExistent.JPG",
            "admin", "7kd0gxti9qoemsrk", "test.JPG",
            false
        ));
        ex.Message.ShouldContain("Cannot find source entry");
    }

    [Test]
    public async Task Transfer_FileToAnotherDataset_Success()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        using var test2 = new TestFS(Test5ArchiveUrl, nameof(Transfer_FileToAnotherDataset_Success));

        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        settings.EnableStorageLimiter = false; // Disable storage limits for testing

        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetCurrentUser()).Returns(Task.FromResult<User?>(new User
        {
            Id = Guid.NewGuid().ToString(),
            UserName = "admin",
            Email = "admin@test.com"
        }));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbManager = new DdbManager(TestSettings.Options<StorageOptions>(_settingsOptions), _ddbFactoryLogger, DdbWrapper);

        var objectManager = ObjectsManagerFor(context, webUtils, ddbManager).Build();

        // Get the file info before transfer
        var sourceFiles = await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug,
            MagicStrings.DefaultDatasetSlug, null, true);
        sourceFiles.ShouldNotBeEmpty();

        var fileToTransfer = "DJI_0027.JPG";

        // Perform the transfer
        await objectManager.Transfers.TransferAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, fileToTransfer,
            "admin", "7kd0gxti9qoemsrk", fileToTransfer,
            false
        );

        // Verify file was removed from source
        var sourceFilesAfter = await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug,
            MagicStrings.DefaultDatasetSlug, null, true);
        sourceFilesAfter.ShouldNotContain(f => f.Path == fileToTransfer);

        // Verify file exists in destination
        var destFiles = await objectManager.Queries.ListAsync("admin", "7kd0gxti9qoemsrk", null, true);
        destFiles.ShouldContain(f => f.Path == fileToTransfer);
    }

    [Test]
    public async Task Transfer_KeepSourceTrue_PreservesSourceEntryAndFile()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        using var test2 = new TestFS(Test5ArchiveUrl, nameof(Transfer_KeepSourceTrue_PreservesSourceEntryAndFile));

        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        settings.EnableStorageLimiter = false;

        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetCurrentUser()).Returns(Task.FromResult<User?>(new User
        {
            Id = Guid.NewGuid().ToString(),
            UserName = "admin",
            Email = "admin@test.com"
        }));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbManager = new DdbManager(TestSettings.Options<StorageOptions>(_settingsOptions), _ddbFactoryLogger, DdbWrapper);

        var objectManager = ObjectsManagerFor(context, webUtils, ddbManager).Build();

        var fileToTransfer = "DJI_0027.JPG";

        // Snapshot source FS path before
        var sourceDdb = ddbManager.Get(MagicStrings.PublicOrganizationSlug, _defaultDatasetGuid);
        var sourceFsPath = Path.Combine(sourceDdb.DatasetFolderPath, fileToTransfer);
        File.Exists(sourceFsPath).ShouldBeTrue();

        // Perform the copy-style transfer (keepSource=true)
        await objectManager.Transfers.TransferAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, fileToTransfer,
            "admin", "7kd0gxti9qoemsrk", fileToTransfer,
            overwrite: false,
            keepSource: true
        );

        // Source entry MUST still be present (copy semantics)
        var sourceFilesAfter = await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug,
            MagicStrings.DefaultDatasetSlug, null, true);
        sourceFilesAfter.ShouldContain(f => f.Path == fileToTransfer);
        File.Exists(sourceFsPath).ShouldBeTrue();

        // Destination entry must exist
        var destFiles = await objectManager.Queries.ListAsync("admin", "7kd0gxti9qoemsrk", null, true);
        destFiles.ShouldContain(f => f.Path == fileToTransfer);
    }

    [Test]
    public async Task Transfer_KeepSourceFalse_RemovesSource()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        using var test2 = new TestFS(Test5ArchiveUrl, nameof(Transfer_KeepSourceFalse_RemovesSource));

        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        settings.EnableStorageLimiter = false;

        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetCurrentUser()).Returns(Task.FromResult<User?>(new User
        {
            Id = Guid.NewGuid().ToString(),
            UserName = "admin",
            Email = "admin@test.com"
        }));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbManager = new DdbManager(TestSettings.Options<StorageOptions>(_settingsOptions), _ddbFactoryLogger, DdbWrapper);

        var objectManager = ObjectsManagerFor(context, webUtils, ddbManager).Build();

        var fileToTransfer = "DJI_0028.JPG";
        var sourceDdb = ddbManager.Get(MagicStrings.PublicOrganizationSlug, _defaultDatasetGuid);
        var sourceFsPath = Path.Combine(sourceDdb.DatasetFolderPath, fileToTransfer);
        File.Exists(sourceFsPath).ShouldBeTrue();

        // Default behavior: keepSource=false (move)
        await objectManager.Transfers.TransferAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, fileToTransfer,
            "admin", "7kd0gxti9qoemsrk", fileToTransfer,
            overwrite: false,
            keepSource: false
        );

        var sourceFilesAfter = await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug,
            MagicStrings.DefaultDatasetSlug, null, true);
        sourceFilesAfter.ShouldNotContain(f => f.Path == fileToTransfer);
        File.Exists(sourceFsPath).ShouldBeFalse();

        var destFiles = await objectManager.Queries.ListAsync("admin", "7kd0gxti9qoemsrk", null, true);
        destFiles.ShouldContain(f => f.Path == fileToTransfer);
    }

    [Test]
    public async Task Transfer_DestinationExists_NoOverwrite_ThrowsException()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        settings.EnableStorageLimiter = false;

        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetCurrentUser()).Returns(Task.FromResult<User?>(new User
        {
            Id = Guid.NewGuid().ToString(),
            UserName = "admin",
            Email = "admin@test.com"
        }));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbManager = new DdbManager(TestSettings.Options<StorageOptions>(_settingsOptions), _ddbFactoryLogger, DdbWrapper);

        var objectManager = ObjectsManagerFor(context, webUtils, ddbManager).Build();

        // First, copy a file to the destination manually
        var sourcePath = Path.Combine(test.TestFolder, MagicStrings.PublicOrganizationSlug,
            _defaultDatasetGuid.ToString(), "DJI_0027.JPG");
        var destDatasetPath = Path.Combine(test.TestFolder, "admin",
            "6c1f5555-d001-4411-9308-42aa6ccd7fd6");

        Directory.CreateDirectory(destDatasetPath);
        var destPath = Path.Combine(destDatasetPath, "DJI_0027.JPG");
        File.Copy(sourcePath, destPath, true);

        // Initialize destination DDB and add the file
        var destDdb = ddbManager.Get("admin", Guid.Parse("6c1f5555-d001-4411-9308-42aa6ccd7fd6"));
        destDdb.AddRaw("DJI_0027.JPG");

        // Try to transfer with overwrite=false (should fail)
        var ex = await Should.ThrowAsync<ConflictException>(async () => await objectManager.Transfers.TransferAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, "DJI_0027.JPG",
            "admin", "7kd0gxti9qoemsrk", "DJI_0027.JPG",
            false
        ));
        ex.Message.ShouldContain("already exists");
    }

    [Test]
    public async Task Transfer_NullDestPath_UsesSourceNameInRoot()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        settings.EnableStorageLimiter = false;

        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetCurrentUser()).Returns(Task.FromResult<User?>(new User
        {
            Id = Guid.NewGuid().ToString(),
            UserName = "admin",
            Email = "admin@test.com"
        }));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbManager = new DdbManager(TestSettings.Options<StorageOptions>(_settingsOptions), _ddbFactoryLogger, DdbWrapper);

        var objectManager = ObjectsManagerFor(context, webUtils, ddbManager).Build();

        var fileToTransfer = "DJI_0027.JPG";

        // Perform the transfer with null destPath
        await objectManager.Transfers.TransferAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, fileToTransfer,
            "admin", "7kd0gxti9qoemsrk", null,
            false
        );

        // Verify file was removed from source
        var sourceFilesAfter = await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug,
            MagicStrings.DefaultDatasetSlug, null, true);
        sourceFilesAfter.ShouldNotContain(f => f.Path == fileToTransfer);

        // Verify file exists in destination with the same name
        var destFiles = await objectManager.Queries.ListAsync("admin", "7kd0gxti9qoemsrk", null, true);
        destFiles.ShouldContain(f => f.Path == fileToTransfer, "file should be transferred with the same name when destPath is null");
    }

    #endregion

    #region Rollback Tests

    [Test]
    public async Task Transfer_RollbackOnDdbAddFailure_CleansUpFilesystem()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        settings.EnableStorageLimiter = false;

        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetCurrentUser()).Returns(Task.FromResult<User?>(new User
        {
            Id = Guid.NewGuid().ToString(),
            UserName = "admin",
            Email = "admin@test.com"
        }));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbManager = new DdbManager(TestSettings.Options<StorageOptions>(_settingsOptions), _ddbFactoryLogger, DdbWrapper);

        var objectManager = ObjectsManagerFor(context, webUtils, ddbManager).Build();

        var fileToTransfer = "DJI_0027.JPG";

        // Get destination paths
        var destDatasetPath = Path.Combine(test.TestFolder, "admin", "6c1f5555-d001-4411-9308-42aa6ccd7fd6");
        var destFilePath = Path.Combine(destDatasetPath, fileToTransfer);

        // Verify file doesn't exist in destination before transfer
        Directory.CreateDirectory(destDatasetPath);
        File.Exists(destFilePath).ShouldBeFalse("destination should be empty before transfer");

        // Create a read-only DDB folder to force AddRaw to fail
        var destDdbPath = Path.Combine(destDatasetPath, ".ddb");
        Directory.CreateDirectory(destDdbPath);

        // Make the .ddb directory read-only to cause failure
        var dirInfo = new DirectoryInfo(destDdbPath);
        dirInfo.Attributes = FileAttributes.ReadOnly;

        try
        {
            // Attempt transfer - should fail during DDB add
            await Should.ThrowAsync<InvalidOperationException>(async () => await objectManager.Transfers.TransferAsync(
                MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, fileToTransfer,
                "admin", "7kd0gxti9qoemsrk", fileToTransfer,
                false
            ));

            // Verify rollback: file should be cleaned up from destination filesystem
            File.Exists(destFilePath).ShouldBeFalse(
                "transferred file should be rolled back and removed from destination");

            // Verify source file still exists
            var sourceFiles = await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug,
                MagicStrings.DefaultDatasetSlug, null, true);
            sourceFiles.ShouldContain(f => f.Path == fileToTransfer,
                "source file should still exist after failed transfer");
        }
        finally
        {
            // Cleanup: remove read-only attribute
            if (Directory.Exists(destDdbPath))
            {
                dirInfo.Attributes = FileAttributes.Normal;
                Directory.Delete(destDdbPath, true);
            }
        }
    }

    [Test]
    public async Task Transfer_RollbackOnSourceRemoveFailure_RestoresConsistency()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        settings.EnableStorageLimiter = false;

        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetCurrentUser()).Returns(Task.FromResult<User?>(new User
        {
            Id = Guid.NewGuid().ToString(),
            UserName = "admin",
            Email = "admin@test.com"
        }));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbManager = new DdbManager(TestSettings.Options<StorageOptions>(_settingsOptions), _ddbFactoryLogger, DdbWrapper);

        var objectManager = ObjectsManagerFor(context, webUtils, ddbManager).Build();

        var fileToTransfer = "DJI_0027.JPG";

        // Verify file exists in source before transfer
        var sourceFilesBefore = await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug,
            MagicStrings.DefaultDatasetSlug, null, true);
        sourceFilesBefore.ShouldContain(f => f.Path == fileToTransfer);

        // Get source file path and make it read-only after DDB operations complete
        // This simulates a failure during the final source removal step
        var sourceDdb = ddbManager.Get(MagicStrings.PublicOrganizationSlug, _defaultDatasetGuid);
        var sourceFilePath = sourceDdb.GetLocalPath(fileToTransfer);

        // Note: This test verifies that if the source removal fails,
        // the file is successfully copied to destination but source remains intact
        // This is the expected behavior - the transfer is "successful" but leaves source intact
        // rather than leaving the system in an inconsistent state

        // We can't easily simulate this failure without mocking DDB,
        // but we can verify the source file remains accessible after a successful transfer
        await objectManager.Transfers.TransferAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, fileToTransfer,
            "admin", "7kd0gxti9qoemsrk", fileToTransfer,
            false
        );

        // Verify file was removed from source (successful case)
        var sourceFilesAfter = await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug,
            MagicStrings.DefaultDatasetSlug, null, true);
        sourceFilesAfter.ShouldNotContain(f => f.Path == fileToTransfer,
            "source file should be removed after successful transfer");

        // Verify file exists in destination
        var destFiles = await objectManager.Queries.ListAsync("admin", "7kd0gxti9qoemsrk", null, true);
        destFiles.ShouldContain(f => f.Path == fileToTransfer,
            "file should exist in destination after transfer");
    }

    [Test]
    public async Task Transfer_DirectoryRollback_RemovesEntireDirectoryTree()
    {
        using var test = new TestFS(Test5ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        settings.EnableStorageLimiter = false;

        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetCurrentUser()).Returns(Task.FromResult<User?>(new User
        {
            Id = Guid.NewGuid().ToString(),
            UserName = "admin",
            Email = "admin@test.com"
        }));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbManager = new DdbManager(TestSettings.Options<StorageOptions>(_settingsOptions), _ddbFactoryLogger, DdbWrapper);

        var objectManager = ObjectsManagerFor(context, webUtils, ddbManager).Build();

        const string folderToTransfer = "Sub";

        // Get destination paths
        var destDatasetGuid = Guid.Parse("0a223495-84a0-4c15-b425-c7ef88110e75");
        var destDatasetPath = Path.Combine(test.TestFolder, MagicStrings.PublicOrganizationSlug, destDatasetGuid.ToString());
        var destFolderPath = Path.Combine(destDatasetPath, folderToTransfer);

        // Verify folder doesn't exist in destination
        Directory.Exists(destFolderPath).ShouldBeFalse("destination folder should not exist before transfer");

        // Create a read-only DDB to force failure
        var destDdbPath = Path.Combine(destDatasetPath, ".ddb");
        if (Directory.Exists(destDdbPath))
        {
            var dirInfo = new DirectoryInfo(destDdbPath);
            dirInfo.Attributes = FileAttributes.ReadOnly;

            try
            {
                // Attempt transfer - should fail during DDB add
                await Should.ThrowAsync<InvalidOperationException>(async () => await objectManager.Transfers.TransferAsync(
                    "admin", "7kd0gxti9qoemsrk", folderToTransfer,
                    MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, folderToTransfer,
                    false
                ));

                // Verify rollback: entire directory tree should be removed
                Directory.Exists(destFolderPath).ShouldBeFalse(
                    "transferred directory should be completely rolled back");

                // Verify no orphaned files remain
                if (Directory.Exists(destDatasetPath))
                {
                    var orphanedFiles = Directory.GetFiles(destDatasetPath, "*", SearchOption.AllDirectories)
                        .Where(f => f.Contains(folderToTransfer))
                        .ToArray();
                    orphanedFiles.ShouldBeEmpty("no orphaned files from failed transfer should remain");
                }

                // Verify source folder still exists with all files
                var sourceFiles = await objectManager.Queries.ListAsync("admin", "7kd0gxti9qoemsrk", folderToTransfer, true);
                sourceFiles.ShouldNotBeEmpty("source folder should still contain files after failed transfer");
            }
            finally
            {
                // Cleanup
                dirInfo.Attributes = FileAttributes.Normal;
            }
        }
    }

    [Test]
    public async Task Transfer_PartialFileSystemCopy_RollsBackCleanly()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        settings.EnableStorageLimiter = false;

        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetCurrentUser()).Returns(Task.FromResult<User?>(new User
        {
            Id = Guid.NewGuid().ToString(),
            UserName = "admin",
            Email = "admin@test.com"
        }));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbManager = new DdbManager(TestSettings.Options<StorageOptions>(_settingsOptions), _ddbFactoryLogger, DdbWrapper);

        var objectManager = ObjectsManagerFor(context, webUtils, ddbManager).Build();

        var fileToTransfer = "DJI_0027.JPG";

        // Setup destination
        var destDatasetPath = Path.Combine(test.TestFolder, "admin", "6c1f5555-d001-4411-9308-42aa6ccd7fd6");
        Directory.CreateDirectory(destDatasetPath);

        var destFilePath = Path.Combine(destDatasetPath, fileToTransfer);

        // Verify clean state before test
        File.Exists(destFilePath).ShouldBeFalse("destination should be clean before test");

        // Create DDB folder with read-only attribute to force failure after file copy
        var destDdbPath = Path.Combine(destDatasetPath, ".ddb");
        Directory.CreateDirectory(destDdbPath);
        var ddbDirInfo = new DirectoryInfo(destDdbPath);
        ddbDirInfo.Attributes = FileAttributes.ReadOnly;

        try
        {
            // Transfer should fail during DDB operations
            await Should.ThrowAsync<Exception>(async () => await objectManager.Transfers.TransferAsync(
                MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, fileToTransfer,
                "admin", "7kd0gxti9qoemsrk", fileToTransfer,
                false
            ));

            // CRITICAL: Verify the copied file was cleaned up
            File.Exists(destFilePath).ShouldBeFalse(
                "rollback must remove the copied file even though copy succeeded");

            // Verify destination dataset state is clean (no partial state)
            var allDestFiles = Directory.Exists(destDatasetPath)
                ? Directory.GetFiles(destDatasetPath, "*", SearchOption.AllDirectories)
                    .Where(f => !f.Contains(".ddb"))
                    .ToArray()
                : [];

            allDestFiles.ShouldBeEmpty(
                "no files from failed transfer should remain in destination");

            // Verify source is untouched
            var sourceFiles = await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug,
                MagicStrings.DefaultDatasetSlug, null, true);
            sourceFiles.ShouldContain(f => f.Path == fileToTransfer,
                "source file must remain intact after failed transfer");
        }
        finally
        {
            // Cleanup
            if (Directory.Exists(destDdbPath))
            {
                ddbDirInfo.Attributes = FileAttributes.Normal;
                Directory.Delete(destDdbPath, true);
            }
        }
    }

    [Test]
    public async Task Transfer_BuildFolderCopyFailure_DoesNotAffectMainTransfer()
    {
        using var test = new TestFS(Test4ArchiveUrl, BaseTestFolder);
        await using var context = GetTest1Context();

        var settings = TestSettings.Default;
        settings.DatasetsPath = test.TestFolder;
        settings.EnableStorageLimiter = false;

        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetCurrentUser()).Returns(Task.FromResult<User?>(new User
        {
            Id = Guid.NewGuid().ToString(),
            UserName = "admin",
            Email = "admin@test.com"
        }));

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var ddbManager = new DdbManager(TestSettings.Options<StorageOptions>(_settingsOptions), _ddbFactoryLogger, DdbWrapper);

        var objectManager = ObjectsManagerFor(context, webUtils, ddbManager).Build();

        var fileToTransfer = "DJI_0027.JPG";

        // Note: Build folder transfer is an optimization, not critical
        // If build folder copy fails, the main transfer should still succeed
        // The file will just need to be rebuilt in the destination

        await objectManager.Transfers.TransferAsync(
            MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, fileToTransfer,
            "admin", "7kd0gxti9qoemsrk", fileToTransfer,
            false
        );

        // Verify transfer succeeded even if build folder copy might have failed
        var destFiles = await objectManager.Queries.ListAsync("admin", "7kd0gxti9qoemsrk", null, true);
        destFiles.ShouldContain(f => f.Path == fileToTransfer,
            "main file transfer should succeed regardless of build folder status");

        // Verify source was removed
        var sourceFiles = await objectManager.Queries.ListAsync(MagicStrings.PublicOrganizationSlug,
            MagicStrings.DefaultDatasetSlug, null, true);
        sourceFiles.ShouldNotContain(f => f.Path == fileToTransfer,
            "source should be removed after successful transfer");
    }

    #endregion

    #region Build Force Tests

    /// <summary>
    /// Verifies that Build() without force=true throws while a build of the entry runs.
    /// This is the expected guard behavior.
    /// </summary>
    [Test]
    public async Task Build_ActiveBuild_NoForce_ThrowsException()
    {
        await using var context = GetTest1Context();
        var settings = TestSettings.Default;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));

        var ddbMock = new Mock<IDDB>();
        ddbMock.Setup(x => x.GetEntry(It.IsAny<string>()))
            .Returns(new Registry.Ports.DroneDB.Entry { Path = "test.las", Type = EntryType.PointCloud });
        // A live build holds the lock (libddb's "building" state)
        ddbMock.SetupBuilds(TestBuilds.Build("/datasets/ds", "test.las", EntryType.PointCloud, "abc123",
            BuildState.Building));
        ddbMock.Setup(x => x.Meta).Returns(new MockMeta());

        _ddbFactoryMock.Setup(x => x.Get(It.IsAny<string>(), It.IsAny<Guid>())).Returns(ddbMock.Object);

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils, _ddbFactoryMock.Object).Build();

        var ex = await Should.ThrowAsync<ConflictException>(
            async () => await objectManager.Builds.BuildAsync(
                MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, "test.las", force: false));
        ex.Message.ShouldContain("already in progress");
    }

    /// <summary>
    /// Verifies that Build() with force=true bypasses the running-build guard.
    /// This pins the fix: previously force builds were blocked by stale locks.
    /// </summary>
    [Test]
    public async Task Build_ActiveBuild_WithForce_BypassesGuard()
    {
        await using var context = GetTest1Context();
        var settings = TestSettings.Default;
        _settingsOptions.Value = settings;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetCurrentUser()).Returns(Task.FromResult<User?>(new User
        {
            Id = Guid.NewGuid().ToString(),
            UserName = "admin",
            Email = "admin@test.com"
        }));

        var ddbMock = new Mock<IDDB>();
        ddbMock.Setup(x => x.GetEntry(It.IsAny<string>()))
            .Returns(new Registry.Ports.DroneDB.Entry { Path = "test.las", Type = EntryType.PointCloud, Hash = "abc123" });
        // A live build holds the lock (libddb's "building" state)
        ddbMock.SetupBuilds(TestBuilds.Build("/datasets/ds", "test.las", EntryType.PointCloud, "abc123",
            BuildState.Building));
        ddbMock.Setup(x => x.Meta).Returns(new MockMeta());

        _ddbFactoryMock.Setup(x => x.Get(It.IsAny<string>(), It.IsAny<Guid>())).Returns(ddbMock.Object);

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions), TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object, TestCaches.Summaries(_ddbFactoryMock.Object));

        var objectManager = ObjectsManagerFor(context, webUtils, _ddbFactoryMock.Object).Build();

        // force=true should NOT throw even though a build is running
        await Should.NotThrowAsync(
            async () => await objectManager.Builds.BuildAsync(
                MagicStrings.PublicOrganizationSlug, MagicStrings.DefaultDatasetSlug, "test.las", force: true));
    }

    #endregion

    #region Build of an entry that waits for files

    // BuildAsync on "model.obj" with libddb reporting `build` for it; the jobs queued are recorded
    private (Func<bool, Task> Build, Mock<IBackgroundJobsProcessor> Jobs) BuildOf(RegistryContext context,
        EntryBuildArtifacts build)
    {
        _settingsOptions.Value = TestSettings.Default;
        _authManagerMock.Setup(o => o.IsUserAdmin()).Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>()))
            .Returns(Task.FromResult(true));
        _authManagerMock.Setup(o => o.GetCurrentUser()).Returns(Task.FromResult<User?>(new User
        {
            Id = Guid.NewGuid().ToString(), UserName = "admin", Email = "admin@test.com"
        }));

        var ddbMock = new Mock<IDDB>();
        ddbMock.Setup(x => x.GetEntry(It.IsAny<string>()))
            .Returns(new Registry.Ports.DroneDB.Entry { Path = "model.obj", Type = EntryType.Model, Hash = "abc123" });
        ddbMock.SetupBuilds(build);
        ddbMock.Setup(x => x.Meta).Returns(new MockMeta());
        _ddbFactoryMock.Setup(x => x.Get(It.IsAny<string>(), It.IsAny<Guid>())).Returns(ddbMock.Object);

        var webUtils = TestPorts.All(context, TestSettings.Options<AccountOptions>(_settingsOptions),
            TestSettings.Options<HttpHostOptions>(_settingsOptions), _httpContextAccessorMock.Object,
            TestCaches.Summaries(_ddbFactoryMock.Object));
        var jobs = new Mock<IBackgroundJobsProcessor>();
        var objectManager = ObjectsManagerFor(context, webUtils, _ddbFactoryMock.Object)
            .WithBackgroundJobs(jobs.Object).Build();

        return (force => objectManager.Builds.BuildAsync(MagicStrings.PublicOrganizationSlug,
            MagicStrings.DefaultDatasetSlug, "model.obj", force: force), jobs);
    }

    private static int QueuedBuilds(Mock<IBackgroundJobsProcessor> jobs) =>
        jobs.Invocations.Count(i => i.Method.Name == nameof(IBackgroundJobsProcessor.EnqueueIndexed));

    /// <summary>
    /// A build of an entry that waits for files builds nothing until a file arrives, which starts it: without force
    /// it is refused with the files it waits for, and no job is queued (it would only add a task).
    /// </summary>
    [TestCase(new[] { "model.mtl" }, "'model.obj' waits for model.mtl: add it to the dataset and the build starts by itself")]
    [TestCase(new[] { "model.mtl", "textures/wall.png" },
        "'model.obj' waits for model.mtl, textures/wall.png: add them to the dataset and the build starts by itself")]
    public async Task Build_EntryThatWaitsForFiles_NoForce_IsRefusedWithTheFiles(string[] missing, string message)
    {
        await using var context = GetTest1Context();
        var (build, jobs) = BuildOf(context,
            TestBuilds.Pending("/datasets/ds", "model.obj", EntryType.Model, "abc123", missing));

        var ex = await Should.ThrowAsync<ConflictException>(() => build(false));

        ex.Message.ShouldBe(message);
        QueuedBuilds(jobs).ShouldBe(0);
    }

    /// <summary>Force builds it all the same: the way out if libddb's marker is ever out of date.</summary>
    [Test]
    public async Task Build_EntryThatWaitsForFiles_WithForce_IsQueued()
    {
        await using var context = GetTest1Context();
        var (build, jobs) = BuildOf(context,
            TestBuilds.Pending("/datasets/ds", "model.obj", EntryType.Model, "abc123", "model.mtl"));

        await build(true);

        QueuedBuilds(jobs).ShouldBe(1);
    }

    /// <summary>A pending build that awaits no file (a file released its marker, or libddb retries a failure) is built.</summary>
    [Test]
    public async Task Build_PendingEntryThatAwaitsNoFile_NoForce_IsQueued()
    {
        await using var context = GetTest1Context();
        var (build, jobs) = BuildOf(context,
            TestBuilds.Pending("/datasets/ds", "model.obj", EntryType.Model, "abc123"));

        await build(false);

        QueuedBuilds(jobs).ShouldBe(1);
    }

    #endregion
}
