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
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Services.Managers;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// What a task is asked to write is judged when it is submitted: <c>archive-extract</c> (<c>destPath</c>) and
/// <c>import-file</c> (<c>folder</c>) refuse an absolute folder with the words of an upload path, and <c>import-file</c>
/// refuses a <c>fileName</c> that is not one file name (a separator, "..", ".ddb") or that the file would not be stored
/// under as written ("x.tif..", "con.pdf"), never renamed. The
/// answer is a 400 problem and no task is queued (no row of the job index), by the task API and by the import route
/// of the Hub.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~TaskPathRefusalsHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class TaskPathRefusalsHttpTests : IDisposable
{
    private const string Owner = "pathrefusal-owner";
    private const string Org = "pathrefusal-org";
    private const string Ds = "pathrefusal-ds";
    private const string Url = "https://download.example/c.html";

    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory();
        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Throws(new DdbException("Key not found"));
        // An empty index: the name rule of the destination folder lists its parent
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

    private int QueuedTasks()
    {
        using var scope = _factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<RegistryContext>().JobIndices.Count();
    }

    private async Task<(HttpStatusCode Status, JsonObject Body)> PostAsync(string route, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/orgs/{Org}/ds/{Ds}{route}")
        {
            Content = new StringContent(json, Encoding.UTF8, new MediaTypeHeaderValue("application/json"))
        }.AsUser(Owner);
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonNode.Parse(text)!.AsObject());
    }

    private static string Json(object value) => JsonSerializer.Serialize(value);

    [TestCase("/srv/abs", "Invalid path '/srv/abs': absolute paths are not allowed.")]
    [TestCase(@"C:\srv\abs", @"Invalid path 'C:\srv\abs': absolute paths are not allowed.")]
    [TestCase("../escape", "Invalid path '../escape': path traversal is not allowed.")]
    public async Task ArchiveExtract_WithAnUnsafeDestPath_Is400_AndQueuesNothing(string destPath, string detail)
    {
        var before = QueuedTasks();

        var (status, body) = await PostAsync("/tasks",
            Json(new { toolId = "archive-extract", @params = new { sourcePath = "flight.zip", destPath } }));

        status.ShouldBe(HttpStatusCode.BadRequest);
        body["status"]!.GetValue<int>().ShouldBe(400);
        body["detail"]!.GetValue<string>().ShouldBe(detail);
        QueuedTasks().ShouldBe(before);
    }

    [Test]
    public async Task ArchiveExtract_WithARelativeDestPath_IsAccepted()
    {
        var (status, _) = await PostAsync("/tasks",
            Json(new { toolId = "archive-extract", @params = new { sourcePath = "flight.zip", destPath = "out/flight" } }));

        status.ShouldBe(HttpStatusCode.Accepted);
    }

    [TestCase("/root/abs2", "Invalid path '/root/abs2': absolute paths are not allowed.")]
    [TestCase(@"C:\root\abs2", @"Invalid path 'C:\root\abs2': absolute paths are not allowed.")]
    [TestCase("a/../../b", "Invalid path 'a/../../b': path traversal is not allowed.")]
    public async Task ImportFile_WithAnUnsafeFolder_Is400_AndQueuesNothing(string folder, string detail)
    {
        var before = QueuedTasks();

        var (status, body) = await PostAsync("/tasks",
            Json(new { toolId = "import-file", @params = new { url = Url, fileName = "c.html", folder } }));

        status.ShouldBe(HttpStatusCode.BadRequest);
        body["detail"]!.GetValue<string>().ShouldBe(detail);
        QueuedTasks().ShouldBe(before);
    }

    [TestCase("../q2.html", "Invalid file name '../q2.html': path traversal is not allowed.")]
    [TestCase("../../up.html", "Invalid file name '../../up.html': path traversal is not allowed.")]
    [TestCase(".ddb", "'.ddb' is a reserved path.")]
    [TestCase("sub/q2.html", "Invalid file name: it cannot contain a path separator ('/' or '\\'), it names one file.")]
    [TestCase(@"sub\q2.html", "Invalid file name: it cannot contain a path separator ('/' or '\\'), it names one file.")]
    public async Task ImportFile_WithAnUnsafeFileName_Is400WithTheReason_AndQueuesNothing(string fileName, string detail)
    {
        var before = QueuedTasks();

        var (status, body) = await PostAsync("/tasks",
            Json(new { toolId = "import-file", @params = new { url = Url, fileName } }));

        status.ShouldBe(HttpStatusCode.BadRequest);
        body["detail"]!.GetValue<string>().ShouldBe(detail);
        QueuedTasks().ShouldBe(before);
    }

    // The import route of the Hub sanitized the name it was given: a name that is not one file name is refused too
    [TestCase("../q2.html", "Invalid file name '../q2.html': path traversal is not allowed.")]
    [TestCase(".ddb", "'.ddb' is a reserved path.")]
    public async Task ImportRoute_WithAnUnsafeFileName_Is400_AndQueuesNothing(string fileName, string detail)
    {
        var before = QueuedTasks();

        var (status, body) = await PostAsync("/import/url", Json(new { url = Url, fileName }));

        status.ShouldBe(HttpStatusCode.BadRequest);
        body["detail"]!.GetValue<string>().ShouldBe(detail);
        QueuedTasks().ShouldBe(before);
    }

    // The name of the request is the name of the file: one the file would not be stored under as written is refused
    // with the name it would have, by the task API and by the import route of the Hub
    [TestCase("x.tif..", "x.tif")]
    [TestCase("..x.tif", "x.tif")]
    [TestCase("...", "imported-file")]
    [TestCase(".. ", "imported-file")]
    [TestCase("x.pdf.", "x.pdf")]
    [TestCase("con.pdf", "_con.pdf")]
    [TestCase("report#1.pdf", "report")]
    [TestCase("ab:c.pdf", "ab_c.pdf")]
    public async Task ImportFileAndImportRoute_WithANameTheFileWouldNotBeStoredUnder_Are400_AndQueueNothing(
        string fileName, string stored)
    {
        var detail = $"Invalid file name '{fileName}': it cannot be stored as written, it would be stored as '{stored}'.";
        var before = QueuedTasks();

        var (taskStatus, taskBody) = await PostAsync("/tasks",
            Json(new { toolId = "import-file", @params = new { url = Url, fileName } }));
        var (routeStatus, routeBody) = await PostAsync("/import/url", Json(new { url = Url, fileName }));

        taskStatus.ShouldBe(HttpStatusCode.BadRequest);
        taskBody["detail"]!.GetValue<string>().ShouldStartWith(detail);
        routeStatus.ShouldBe(HttpStatusCode.BadRequest);
        routeBody["detail"]!.GetValue<string>().ShouldStartWith(detail);
        QueuedTasks().ShouldBe(before);
    }

    [Test]
    public async Task ImportRoute_WithAnAbsoluteFolder_Is400_AndQueuesNothing()
    {
        var before = QueuedTasks();

        var (status, body) = await PostAsync("/import/url", Json(new { url = Url, fileName = "c.html", folder = "/root/abs2" }));

        status.ShouldBe(HttpStatusCode.BadRequest);
        body["detail"]!.GetValue<string>().ShouldBe("Invalid path '/root/abs2': absolute paths are not allowed.");
        QueuedTasks().ShouldBe(before);
    }
}
