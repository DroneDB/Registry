using System;
using System.Collections.Generic;
using System.Linq;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Ports;
using Shouldly;

namespace Registry.Web.Test.Support;

/// <summary>
/// What a job monitor must answer about real jobs in each state, whichever the job storage: each storage has its own
/// reads, so the unit project runs them on the InMemory storage and the integration project on the MySQL one.
/// </summary>
public static class JobsMonitorScenarios
{
    private static BackgroundJobClient Client(JobStorage storage) => new(storage, new JobFilterCollection());

    private static RecurringJobManager Recurring(JobStorage storage) =>
        new(storage, new JobFilterProviderCollection(new JobFilterCollection()));

    /// <summary>The queues, the counts, the pages of a state, the servers and the running jobs.</summary>
    /// <param name="createdLongAgo">Makes the stored creation of a job days old, where the storage lets a test do so.</param>
    public static void TheWaitingAndTheRunningJobs(JobStorage storage, IJobsMonitor monitor,
        Action<string>? createdLongAgo = null)
    {
        var client = Client(storage);
        var recurring = Recurring(storage);
        var gate = MonitoredJobs.NewGate();
        recurring.AddOrUpdate("held", () => MonitoredJobs.Hold(gate), "0 0 1 1 *");
        using var server = MonitoredJobs.Server(storage, "box:jobs", 2, "default");
        try
        {
            var held = recurring.TriggerJob("held")!;
            MonitoredJobs.Reaches(storage, held, ProcessingState.StateName);

            string Queue(string queue) =>
                client.Create(() => MonitoredJobs.Say(null), new EnqueuedState(queue));

            // No server takes these queues, so their jobs stay
            var deleted = Queue("builds");
            client.Delete(deleted);
            MonitoredJobs.Tick();
            var first = Queue("builds");
            MonitoredJobs.Tick();
            var second = Queue("builds");
            // A task that failed and is retried long after it was created: it waits since the retry
            var retried = client.Create(() => MonitoredJobs.Say(null), new FailedState(new TimeoutException()));
            createdLongAgo?.Invoke(retried);
            MonitoredJobs.Tick();
            var beforeRetry = DateTime.UtcNow;
            client.ChangeState(retried, new EnqueuedState("tasks"));
            client.Create(() => MonitoredJobs.Say(null), new WaitingState());
            client.Create(() => MonitoredJobs.Say(null), new RawIndexingState([]));
            client.Schedule(() => MonitoredJobs.Say(null), TimeSpan.FromDays(1));

            var queues = monitor.Queues().ToDictionary(q => q.Queue);
            queues.Keys.ShouldBe(["builds", "tasks"], ignoreOrder: true, "no running or waiting task is in a queue");
            queues["builds"].Enqueued.ShouldBe(2, "the deleted job does not wait");
            // The job that entered the queue first, not the one deleted before it
            queues["builds"].OldestEnqueuedAt!.Value.ShouldBe(monitor.Job(first)!.Summary.StateAt!.Value,
                TimeSpan.FromMilliseconds(5));
            queues["tasks"].Enqueued.ShouldBe(1);
            queues["tasks"].OldestEnqueuedAt!.Value.ShouldBeGreaterThanOrEqualTo(beforeRetry.AddMilliseconds(-5));

            monitor.StateCounts("Enqueued", "Processing", "Scheduled", "Failed")
                .ShouldBe(new Dictionary<string, long> { ["Enqueued"] = 3, ["Processing"] = 1, ["Scheduled"] = 1 },
                    ignoreOrder: true);

            // Newest state change first, over all the queues
            var enqueued = monitor.JobsInState("Enqueued", 0, 2);
            enqueued.Select(j => j.Id).ShouldBe([retried, second]);
            enqueued.Select(j => j.Queue).ShouldBe(["tasks", "builds"]);
            monitor.JobsInState("Enqueued", 2, 2).Select(j => j.Id).ShouldBe([first]);

            var facts = monitor.Servers().ShouldHaveSingleItem();
            (facts.Machine, facts.Kind, facts.Workers).ShouldBe(("box", "jobs", 2));
            facts.Queues.ShouldBe(["default"]);
            facts.HeartbeatAt.ShouldNotBeNull();

            var running = monitor.Processing().ShouldHaveSingleItem();
            (running.Id, running.ServerId, running.RecurringJobId, running.Method, running.Queue)
                .ShouldBe((held, facts.Name, "held", "MonitoredJobs.Hold", "default"));
            running.StartedAt.ShouldNotBeNull();
            running.Job!.Args.ShouldBe([gate]);
            monitor.Recurring(["held"]).Single().Outcome.ShouldBe(RecurringRunOutcome.Running);
        }
        finally
        {
            MonitoredJobs.Open(gate);
        }
    }

