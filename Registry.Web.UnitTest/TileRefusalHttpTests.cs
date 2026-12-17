using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Test.Support;
using Serilog.Core;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The answers of the tile endpoints (<c>tiles</c> and <c>tiles-ex</c>) to what the renderer refuses, through HTTP with
/// libddb's failures as the index adapter reports them. A tile outside the data (libddb: "Out of bounds") is an ordinary
/// 404, logged at Debug only: a map asks for every tile of its view, and wrote an error with a stack for each one beyond
/// the edges. A failure of the render itself stays a 500 with its error log.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~TileRefusalHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class TileRefusalHttpTests : IDisposable
{
    private const string OwnerUser = "tile-refusal-owner";
    private const string Org = "tile-refusal-org";
    private const string Ds = "tile-refusal-ds";
    private const string Photo = "photo.jpg";
    private const string Cloud = "cloud.laz";
    private const string CloudHash = "b9610d14433d265f2d85019e09d36cbeaa413790a4054b3159df63d24a99d9ae";

    private readonly LogCapture _logs = new();
    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;
    private string _datasetFolder = null!;
    private int _tile;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory(
            new Dictionary<string, string> { ["Serilog:LevelSwitches:$controlSwitch"] = "Information" },
            services => services.AddSingleton<ILogEventSink>(_logs));
        // A dataset without visibility metadata is private (native ddb throws on a missing key)
        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Throws(new DdbException("Key not found"));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var owner = await _factory.CreateUserAsync(OwnerUser);
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var org = Seed.Organization(context, Org, ownerId: owner.Id, isPublic: false);
        var ds = Seed.Dataset(context, org, Ds);
        await context.SaveChangesAsync();
        _datasetFolder = scope.ServiceProvider.GetRequiredService<IDdbManager>().Get(Org, ds.InternalRef).DatasetFolderPath;
        await File.WriteAllBytesAsync(Path.Combine(_datasetFolder, Photo), [1, 2, 3]);
        _factory.DdbWrapper.Setup(d => d.GetEntry(_datasetFolder, Photo))
            .Returns(new Entry { Path = Photo, Hash = "tile-refusal-hash", Type = EntryType.GeoImage, Size = 3 });

        // A point cloud whose COPC is built: its tiles read the COPC
        await File.WriteAllBytesAsync(Path.Combine(_datasetFolder, Cloud), [1, 2, 3]);
        _factory.DdbWrapper.Setup(d => d.GetEntry(_datasetFolder, Cloud))
            .Returns(new Entry { Path = Cloud, Hash = CloudHash, Type = EntryType.PointCloud, Size = 3 });
        var copc = Path.Combine(_datasetFolder, ".ddb", "build", CloudHash, "copc", "cloud.copc.laz");
        Directory.CreateDirectory(Path.GetDirectoryName(copc)!);
        await File.WriteAllBytesAsync(copc, [1, 2, 3]);
        _factory.DdbWrapper.Setup(d => d.GetBuildArtifacts(_datasetFolder, It.Is<string[]>(p => p.Length == 1 && p[0] == Cloud)))
            .Returns([TestBuilds.Build(_datasetFolder, Cloud, EntryType.PointCloud, CloudHash, BuildState.Complete,
                TestBuilds.File(ArtifactRoles.PointCloudCopc, "copc/cloud.copc.laz"))]);
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    [SetUp]
    public void SetUp() => _logs.Clear();

    // libddb's generic failure of the plain tile export (DDBERR_EXCEPTION), with its message
    private void PlainTileFails(string message) =>
        _factory.DdbWrapper.Setup(d => d.GenerateMemoryTile(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string>(),
                It.IsAny<string>()))
            .Throws(new DdbException(message));

    private void StyledTileFails(Exception failure) =>
        _factory.DdbWrapper.Setup(d => d.GenerateMemoryTileEx(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<RasterAnalysisOptions?>(), It.IsAny<string>()))
            .Throws(failure);

    // A tile no earlier test asked for: the tile cache keeps nothing of a failure, but a new tile says so plainly
    private async Task<(HttpStatusCode Status, JsonObject Body)> GetAsync(string route, string query = "",
        string path = Photo)
    {
        var y = ++_tile;
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/orgs/{Org}/ds/{Ds}/{route}/19/1/{y}.png?path={path}{query}").AsUser(OwnerUser);
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonNode.Parse(text)!.AsObject());
    }

    // What was logged at Information or above about the refusal: a line that names it, or one with its exception (the
    // host logs its startup work meanwhile, which is not the request's)
    private IReadOnlyList<LogRecord> LoggedAbout(string what) =>
        [.. _logs.AtLeast(LogLevel.Information).Where(r =>
            r.Message.Contains(what, StringComparison.OrdinalIgnoreCase) ||
            r.Exception?.ToString().Contains(what, StringComparison.OrdinalIgnoreCase) == true)];

    [Test]
    public async Task PlainTileOutsideTheData_Is404_LoggedAtDebugOnly()
    {
        PlainTileFails("Out of bounds");

        var (status, body) = await GetAsync("tiles");

        status.ShouldBe(HttpStatusCode.NotFound);
        body["detail"]!.GetValue<string>().ShouldBe("Tile out of bounds");
        LoggedAbout("out of bounds").ShouldBeEmpty();
    }

    [Test]
    public async Task StyledTileOutsideTheData_Is404_LoggedAtDebugOnly()
    {
        StyledTileFails(new DdbException("Out of bounds"));

        var (status, body) = await GetAsync("tiles-ex", "&formula=VARI&colormap=rdylgn&rescale=-1,1");

        status.ShouldBe(HttpStatusCode.NotFound);
        body["detail"]!.GetValue<string>().ShouldBe("Tile out of bounds");
        LoggedAbout("out of bounds").ShouldBeEmpty();
    }

    // A point cloud tile beyond its footprint says so with the range of the tiles it has
    [Test]
    public async Task PlainTileOutsideAPointCloud_Is404_LoggedAtDebugOnly()
    {
        PlainTileFails("Out of bounds [(10; 20) - (30; 40)]");

        var (status, _) = await GetAsync("tiles");

        status.ShouldBe(HttpStatusCode.NotFound);
        LoggedAbout("out of bounds").ShouldBeEmpty();
    }

    // A point cloud without a coordinate system has no place on the map, so no tile: the plain export reports it as its
    // generic failure (it answered 500 "Internal server error" with an error log)
    [Test]
    public async Task PlainTileOfAPointCloudWithoutACoordinateSystem_Is404NoRetry_WithoutAnErrorLog()
    {
        PlainTileFails("COPC file has no WKT SRS: ./datasets/org/ds/.ddb/build/" + CloudHash + "/copc/cloud.copc.laz");

        var (status, body) = await GetAsync("tiles", path: Cloud);

        status.ShouldBe(HttpStatusCode.NotFound);
        body["detail"]!.GetValue<string>()
            .ShouldBe("The point cloud has no coordinate system, so it cannot be placed on the map");
        body["noRetry"]!.GetValue<bool>().ShouldBeTrue();
        LoggedAbout("WKT SRS").ShouldBeEmpty();
        // One line of the API, without a stack
        _logs.AtLeast(LogLevel.Information).ShouldContain(r => r.Level == LogLevel.Information &&
            r.Exception == null &&
            r.Message.Contains("The point cloud has no coordinate system", StringComparison.Ordinal));
        _factory.DdbWrapper.Verify(d => d.GenerateMemoryTile(
            It.Is<string>(p => p.EndsWith("cloud.copc.laz", StringComparison.Ordinal)), It.IsAny<int>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string>(),
            It.IsAny<string>()), Times.AtLeastOnce);
    }

    // The visualization export reports the same refusal as an invalid argument (it answered 400 with the path of the
    // build in the detail, and the cache logged an error)
    [Test]
    public async Task StyledTileOfAPointCloudWithoutACoordinateSystem_Is404NoRetry_WithoutAnErrorLog()
    {
        StyledTileFails(new DdbInvalidArgumentsException("COPC file has no WKT SRS: ./cloud.copc.laz"));

        var (status, body) = await GetAsync("tiles-ex", "&colormap=viridis", Cloud);

        status.ShouldBe(HttpStatusCode.NotFound);
        body["detail"]!.GetValue<string>()
            .ShouldBe("The point cloud has no coordinate system, so it cannot be placed on the map");
        body["noRetry"]!.GetValue<bool>().ShouldBeTrue();
        LoggedAbout("WKT SRS").ShouldBeEmpty();
        // One line of the API, without a stack
        _logs.AtLeast(LogLevel.Information).ShouldContain(r => r.Level == LogLevel.Information &&
            r.Exception == null &&
            r.Message.Contains("The point cloud has no coordinate system", StringComparison.Ordinal));
    }

    // Any other refusal of a point cloud tile keeps its answer: a footprint the tiler cannot compute is an invalid
    // argument of libddb (400), not the missing coordinate system
    [Test]
    public async Task OtherRefusalOfAPointCloudTile_KeepsItsAnswer()
    {
        StyledTileFails(new DdbInvalidArgumentsException("Cannot tile ./cloud.copc.laz: footprint unavailable: x"));

        var (status, body) = await GetAsync("tiles-ex", "&colormap=viridis", Cloud);

        status.ShouldBe(HttpStatusCode.BadRequest);
        body["detail"]!.GetValue<string>().ShouldStartWith("Cannot tile");
    }

    // A visualization libddb refuses (an unknown formula) is the client's error: 400 with libddb's message and one line
    // of the API without a stack (the tile cache logged it as an error with its stack)
    [Test]
    public async Task StyledTileWithAnUnknownFormula_Is400_WithoutAnErrorLog()
    {
        StyledTileFails(new DdbInvalidArgumentsException("Unknown formula: NOPE"));

        var (status, body) = await GetAsync("tiles-ex", "&formula=NOPE");

        status.ShouldBe(HttpStatusCode.BadRequest);
        body["detail"]!.GetValue<string>().ShouldBe("Unknown formula: NOPE");
        var logged = LoggedAbout("Unknown formula");
        logged.ShouldNotBeEmpty();
        logged.ShouldAllBe(r => r.Level == LogLevel.Information && r.Exception == null);
    }

    [Test]
    public async Task AFailureOfTheRender_Is500_WithItsErrorLog()
    {
        PlainTileFails("GDAL cannot read block 3");

        var (status, body) = await GetAsync("tiles");

        status.ShouldBe(HttpStatusCode.InternalServerError);
        body["detail"]!.GetValue<string>().ShouldBe("Internal server error");
        var errors = _logs.AtLeast(LogLevel.Error);
        errors.ShouldContain(r => r.Message.StartsWith("Failed to generate data for key", StringComparison.Ordinal) &&
                                  r.Exception != null);
        errors.ShouldContain(r => r.Exception != null &&
                                  r.Exception.ToString().Contains("GDAL cannot read block 3", StringComparison.Ordinal));
    }
}
