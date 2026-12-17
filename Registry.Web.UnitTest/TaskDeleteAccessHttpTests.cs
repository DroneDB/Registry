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
using Registry.Web.Data.Models;
using Entry = Registry.Ports.DroneDB.Entry;
using Registry.Web.Services.Managers;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// A task that deletes files of the dataset when the request asks for it (<c>archive-extract</c> with
/// <c>deleteArchive</c>, <c>merge-multispectral</c> with <c>deleteSources</c>) needs the right to delete there, as a
/// delete of those files does: a member who may only write is refused with 403 when the task is submitted and
/// nothing is queued. Without the parameter the task stays a write.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~TaskDeleteAccessHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class TaskDeleteAccessHttpTests : IDisposable
{
    private const string Owner = "taskdelete-owner";
    private const string Writer = "taskdelete-writer";
    private const string Deleter = "taskdelete-deleter";
    private const string Org = "taskdelete-org";
    private const string Ds = "taskdelete-ds";

    private static readonly string[] Bands = ["b1.tif", "b2.tif"];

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
        var writer = await _factory.CreateUserAsync(Writer);
        var deleter = await _factory.CreateUserAsync(Deleter);
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var org = Seed.Organization(context, Org, ownerId: owner.Id, isPublic: false);
        var ds = Seed.Dataset(context, org, Ds);
        foreach (var (user, level) in new[] { (writer, OrganizationPermissions.ReadWrite), (deleter, OrganizationPermissions.ReadWriteDelete) })
            context.OrganizationsUsers.Add(new OrganizationUser
            {
                Organization = org, OrganizationSlug = Org, UserId = user.Id, Permissions = level
            });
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

    private int QueuedTasks()
    {
        using var scope = _factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<RegistryContext>().JobIndices.Count();
    }

    private async Task<(HttpStatusCode Status, JsonObject Body)> SubmitAsync(string user, string toolId, object parameters)
    {
        var json = JsonSerializer.Serialize(new { toolId, @params = parameters });
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/orgs/{Org}/ds/{Ds}/tasks")
        {
            Content = new StringContent(json, Encoding.UTF8, new MediaTypeHeaderValue("application/json"))
        }.AsUser(user);
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonNode.Parse(text)!.AsObject());
    }

    [Test]
    public async Task ArchiveExtract_WithDeleteArchive_ByAMemberWhoMayOnlyWrite_Is403_AndQueuesNothing()
    {
        var before = QueuedTasks();

        var (status, body) = await SubmitAsync(Writer, "archive-extract",
            new { sourcePath = "flight.zip", destPath = "out-refused", deleteArchive = true });

        status.ShouldBe(HttpStatusCode.Forbidden);
        body["status"]!.GetValue<int>().ShouldBe(403);
        QueuedTasks().ShouldBe(before);
    }

    [Test]
    public async Task ArchiveExtract_WithDeleteArchive_ByAMemberWhoMayDelete_IsAccepted()
    {
        var (status, _) = await SubmitAsync(Deleter, "archive-extract",
            new { sourcePath = "flight.zip", destPath = "out-deleter", deleteArchive = true });

        status.ShouldBe(HttpStatusCode.Accepted);
    }

    [Test]
    public async Task ArchiveExtract_WithDeleteArchive_ByTheOwner_IsAccepted()
    {
        var (status, _) = await SubmitAsync(Owner, "archive-extract",
            new { sourcePath = "flight.zip", destPath = "out-owner", deleteArchive = true });

        status.ShouldBe(HttpStatusCode.Accepted);
    }

    // Without the parameter nothing of the dataset is deleted: the task stays a write
    [TestCase(false)]
    [TestCase(null)]
    public async Task ArchiveExtract_WithoutDeleteArchive_ByAMemberWhoMayOnlyWrite_IsAccepted(bool? deleteArchive)
    {
        var (status, _) = await SubmitAsync(Writer, "archive-extract",
            deleteArchive is { } flag
                ? new { sourcePath = "flight.zip", destPath = "out-writer" + flag, deleteArchive = (bool?)flag }
                : new { sourcePath = "flight.zip", destPath = "out-writer-none", deleteArchive = (bool?)null });

        status.ShouldBe(HttpStatusCode.Accepted);
    }

    [Test]
    public async Task MergeMultispectral_WithDeleteSources_ByAMemberWhoMayOnlyWrite_Is403_AndQueuesNothing()
    {
        var before = QueuedTasks();

        var (status, _) = await SubmitAsync(Writer, "merge-multispectral",
            new { paths = Bands, outputPath = "merged.tif", deleteSources = true });

        status.ShouldBe(HttpStatusCode.Forbidden);
        QueuedTasks().ShouldBe(before);
    }

    // The permission is the first gate: what the task is asked for (these bands do not exist) is judged after it
    [TestCase(Writer, false)]
    [TestCase(Deleter, true)]
    [TestCase(Owner, true)]
    public async Task MergeMultispectral_IsNotRefusedForItsPermission_WhenTheMemberMayDoWhatItAsks(string user, bool deleteSources)
    {
        var (status, _) = await SubmitAsync(user, "merge-multispectral",
            new { paths = Bands, outputPath = "merged.tif", deleteSources });

        status.ShouldNotBe(HttpStatusCode.Forbidden);
    }
}
