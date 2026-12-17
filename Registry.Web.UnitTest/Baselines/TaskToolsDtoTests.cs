using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Test.Support;
using Shouldly;
using Registry.Test.Common;

namespace Registry.Web.Test.Baselines;

/// <summary>
/// <c>TaskToolDto.InputSchema</c> was a System.Text.Json <c>JsonElement</c>, but MVC
/// serializes with Newtonsoft, which wrote the struct's public properties: every tool of
/// <c>GET /orgs/{org}/ds/{ds}/tasks/tools</c> came back with <c>"inputSchema": {"valueKind": 1}</c>
/// instead of its JSON schema. The DTO now carries a <c>JToken</c> (the same choice as
/// <c>SubmitTaskRequestDto.Params</c>), so the schema is written as JSON.
/// The schema is also what a submit (<c>POST /orgs/{org}/ds/{ds}/tasks</c>) holds a request to: a parameter that a closed
/// object of the schema does not declare, at the top or inside (a member of a clip box), is a 400 keyed at its path, where
/// the tools, which read only the members they know, ran the request as if it had not been sent.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~TaskToolsDtoTests"
/// </summary>
[TestFixture]
[Category(TestCategories.Baseline)]
[NonParallelizable]
public class TaskToolsDtoTests
{
    // The public organization and its default dataset are created on the first start
    private const string TasksUrl = "/orgs/" + MagicStrings.PublicOrganizationSlug + "/ds/" +
                                    MagicStrings.DefaultDatasetSlug + "/tasks";
    private const string ToolsUrl = TasksUrl + "/tools";

    // A point cloud whose COPC is built: a clip of it passes the validation of the tool
    private const string Cloud = "scans/site.laz";
    private const string CloudHash = "c10d";

    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _factory = new RegistryWebFactory();

        // The read-access check resolves the dataset visibility from its ddb metadata (native ddb is mocked)
        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), "visibility", It.IsAny<string?>()))
            .Returns("{\"id\":\"visibility\",\"data\":2,\"mtime\":0}");

        _client = _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();
        var internalRef = scope.ServiceProvider.GetRequiredService<RegistryContext>().Datasets
            .Single(d => d.Slug == MagicStrings.DefaultDatasetSlug).InternalRef;
        var folder = scope.ServiceProvider.GetRequiredService<IDdbManager>()
            .Get(MagicStrings.PublicOrganizationSlug, internalRef).DatasetFolderPath;
        _factory.DdbWrapper.Setup(d => d.GetEntry(folder, Cloud))
            .Returns(new Entry { Path = Cloud, Hash = CloudHash, Type = EntryType.PointCloud, Size = 1 });
        _factory.DdbWrapper.Setup(d => d.GetBuildArtifacts(folder, It.Is<string[]>(p => p.Single() == Cloud)))
            .Returns([TestBuilds.Build(folder, Cloud, EntryType.PointCloud, CloudHash, BuildState.Complete,
                TestBuilds.File(ArtifactRoles.PointCloudCopc, "copc/site.copc.laz"))]);
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [Test]
    public async Task GetTools_InputSchema_IsTheToolJsonSchema()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ToolsUrl)
            .AsUser(RegistryWebFactory.AdminUserName, isAdmin: true);

        using var response = await _client.SendAsync(request);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        var tools = JArray.Parse(body);

        var registry = _factory.Services.GetRequiredService<IHeavyToolRegistry>();
        tools.Count.ShouldBe(registry.All.Count);

        foreach (var tool in registry.All)
        {
            var dto = tools.Children<JObject>().Single(t => (string?)t["id"] == tool.Id);
            var expected = JToken.Parse(tool.InputSchema.RootElement.GetRawText());

            dto["inputSchema"].ShouldNotBeNull(tool.Id);
            JToken.DeepEquals(dto["inputSchema"], expected)
                .ShouldBeTrue($"{tool.Id}: inputSchema = {dto["inputSchema"]}");
        }
    }

    private async Task<(HttpStatusCode Status, JsonObject? Body)> SubmitAsync(string toolId, string? path,
        string paramsJson)
    {
        var json = $$"""{"toolId":"{{toolId}}","path":{{(path is null ? "null" : $"\"{path}\"")}},"params":{{paramsJson}},"force":true}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, TasksUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, new MediaTypeHeaderValue("application/json"))
        }.AsUser(RegistryWebFactory.AdminUserName, isAdmin: true);

        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text) as JsonObject);
    }

    private static void ShouldBeRefusedAt(HttpStatusCode status, JsonObject? body, string field, string toolId)
    {
        status.ShouldBe(HttpStatusCode.BadRequest, $"{toolId}: {body}");
        body!["errors"]!.AsObject().Select(e => e.Key).ShouldBe([field], $"{toolId}: {body}");
    }

    [Test]
    public async Task Submit_WithAParameterTheSchemaDoesNotDeclare_Is400AtIt_ForEveryTool()
    {
        var registry = _factory.Services.GetRequiredService<IHeavyToolRegistry>();
        registry.All.Count.ShouldBeGreaterThan(0);

        foreach (var tool in registry.All)
        {
            var (status, body) = await SubmitAsync(tool.Id, null, """{"threads":64}""");

            ShouldBeRefusedAt(status, body, "threads", tool.Id);
        }
    }

    // A clip box is a closed object inside the parameters: a member it does not declare is refused at its path, and the
    // same request without it is queued
    [TestCase(""","size":2""", "boxes[0].size")]
    [TestCase("", null)]
    public async Task ClipSubmit_IsRefusedAtTheBoxMemberItsSchemaDoesNotDeclare_AndQueuedWithoutIt(string inBox,
        string? refusedAt)
    {
        var parameters = $$"""{"keep":"inside","boxes":[{"center":[0,0,0],"axes":[[1,0,0],[0,1,0],[0,0,1]]{{inBox}}}]}""";

        var (status, body) = await SubmitAsync("pointcloud-clip-export", Cloud, parameters);

        if (refusedAt is null)
            status.ShouldBe(HttpStatusCode.Accepted, body?.ToJsonString());
        else
            ShouldBeRefusedAt(status, body, refusedAt, "pointcloud-clip-export");
    }
}
