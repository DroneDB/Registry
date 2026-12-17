using System;
using System.Linq.Expressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test;

[TestFixture]
public class SystemTaskSubmitterTest
{
    private static readonly string[] Bands = ["b1.tif", "b2.tif"];

    private Mock<IHeavyTool> _tool = null!;
    private Mock<IHeavyToolRegistry> _registry = null!;
    private Mock<IBackgroundJobsProcessor> _processor = null!;
    private IndexPayload? _payload;

    [SetUp]
    public void Setup()
    {
        _tool = new Mock<IHeavyTool>();
        _tool.SetupGet(t => t.Id).Returns("rescan-index");
        _tool.SetupGet(t => t.Version).Returns("1");
        _tool.SetupGet(t => t.InputSchema).Returns(JsonDocument.Parse(
            """{"type":"object","properties":{"extensions":{"type":"string"}},"additionalProperties":false}"""));
        _tool.Setup(t => t.ValidateAsync(It.IsAny<HeavyToolRequest>(), It.IsAny<IHeavyToolValidationContext>(),
            It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        _registry = new Mock<IHeavyToolRegistry>();
        _registry.Setup(r => r.Resolve("rescan-index", null)).Returns(_tool.Object);

        _payload = null;
        _processor = new Mock<IBackgroundJobsProcessor>();
        _processor
            .Setup(p => p.EnqueueIndexed(It.IsAny<Expression<Func<HeavyTaskJobWrapper, Task>>>(), It.IsAny<IndexPayload>()))
            .Callback<Expression<Func<HeavyTaskJobWrapper, Task>>, IndexPayload>((_, p) => _payload = p)
            .Returns("task-1");
    }

    [Test]
    public async Task SubmitAsync_ValidatesAndEnqueuesAttributedTask()
    {
        var prms = JsonSerializer.SerializeToElement(new { extensions = "dwg" });

        var id = await CreateSubmitter().SubmitAsync("rescan-index", "org", "ds", Mock.Of<IDDB>(), null, prms, "admin");

        id.ShouldBe("task-1");
        _tool.Verify(t => t.ValidateAsync(It.Is<HeavyToolRequest>(r => r.OrgSlug == "org" && r.DsSlug == "ds"),
            It.IsAny<IHeavyToolValidationContext>(), It.IsAny<CancellationToken>()), Times.Once);
        _payload.ShouldNotBeNull();
        _payload.Queue.ShouldBe(JobQueues.Tasks);
        _payload.ToolId.ShouldBe("rescan-index");
        _payload.UserId.ShouldBe("admin");
        _payload.RequestHash.ShouldBe(HeavyTaskRequestHash.Compute("rescan-index", "1", null, null, prms));
    }

    /// <summary>
    /// A task whose tool keeps a write record (it adds dataset files, or commits its result as a rescan does) is queued
    /// with an open one, so a cancel always finds it; any other task is queued without.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task SubmitAsync_QueuesTheTaskWithAWriteRecord_WhenItsToolHasOne(bool hasWriteRecord)
    {
        _tool.SetupGet(t => t.HasWriteRecord).Returns(hasWriteRecord);

        await CreateSubmitter().SubmitAsync("rescan-index", "org", "ds", Mock.Of<IDDB>(), null,
            JsonSerializer.SerializeToElement(new { }), "admin");

        _payload.ShouldNotBeNull();
        _payload.WriteRecordJson.ShouldBe(hasWriteRecord ? new TaskWriteRecord().ToJson() : null);
    }

    // A request the tool's validation refuses, or one with a parameter the tool's schema does not declare (refused
    // before the validation), is not queued
    [TestCase("{}", typeof(ArgumentException))]
    [TestCase("""{"threads":64}""", typeof(InvalidFieldException))]
    public async Task SubmitAsync_InvalidRequest_EnqueuesNothing(string prms, Type refusal)
    {
        _tool.Setup(t => t.ValidateAsync(It.IsAny<HeavyToolRequest>(), It.IsAny<IHeavyToolValidationContext>(),
            It.IsAny<CancellationToken>())).ThrowsAsync(new ArgumentException("bad"));

        var ex = await Should.ThrowAsync<Exception>(() => CreateSubmitter().SubmitAsync("rescan-index", "org", "ds",
            Mock.Of<IDDB>(), null, JsonDocument.Parse(prms).RootElement, null));

        ex.ShouldBeOfType(refusal);
        _payload.ShouldBeNull();
    }

    [Test]
    public async Task SubmitAsync_UnknownTool_Throws()
    {
        await Should.ThrowAsync<HeavyToolNotFoundException>(() => CreateSubmitter().SubmitAsync("nope", "org", "ds",
            Mock.Of<IDDB>(), null, JsonSerializer.SerializeToElement(new { }), null));
    }

    [Test]
    public async Task SubmitAsync_StoresTheOutputPathsAndTheLabelOfTheTool()
    {
        var merge = new Registry.Web.Services.HeavyTasks.Tools.MergeMultispectralTool(Support.TestPaths.Policy,
            new Registry.Adapters.FileSystem());
        _registry.Setup(r => r.Resolve("merge-multispectral", null)).Returns(merge);
        var prms = JsonSerializer.SerializeToElement(new { paths = Bands, outputPath = "m.tif" });

        await CreateSubmitter().SubmitAsync("merge-multispectral", "org", "ds", Mock.Of<IDDB>(), null, prms);

        _payload.ShouldNotBeNull();
        _payload.OutputPathsJson.ShouldBe("[\"m.tif\"]");
        _payload.TargetLabel.ShouldBe("→ m.tif");
    }

    [Test]
    public async Task SubmitAsync_OfAToolThatDeclaresNoOutput_StoresNone()
    {
        await CreateSubmitter().SubmitAsync("rescan-index", "org", "ds", Mock.Of<IDDB>(), null,
            JsonSerializer.SerializeToElement(new { }), null);

        _payload.ShouldNotBeNull();
        _payload.OutputPathsJson.ShouldBeNull();
        _payload.TargetLabel.ShouldBeNull();
    }

    private SystemTaskSubmitter CreateSubmitter() =>
        new(_registry.Object, _processor.Object, NullLogger<SystemTaskSubmitter>.Instance);
}
