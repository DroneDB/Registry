using System;
using System.Collections.Concurrent;
using System.Threading;
using Hangfire;
using Hangfire.Common;
using Hangfire.InMemory;
using Hangfire.States;
using NUnit.Framework;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Services.Ports;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The workers of a queue as the job store lists them (<see cref="HangfireLiveJobServers.WorkersOf"/>): those of the live
/// servers that take the queue, and of them the ones that run a job, on real job servers over the in-memory storage.
/// </summary>
[TestFixture]
public class HangfireLiveJobServersTests
{
    private static readonly ConcurrentDictionary<string, ManualResetEventSlim> Gates = new();

    /// <summary>A job that runs until its gate opens (or 30 s pass).</summary>
    public static void Hold(string gate) => Gates[gate].Wait(TimeSpan.FromSeconds(30));

    private static BackgroundJobServer Server(JobStorage storage, string name, int workers, params string[] queues) =>
        new(new BackgroundJobServerOptions
        {
            ServerName = name, WorkerCount = workers, Queues = queues,
            // Its own activator and no filter: the global ones may be those of a host another test disposed
            Activator = new JobActivator(), FilterProvider = new JobFilterCollection()
        }, storage);

    private static void Until(Func<bool> condition, string because) =>
        SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(30)).ShouldBeTrue(because);

    [Test]
    public void TheWorkersOfAQueue_AreThoseOfTheServersThatTakeIt_AndTheBusyOnesRunOneOfTheirJobs()
    {
        var gate = Guid.NewGuid().ToString("N");
        Gates[gate] = new ManualResetEventSlim();
        using var storage = new InMemoryStorage();
        var client = new BackgroundJobClient(storage, new JobFilterCollection());
        var servers = new HangfireLiveJobServers(new HangfireJobsMonitor(storage));
        using var builds = Server(storage, "test:builds", 2, "builds");
        using var light = Server(storage, "test:jobs", 3, "tasks", "default");
        try
        {
            Until(() => servers.WorkersOf("builds").Total == 2 && servers.WorkersOf("default").Total == 3,
                "both servers are listed");
            servers.WorkersOf("builds").ShouldBe(new QueueWorkers(2, 0));
            servers.WorkersOf("tasks").ShouldBe(new QueueWorkers(3, 0));
            servers.WorkersOf("rebuilds").ShouldBe(new QueueWorkers(0, 0), "no server takes it");
            servers.WorkersOf("rebuilds").AllBusy.ShouldBeFalse("with no worker a job waits behind no job");

            // One build runs, and a job of another queue: one worker of the builds queue is still free
            client.Create(() => Hold(gate), new EnqueuedState("builds"));
            client.Create(() => Hold(gate), new EnqueuedState("default"));
            Until(() => servers.WorkersOf("builds").Busy == 1 && servers.WorkersOf("default").Busy == 1,
                "the two jobs run");
            servers.WorkersOf("builds").ShouldBe(new QueueWorkers(2, 1));
            servers.WorkersOf("builds").AllBusy.ShouldBeFalse();

            client.Create(() => Hold(gate), new EnqueuedState("builds"));
            Until(() => servers.WorkersOf("builds").Busy == 2, "the second build runs");
            servers.WorkersOf("builds").AllBusy.ShouldBeTrue();
            servers.WorkersOf("default").ShouldBe(new QueueWorkers(3, 1));
        }
        finally
        {
            Gates[gate].Set();
        }

        Until(() => servers.WorkersOf("builds").Busy == 0, "the builds end");
    }
}
