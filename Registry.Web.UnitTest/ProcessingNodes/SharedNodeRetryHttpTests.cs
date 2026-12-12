using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using NUnit.Framework;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Shouldly;
using static Registry.Web.Test.ProcessingNodes.NodeWorld;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// Who may run a failed task again when it ran on a shared-token node, through HTTP on the real host: the task runs on the
/// token of the user who started it, so only that user retries it. Everyone else is refused with the sentence for it, and the
/// actions of the task they read do not offer Retry; a task on any other node keeps the rule it always had.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~SharedNodeRetryHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class SharedNodeRetryHttpTests
{
    private NodeWorld _world = null!;
    private string _org = null!;
    private string _dataset = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _world = await StartAsync();
        _org = await _world.NewOrganizationAsync();
        _dataset = await _world.NewDatasetAsync(_org, "survey");
        // The tasks of Writer: failed on a shared-token node, on an organization's node, and on a node of the configuration
        await _world.SeedTaskAsync(_org, _dataset, "shared", "Lightning", "shared", "WebODM Lightning", null, "Failed", _world.IdOf(Writer));
        await _world.SeedTaskAsync(_org, _dataset, "org", "o_abcdefghabcdefgh", "org", "Studio box", "10.0.0.7:3000", "Failed", _world.IdOf(Writer));
        await _world.SeedTaskAsync(_org, _dataset, "config", "cfg", "config", "Config node", null, "Failed", _world.IdOf(Writer));
    }

    [OneTimeTearDown]
    public void OneTimeTearDown() => _world.Dispose();

    private static string[] ActionsOf(NodeWorld.Reply list, string job) =>
        [.. list.Json.AsArray().Single(t => t!["taskId"]!.GetValue<string>() == job)!["actions"]!.AsArray().Select(a => a!.GetValue<string>())];

    [Test]
    public async Task TheRequester_IsOfferedRetry_EveryoneElseWhoMayTouchTheTaskIsNot_ForATaskOnASharedNode()
    {
        var own = await _world.GetAsync($"/orgs/{_org}/ds/{_dataset}/tasks", Writer);
        ActionsOf(own, "shared").ShouldContain("retry");

        // The users who may touch the task of another: the owner of the dataset and the administrators of the instance
        foreach (var user in new[] { Owner, InstanceAdmin })
        {
            var list = await _world.GetAsync($"/orgs/{_org}/ds/{_dataset}/tasks", user);
            list.Status.ShouldBe(200, user);
            var actions = ActionsOf(list, "shared");
            actions.ShouldNotContain("retry", user);
            // They keep what they could do: the rest is untouched
            actions.ShouldContain("delete", user);
            ActionsOf(list, "org").ShouldContain("retry", $"{user}: the rule is the shared node's only");
            ActionsOf(list, "config").ShouldContain("retry", user);
        }
    }

    [Test]
    public async Task TheActionsInTheStatusOfATask_FollowTheSameRule()
    {
        var own = await _world.GetAsync($"/orgs/{_org}/ds/{_dataset}/tasks/shared", Writer);
        var other = await _world.GetAsync($"/orgs/{_org}/ds/{_dataset}/tasks/shared", Owner);

        own.Status.ShouldBe(200, own.Text);
        own.Json["actions"]!.AsArray().Select(a => a!.GetValue<string>()).ShouldContain("retry");
        other.Json["actions"]!.AsArray().Select(a => a!.GetValue<string>()).ShouldNotContain("retry");
    }

    [Test]
    public async Task ARetryOfAnotherUser_IsForbiddenWithTheRequesterSentence_ByEveryoneWhoMayTouchTheTask()
    {
        foreach (var user in new[] { Owner, InstanceAdmin })
        {
            var reply = await _world.SendAsync(HttpMethod.Post, $"/orgs/{_org}/ds/{_dataset}/tasks/shared/retry", user);

            reply.Status.ShouldBe(403, $"{user}: {reply.Text}");
            reply.Json["detail"]!.GetValue<string>().ShouldBe(NodeSentences.RetryByRequester);
        }

        // A member who may not touch the task of another is refused before the node is looked at, as for every task
        var member = await _world.SendAsync(HttpMethod.Post, $"/orgs/{_org}/ds/{_dataset}/tasks/shared/retry", OrgAdmin);
        member.Status.ShouldBe(403);
        member.Json["detail"]!.GetValue<string>().ShouldNotBe(NodeSentences.RetryByRequester);
    }

    [Test]
    public async Task TheRequesterRetry_PassesTheRule_AndTheTasksOnOtherNodesAreRetriedByAdministratorsAsBefore()
    {
        // The seeded tasks have no job in the job store, so the retry ends there: what matters is that it got past the rule
        var own = await _world.SendAsync(HttpMethod.Post, $"/orgs/{_org}/ds/{_dataset}/tasks/shared/retry", Writer);
        var onOrgNode = await _world.SendAsync(HttpMethod.Post, $"/orgs/{_org}/ds/{_dataset}/tasks/org/retry", Owner);
        var onConfigNode = await _world.SendAsync(HttpMethod.Post, $"/orgs/{_org}/ds/{_dataset}/tasks/config/retry", InstanceAdmin);

        own.Status.ShouldNotBe(403, own.Text);
        onOrgNode.Status.ShouldNotBe(403, onOrgNode.Text);
        onConfigNode.Status.ShouldNotBe(403, onConfigNode.Text);
        (own.Text + onOrgNode.Text + onConfigNode.Text).ShouldNotContain(NodeSentences.RetryByRequester);
    }
}