    /// <summary>
    /// The details of jobs that ran (history, failure, console lines and how long they stay) and of a task as the
    /// Registry submits it.
    /// </summary>
    public static void TheJobsThatRan(JobStorage storage, IJobsMonitor monitor)
    {
        var client = Client(storage);
        using var server = MonitoredJobs.Server(storage, "box:jobs", 2, "default");
        var before = DateTime.UtcNow;
        var done = client.Enqueue(() => MonitoredJobs.Say(null));
        var failed = client.Enqueue(() => MonitoredJobs.Fail(null));
        var retried = client.Enqueue(() => MonitoredJobs.FailAndRetry());
        MonitoredJobs.Reaches(storage, done, SucceededState.StateName);
        MonitoredJobs.Reaches(storage, failed, FailedState.StateName);
        MonitoredJobs.Reaches(storage, retried, ScheduledState.StateName);

        var record = monitor.Job(failed)!;
        record.History.Select(s => s.State).ShouldBe(["Enqueued", "Processing", "Failed"]);
        record.CreatedAt.ShouldNotBeNull();
        record.ExpireAt.ShouldBeNull();
        (record.Summary.State, record.Summary.Queue, record.Summary.Error)
            .ShouldBe(("Failed", "default", "the disk is full"));
        record.Summary.ServerId.ShouldNotBeNull().ShouldStartWith("box:jobs:");
        record.Summary.Duration.ShouldNotBeNull();
        record.Failure!.Type.ShouldBe(typeof(InvalidOperationException).FullName);
        record.Failure.StackTrace.ShouldNotBeNull().ShouldContain(nameof(MonitoredJobs.Fail));
        var line = monitor.Console(record, 10).ShouldHaveSingleItem();
        line.Text.ShouldBe("about to fail");
        // The storage keeps milliseconds
        line.At.ShouldBeInRange(before.AddMilliseconds(-5), DateTime.UtcNow.AddMilliseconds(5));

        var succeeded = monitor.Job(done)!;
        monitor.Console(succeeded, 10).Select(l => l.Text).ShouldBe(["first line", new string('x', 400)]);
        succeeded.Failure.ShouldBeNull();
        (succeeded.ExpireAt!.Value - succeeded.Summary.StateAt!.Value).ShouldBe(monitor.Retention().Succeeded!.Value,
            TimeSpan.FromMinutes(1));

        // Of several runs, only the newest lines, in the order they were written
        client.Requeue(done).ShouldBeTrue();
        MonitoredJobs.Until(() => monitor.Job(done)!.History.Count(s => s.State == "Succeeded") == 2, "it ran again");
        monitor.Console(monitor.Job(done)!, 3).Select(l => l.Text)
            .ShouldBe([new string('x', 400), "first line", new string('x', 400)]);

        var waiting = monitor.Job(retried)!;
        waiting.Summary.Error.ShouldNotBeNull().ShouldContain("the server is busy");
        waiting.Failure!.Message.ShouldBe("the server is busy");

        var list = monitor.JobsInState("Failed", 0, 10).ShouldHaveSingleItem();
        (list.Id, list.Error, list.Method).ShouldBe((failed, "the disk is full", "MonitoredJobs.Fail"));
        list.Duration.ShouldNotBeNull();
        monitor.JobsInState("Succeeded", 0, 10).ShouldHaveSingleItem().Duration.ShouldNotBeNull();

        // The enqueuer of the Registry writes the job parameters of the Registry as plain text, unlike Hangfire its own:
        // a slug of digits and an id that reads as a boolean stay the text they are
        using var registry = new UserSlotsEnv(storage: storage);
        var task = registry.Submit(user: "true", tool: "build", org: "acme", ds: "123");

        var submitted = monitor.Job(task)!;
        submitted.Origin.ShouldBe(new JobOrigin("acme", "123", "true"));
        submitted.Summary.Queue.ShouldBe("tasks");
    }
}
