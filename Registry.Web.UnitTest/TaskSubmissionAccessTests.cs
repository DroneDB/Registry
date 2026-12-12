using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Managers;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The access check of a task submit (<see cref="TaskSubmission"/>) on the real access resolver: it comes before what the
/// configuration allows of the tool, so that the refusal of a deactivated account is always the end of its session.
/// </summary>
[TestFixture]
public class TaskSubmissionAccessTests
{
    private const string Org = "org";
    private const string Ds = "ds";
    private const string ToolId = "raster-export";

    private Mock<IAuthManager> _auth = null!;
    private Mock<IHeavyToolGating> _gating = null!;
    private Mock<IHeavyToolRegistry> _tools = null!;
    private Mock<IHeavyTool> _tool = null!;
    private RecordingLogger<DatasetAccessResolver> _log = null!;
    private TaskSubmission _submission = null!;

    [SetUp]
    public void SetUp()
    {
        _auth = new Mock<IAuthManager>();
        _gating = new Mock<IHeavyToolGating>();
        _gating.Setup(g => g.EvaluateAsync(ToolId, Org)).ReturnsAsync(new HeavyToolState(true, false, null));

        _tool = new Mock<IHeavyTool>();
        _tool.SetupGet(t => t.Id).Returns(ToolId);
        _tool.SetupGet(t => t.Version).Returns("1");
        _tool.SetupGet(t => t.RequiredAccess).Returns(HeavyToolPermission.Read);
        _tools = new Mock<IHeavyToolRegistry>();
        _tools.Setup(r => r.Resolve(ToolId, It.IsAny<string?>())).Returns(_tool.Object);

        var datasets = new Mock<IDatasetResolver>();
        datasets.Setup(d => d.GetDatasetAsync(Org, Ds, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dataset { Slug = Ds, InternalRef = Guid.NewGuid(), Organization = new Organization { Slug = Org } });
        _log = new RecordingLogger<DatasetAccessResolver>();
        var access = new DatasetAccessResolver(datasets.Object, _auth.Object, Mock.Of<IDdbManager>(), TestPaths.Policy,
            _log);

        _submission = new TaskSubmission(_tools.Object, _gating.Object, access,
            new CurrentUserTaskSubmitter(Mock.Of<IHeavyTaskRunner>(), _auth.Object, Mock.Of<IHttpContextAccessor>()));
    }

    private Task SubmitAsync() => _submission.SubmitAsync(Org, Ds,
        new SubmitTaskRequestDto { ToolId = ToolId, Params = JsonSerializer.SerializeToElement(new { }) });

    [Test]
    public async Task ADeactivatedAccount_SubmittingAHiddenTool_IsToldItsSessionHasEnded()
    {
        _auth.Setup(a => a.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>())).ReturnsAsync(false);
        _auth.Setup(a => a.IsCurrentUserDeactivated()).ReturnsAsync(true);

        await Should.ThrowAsync<SessionEndedException>(SubmitAsync);
    }

    [Test]
    public async Task AUserWithAccess_SubmittingAHiddenTool_IsToldTheToolIsNotAvailable()
    {
        _auth.Setup(a => a.RequestAccess(It.IsAny<Dataset>(), It.IsAny<AccessType>())).ReturnsAsync(true);

        var ex = await Should.ThrowAsync<ForbiddenException>(SubmitAsync);

        ex.ShouldNotBeOfType<SessionEndedException>();
        ex.Message.ShouldBe($"Tool '{ToolId}' is not available.");
    }

    /// <summary>
    /// A tool that is the surface of a row of the permission matrix (the import from a URL is an upload) is submitted
    /// under that row: its refusal is the refusal of the row, logged with it.
    /// </summary>
    [Test]
    public async Task ATool_ThatNamesARowOfTheMatrix_IsSubmittedUnderThatRow()
    {
        _tool.SetupGet(t => t.RequiredAccess).Returns(HeavyToolPermission.Write);
        _tool.SetupGet(t => t.SubmitAction).Returns(PermissionMatrix.EntryUpload);
        _auth.Setup(a => a.RequestAccess(It.IsAny<Dataset>(), AccessType.Write)).ReturnsAsync(false);

        await Should.ThrowAsync<ForbiddenException>(SubmitAsync);

        _log.Entries.ShouldContain(e => e.Message.StartsWith("Refused entry.upload", StringComparison.Ordinal));
    }
}
