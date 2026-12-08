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
    private async Task<(HttpStatusCode Status, JsonObject Body)> GetAsync(string route, string query = "")
    {
        var y = ++_tile;
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/orgs/{Org}/ds/{Ds}/{route}/19/1/{y}.png?path={Photo}{query}").AsUser(OwnerUser);
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonNode.Parse(text)!.AsObject());
    }

    // What was logged at Information or above about the refusal: a line that names it, or one with its exception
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
        _logs.AtLeast(LogLevel.Error).ShouldBeEmpty();
    }

    [Test]
    public async Task StyledTileOutsideTheData_Is404_LoggedAtDebugOnly()
    {
        StyledTileFails(new DdbException("Out of bounds"));

        var (status, body) = await GetAsync("tiles-ex", "&formula=VARI&colormap=rdylgn&rescale=-1,1");

        status.ShouldBe(HttpStatusCode.NotFound);
        body["detail"]!.GetValue<string>().ShouldBe("Tile out of bounds");
        LoggedAbout("out of bounds").ShouldBeEmpty();
        _logs.AtLeast(LogLevel.Error).ShouldBeEmpty();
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
