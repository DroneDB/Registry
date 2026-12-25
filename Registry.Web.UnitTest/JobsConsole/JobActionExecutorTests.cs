using System;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Common;
using Hangfire.InMemory;
using Hangfire.States;
using Moq;
using NUnit.Framework;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.JobsConsole;

[TestFixture]
public class JobActionExecutorTests
{
    [Test]
    public async Task ASystemJobAWorkerTookMeanwhile_IsNotDeleted()
    {
        using var storage = new InMemoryStorage();
        var client = new BackgroundJobClient(storage, new JobFilterCollection());
        var job = client.Create(() => Console.WriteLine(), new WorkerState());
        // Read just before the worker took it
        var seen = new MonitoredJob(job, null, "Console.WriteLine", EnqueuedState.StateName, null, null, null, null,
            null, null, null, null);
        var monitor = new Mock<IJobsMonitor>();
        monitor.Setup(m => m.Job(job)).Returns(new JobRecord(seen, null, null, new JobOrigin(), [], null, null, []));
        var executor = new JobActionExecutor(Mock.Of<IJobIndexQuery>(), null!, null!, null!, monitor.Object, client);

        var refusal = await executor.RunAsync(JobActionNames.Delete, job);

        refusal.ShouldBe(JobActionExecutor.MovedMessage);
        using var connection = storage.GetConnection();
        connection.GetStateData(job).Name.ShouldBe(ProcessingState.StateName);
    }
}
