using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity.Models;
using Registry.Web.Models;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Managers;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.Ports;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The retry rule of a task on a shared-token node as the retry itself and the actions of a task apply it: only the user who
/// started it retries it (the node runs on their token), the refusal comes before the submit checks and requeues nothing,
/// and a task on any other node, or on none, is retried as it always was.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~SharedNodeRetryTests"
/// </summary>
[TestFixture]
public sealed class SharedNodeRetryTests
{
    private const string Org = "acme";
    private const string Ds = "survey";
    private const string JobId = "failed-photogrammetry";

    private Mock<IBackgroundJobsProcessor> _processor = null!;
    private Mock<IHeavyTaskRunner> _runner = null!;
    private List<HeavyTaskSubmitRequest> _checked = null!;

    private TaskRetry Retry(string caller, string? nodeSource, string taskOwner = "alice")
    {
        var job = new JobIndex
        {
            JobId = JobId, OrgSlug = Org, DsSlug = Ds, ToolId = "photogrammetry", ToolVersion = "2", CurrentState = "Failed",
            UserId = taskOwner, NodeSource = nodeSource
        };
        var index = new Mock<IJobIndexQuery>();
        index.Setup(q => q.GetByJobIdAsync(Org, Ds, JobId, It.IsAny<CancellationToken>())).ReturnsAsync(job);

        var request = new HeavyToolRequest("photogrammetry", "2", Org, Ds, null,
            JsonSerializer.SerializeToElement(new { nodeId = "Lightning", destPath = "results" }));
        _processor = new Mock<IBackgroundJobsProcessor>();
        _processor.Setup(p => p.GetStoredJob(JobId)).Returns(new StoredJob(typeof(HeavyTaskJobWrapper), nameof(HeavyTaskJobWrapper.Run),
            ["photogrammetry", "2", JsonSerializer.Serialize(request), null, CancellationToken.None]));
        var live = JobStatus.Failed;
        _processor.Setup(p => p.GetJobStatus(JobId)).Returns(() => live);
        _processor.Setup(p => p.Requeue(JobId)).Returns(() =>
        {
            live = JobStatus.Enqueued;
            return true;
        });

        _checked = [];
        _runner = new Mock<IHeavyTaskRunner>();
        _runner.Setup(r => r.CheckSubmitAsync(It.IsAny<HeavyTaskSubmitRequest>(),
                It.IsAny<Func<HeavyTaskAdmission, CancellationToken, Task<string>>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns<HeavyTaskSubmitRequest, Func<HeavyTaskAdmission, CancellationToken, Task<string>>, string?, CancellationToken>(
                async (submit, enqueue, _, ct) =>
                {
                    _checked.Add(submit);
                    return new HeavyTaskSubmitResult(await enqueue(null!, ct), submit.ToolId, "2", false, null);
                });

        var dataset = new Dataset { Slug = Ds, InternalRef = Guid.NewGuid() };
        var access = new Mock<IDatasetAccessResolver>();
        access.Setup(a => a.ResolveAsync(Org, Ds, It.IsAny<AccessType>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new DatasetAccess(dataset, Mock.Of<IDDB>));
        // The caller owns the dataset (or administers the instance), so they may touch the task of another user
        var auth = new Mock<IAuthManager>();
        auth.Setup(a => a.GetCurrentUser()).ReturnsAsync(new User { Id = caller });
        auth.Setup(a => a.IsOwnerOrAdmin(It.IsAny<Dataset>())).ReturnsAsync(true);
        var records = new Mock<ITaskWriteRecordStore>();
        records.Setup(r => r.ReadAsync(JobId, It.IsAny<CancellationToken>())).ReturnsAsync((TaskWriteRecord?)null);

        return new TaskRetry(new TaskAuthorizer(access.Object, index.Object, auth.Object), _processor.Object,
            new Mock<IJobIndexWriter>().Object, records.Object, NullLogger<TaskRetry>.Instance, _runner.Object);
    }

    [Test]
    public async Task ARetryOfAnotherUser_IsForbiddenWithTheRequesterSentence_BeforeAnySubmitCheck_AndRequeuesNothing()
    {
        var ex = await Should.ThrowAsync<ForbiddenException>(() => Retry("bob", NodeSources.Shared).RetryAsync(Org, Ds, JobId));

        ex.StatusCode.ShouldBe(403);
        ex.Message.ShouldBe("Only the user who started this task can retry it: it runs on their own token.");
        _checked.ShouldBeEmpty();
        _processor.Verify(p => p.Requeue(It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task TheRequesterRetry_RunsTheSubmitChecksForTheirOwnUserId_AndRequeuesTheJob()
    {
        (await Retry("alice", NodeSources.Shared).RetryAsync(Org, Ds, JobId)).ShouldBeTrue();

        // The checks resolve the node with the token of the user the task belongs to
        _checked.ShouldHaveSingleItem().UserId.ShouldBe("alice");
        _processor.Verify(p => p.Requeue(JobId), Times.Once);
    }

    [TestCase(NodeSources.Org)]
    [TestCase(NodeSources.Config)]
    [TestCase(null)]
    public async Task ATaskOnAnyOtherNode_OrOnNone_IsRetriedByWhoeverMayTouchIt(string? source)
    {
        (await Retry("bob", source).RetryAsync(Org, Ds, JobId)).ShouldBeTrue();

        _checked.ShouldHaveSingleItem().UserId.ShouldBe("alice", "the task keeps its owner");
    }

    [TestCase(NodeSources.Shared, "alice", "alice", true)]
    [TestCase(NodeSources.Shared, "alice", "bob", false)]
    [TestCase(NodeSources.Shared, "alice", null, false)]
    [TestCase(NodeSources.Shared, null, "bob", false)]
    [TestCase(NodeSources.Org, "alice", "bob", true)]
    [TestCase(NodeSources.Config, "alice", null, true)]
    [TestCase(null, "alice", "bob", true)]
    public void TheRetryRule_IsOneFunction_ForTheActionAndTheRetry(string? source, string? taskUser, string? caller, bool allowed) =>
        TaskActions.MayRetryOnNode(source, taskUser, caller).ShouldBe(allowed);

    [Test]
    public void TheActionsOfAFailedTask_OfferRetryToTheRequesterAlone_WhenItRanOnASharedNode()
    {
        var requester = new TaskCaller("alice", OwnsDataset: false, CanWrite: true);
        var owner = new TaskCaller("bob", OwnsDataset: true, CanWrite: true);

        requester.ActionsOn("Failed", "alice", nodeSource: NodeSources.Shared).ShouldBe(["viewLog", "retry", "delete"]);
        owner.ActionsOn("Failed", "alice", nodeSource: NodeSources.Shared).ShouldBe(["viewLog", "delete"]);
        owner.ActionsOn("Failed", "alice", nodeSource: NodeSources.Org).ShouldBe(["viewLog", "retry", "delete"]);
        owner.ActionsOn("Failed", "alice").ShouldBe(["viewLog", "retry", "delete"]);
        // Nothing else of the actions depends on the node
        owner.ActionsOn("Processing", "alice", nodeSource: NodeSources.Shared).ShouldBe(["viewLog", "cancel"]);
        owner.ActionsOn("Succeeded", "alice", nodeSource: NodeSources.Shared).ShouldBe(["viewLog", "delete"]);
    }
}
