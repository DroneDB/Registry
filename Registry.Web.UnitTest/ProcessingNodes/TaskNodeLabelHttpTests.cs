using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using NUnit.Framework;
using Shouldly;
using static Registry.Web.Test.ProcessingNodes.NodeWorld;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// Where a task ran, as the task list tells it: the title and the host of an organization's node to a caller who writes to the
/// dataset, the title alone to every other reader (a member who only reads: the host is not theirs to
/// know), nothing for a task without a node record. The list is cached for all readers, the label is not.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~TaskNodeLabelHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class TaskNodeLabelHttpTests
{
    private NodeWorld _world = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp() => _world = await StartAsync();

    [OneTimeTearDown]
    public void OneTimeTearDown() => _world.Dispose();

    private async Task<string?> LabelAsync(string org, string dataset, string jobId, string? user)
    {
        var list = await _world.GetAsync($"/orgs/{org}/ds/{dataset}/tasks", user);
        list.Status.ShouldBe(200, $"{user}: {list.Text}");
        var task = list.Json.AsArray().Single(t => t!["taskId"]!.GetValue<string>() == org + "-" + jobId)!;
        return task["nodeLabel"]?.GetValue<string>();
    }

    private async Task<(string Org, string Dataset)> WorldWithTasksAsync(bool isPublic)
    {
        var org = await _world.NewOrganizationAsync();
        var dataset = await _world.NewDatasetAsync(org, "survey", isPublic);
        await _world.SeedTaskAsync(org, dataset, org + "-on-org-node", "o_abcdefghabcdefgh", "org", "Studio box", "10.0.0.7:3000");
        await _world.SeedTaskAsync(org, dataset, org + "-on-config-node", "cfg", "config", "Config node", null);
        await _world.SeedTaskAsync(org, dataset, org + "-before-nodes-had-a-record", null, null, null, null);
        return (org, dataset);
    }

    [Test]
    public async Task AWriteMember_ReadsTheTitleAndTheHost_AMemberWhoOnlyReads_TheTitleAlone()
    {
        var (org, dataset) = await WorldWithTasksAsync(isPublic: true);

        // A reader first, so a list that was cached for everybody would show the writer what the reader saw
        (await LabelAsync(org, dataset, "on-org-node", Reader)).ShouldBe("Studio box");
        foreach (var user in new[] { Owner, OrgAdmin, Writer, InstanceAdmin })
            (await LabelAsync(org, dataset, "on-org-node", user)).ShouldBe("Studio box @ 10.0.0.7:3000", user);
        (await LabelAsync(org, dataset, "on-org-node", Reader)).ShouldBe("Studio box");
    }

    // The list of the tasks is the members' (a visitor is not signed in, a user who is no member is refused): no one else sees a label
    [Test]
    public async Task ANonMemberAndAVisitor_AreNotGivenTheListOfAPublicDataset_SoTheyAreGivenNoLabel()
    {
        var (org, dataset) = await WorldWithTasksAsync(isPublic: true);

        (await _world.GetAsync($"/orgs/{org}/ds/{dataset}/tasks", Outsider)).Status.ShouldBe(403);
        (await _world.GetAsync($"/orgs/{org}/ds/{dataset}/tasks", null)).Status.ShouldBe(401);
    }

    [TestCase("Studio box", "10.0.0.7:3000", true, "Studio box @ 10.0.0.7:3000")]
    [TestCase("Studio box", "10.0.0.7:3000", false, "Studio box")]
    [TestCase("Config node", null, true, "Config node")]
    [TestCase("Config node", null, false, "Config node")]
    [TestCase("Studio box", "", true, "Studio box")]
    [TestCase(null, "10.0.0.7:3000", true, null)]
    [TestCase("", "10.0.0.7:3000", false, null)]
    public void TheLabel_IsDecidedByTheRightToWrite_AndByWhetherTheNodeHasAHost(string? label, string? host, bool canWrite,
        string? expected) =>
        Registry.Web.Services.PlatformTasks.TaskHistory.NodeLabelFor(label, host, canWrite).ShouldBe(expected);

    [Test]
    public async Task ATaskOnAConfiguredNode_HasItsTitleForEveryone_AndATaskWithoutARecord_HasNone()
    {
        var (org, dataset) = await WorldWithTasksAsync(isPublic: true);

        foreach (var user in new[] { Writer, Reader })
        {
            (await LabelAsync(org, dataset, "on-config-node", user)).ShouldBe("Config node", user);
            (await LabelAsync(org, dataset, "before-nodes-had-a-record", user)).ShouldBeNull(user);
        }
    }

    [Test]
    public async Task OnAPrivateDataset_AMemberWhoOnlyReads_ReadsTheTitleAlone_AndAnOutsiderReadsNothing()
    {
        var (org, dataset) = await WorldWithTasksAsync(isPublic: false);

        (await LabelAsync(org, dataset, "on-org-node", Reader)).ShouldBe("Studio box");
        (await LabelAsync(org, dataset, "on-org-node", Writer)).ShouldBe("Studio box @ 10.0.0.7:3000");
        (await _world.GetAsync($"/orgs/{org}/ds/{dataset}/tasks", Outsider)).Status.ShouldBe(403);
    }

    [Test]
    public async Task TheListNeverCarriesTheHostOfANodeInAFieldOfItsOwn()
    {
        var (org, dataset) = await WorldWithTasksAsync(isPublic: true);

        var reader = await _world.GetAsync($"/orgs/{org}/ds/{dataset}/tasks", Reader);

        reader.Text.ShouldNotContain("10.0.0.7");
        reader.Text.ShouldNotContain("nodeHost", Case.Insensitive);
        reader.Json.AsArray().ShouldAllBe(t => ((JsonObject)t!).ContainsKey("nodeLabel"));
    }

    [Test]
    public async Task TheStatusOfATask_HasNoNodeLabel()
    {
        var (org, dataset) = await WorldWithTasksAsync(isPublic: true);

        var status = await _world.GetAsync($"/orgs/{org}/ds/{dataset}/tasks/{org}-on-org-node", Reader);

        status.Status.ShouldBe(200, status.Text);
        status.Text.ShouldNotContain("10.0.0.7");
    }
}
