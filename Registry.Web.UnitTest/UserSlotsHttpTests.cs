using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Registry.Common;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Services.Managers;
using Registry.Web.Test.Support;
using Shouldly;
using Entry = Registry.Ports.DroneDB.Entry;

namespace Registry.Web.Test;

/// <summary>
/// A user submits five tasks one after the other through the task API: all five are accepted (202), at most three
/// are outside the waiting state (the server runs three tasks of a user at once), the others are listed as waiting
/// by the API, and the id each submit answered is the id of its task. Without a job server in the test host no task
/// ends, so the waiting ones stay as they are.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~UserSlotsHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class UserSlotsHttpTests : IDisposable
{
    private const string Owner = "slots-http-owner";
    private const string Org = "slots-http-org";
    private const string Ds = "slots-http-ds";

    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory();
        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Throws(new DdbException("Key not found"));
        _factory.DdbWrapper.Setup(d => d.ListEntrySummaries(It.IsAny<string>(), It.Is<EntryQuery>(q => !q.Recursive)))
            .Returns([]);
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var owner = await _factory.CreateUserAsync(Owner);
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var org = Seed.Organization(context, Org, ownerId: owner.Id, isPublic: false);
        var ds = Seed.Dataset(context, org, Ds);
        await context.SaveChangesAsync();

        var folder = scope.ServiceProvider.GetRequiredService<IDdbManager>().Get(Org, ds.InternalRef).DatasetFolderPath;
        Directory.CreateDirectory(folder);
        using (var file = File.Create(Path.Combine(folder, "flight.zip")))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        using (var entry = zip.CreateEntry("a.txt").Open())
            entry.Write(Encoding.UTF8.GetBytes("hello"));
        _factory.DdbWrapper.Setup(d => d.GetEntry(folder, "flight.zip"))
            .Returns(new Entry { Path = "flight.zip", Type = EntryType.Generic, Size = 300 });
        _factory.DdbWrapper.Setup(d => d.GetEntry(folder, It.Is<string>(p => p != "flight.zip"))).Returns((Entry?)null);
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    private async Task<(HttpStatusCode Status, JsonObject Body)> SubmitAsync(string destPath)
    {
        var json = JsonSerializer.Serialize(new { toolId = "archive-extract", @params = new { sourcePath = "flight.zip", destPath } });
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/orgs/{Org}/ds/{Ds}/tasks")
        {
            Content = new StringContent(json, Encoding.UTF8, new MediaTypeHeaderValue("application/json"))
        }.AsUser(Owner);
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonNode.Parse(text)!.AsObject());
    }

    private async Task<JsonArray> ListedTasksAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/orgs/{Org}/ds/{Ds}/tasks?take=50").AsUser(Owner);
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, text);
        var body = JsonNode.Parse(text)!;
        return (body is JsonArray array ? array : body["items"] ?? body["tasks"])!.AsArray();
    }

    [Test]
    public async Task FiveSubmitsOfOneUser_AreAllAccepted_AndAtMostThreeAreOutsideTheWaitingState()
    {
        var ids = new string[5];
        for (var i = 0; i < ids.Length; i++)
        {
            var (status, body) = await SubmitAsync("out-" + i);
            status.ShouldBe(HttpStatusCode.Accepted, body.ToJsonString());
            ids[i] = body["taskId"]!.GetValue<string>();
        }

        using var scope = _factory.Services.CreateScope();
        var rows = scope.ServiceProvider.GetRequiredService<RegistryContext>().JobIndices
            .Where(j => ids.Contains(j.JobId)).ToList();
        rows.Count.ShouldBe(5, "the id each submit answered is the id of its task");
        rows.Count(j => j.CurrentState == "Waiting").ShouldBe(2);
        rows.Count(j => j.CurrentState != "Waiting").ShouldBe(3);
        // The oldest three hold the slots, the later ones wait
        rows.Where(j => j.CurrentState == "Waiting").Select(j => j.JobId).OrderBy(x => x).ShouldBe(ids[3..].OrderBy(x => x));

        // The API lists the state to the clients
        var listed = await ListedTasksAsync();
        listed.Count(t => t!["state"]!.GetValue<string>() == "Waiting").ShouldBe(2);
    }
}
