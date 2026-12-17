using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Controllers;
using Registry.Web.Data;
using Registry.Web.Test.Support;
using Serilog.Core;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// Through HTTP on <see cref="RegistryWebFactory"/>, <c>GET /orgs/{o}/ds/{d}/thumb</c> without a path is the thumbnail of
/// the dataset (its cover, which the Hub shows on the dataset cards): a dataset that has none of the cover files answers
/// 404 with a ProblemDetails that says so, logged as the client error it is, without a warning.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~DatasetThumbnailHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class DatasetThumbnailHttpTests : IDisposable
{
    private const string Owner = "dsthumbhttp-owner";
    private const string Org = "dsthumbhttp-org";
    private const string Ds = "dsthumbhttp-ds";

    private readonly LogCapture _logs = new();
    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory(
            new Dictionary<string, string> { ["Serilog:LevelSwitches:$controlSwitch"] = "Information" },
            services => services.AddSingleton<ILogEventSink>(_logs));
        // A dataset without visibility metadata is private (native ddb throws on a missing key), and without a cover
        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Throws(new DdbException("Key not found"));
        _factory.DdbWrapper.Setup(d => d.GetEntry(It.IsAny<string>(), It.IsAny<string>())).Returns((Entry?)null);
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var owner = await _factory.CreateUserAsync(Owner);
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        Seed.Dataset(context, Seed.Organization(context, Org, ownerId: owner.Id), Ds);
        await context.SaveChangesAsync();
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    [Test]
    public async Task TheThumbnailOfADatasetWithoutACover_Is404_WithoutAWarning()
    {
        _logs.Clear();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/orgs/{Org}/ds/{Ds}/thumb?size=256").AsUser(Owner);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        ((int)response.StatusCode).ShouldBe(404, body);
        JsonNode.Parse(body)!["detail"]!.GetValue<string>().ShouldBe(ObjectsController.NoDatasetThumbnailMessage);
        // The host's own start-up tasks may warn about the factory's fake index: only the lines of the request count
        _logs.AtLeast(LogLevel.Warning).ShouldNotContain(r => r.Message.Contains("thumbnail", StringComparison.OrdinalIgnoreCase));
        _logs.Records.ShouldContain(r => r.Level == LogLevel.Information &&
                                         r.Message.Contains(ObjectsController.NoDatasetThumbnailMessage));
    }
}
