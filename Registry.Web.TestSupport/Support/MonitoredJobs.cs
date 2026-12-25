using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using Hangfire;
using Hangfire.Common;
using Hangfire.Console;
using Hangfire.Server;
using Hangfire.States;
using Shouldly;

namespace Registry.Web.Test.Support;

/// <summary>
/// Jobs that end in a chosen way, and a job server that runs them with the console and the retry filters, whatever
/// global filters the other tests left: what the tests of the job monitor run on both job storages.
/// </summary>
public static class MonitoredJobs
{
    private static readonly ConcurrentDictionary<string, ManualResetEventSlim> Gates = new();

    public static void Say(PerformContext? context)
    {
        context.WriteLine("first line");
        context.WriteLine(new string('x', 400));
    }

    [AutomaticRetry(Attempts = 0)]
    public static void Fail(PerformContext? context)
    {
        context.WriteLine("about to fail");
        throw new InvalidOperationException("the disk is full");
    }

    [AutomaticRetry(Attempts = 3, DelaysInSeconds = [3600])]
    public static void FailAndRetry() => throw new InvalidOperationException("the server is busy");

    /// <summary>Runs until its gate opens (or 30 s pass).</summary>
    public static void Hold(string gate) => Gates[gate].Wait(TimeSpan.FromSeconds(30));

    public static string NewGate()
    {
        var gate = Guid.NewGuid().ToString("N");
        Gates[gate] = new ManualResetEventSlim();
        return gate;
    }

    public static void Open(string gate) => Gates[gate].Set();

    /// <summary>A server of <paramref name="queues"/> that looks for due jobs ten times a second.</summary>
    public static BackgroundJobServer Server(JobStorage storage, string name, int workers, params string[] queues)
    {
        var filters = new JobFilterCollection();
        // Hangfire.Console keeps its server filter internal
        filters.Add(Activator.CreateInstance(
            typeof(ConsoleOptions).Assembly.GetType("Hangfire.Console.Server.ConsoleServerFilter", true)!,
            new ConsoleOptions())!);

        return new BackgroundJobServer(new BackgroundJobServerOptions
        {
            ServerName = name, WorkerCount = workers, Queues = queues, Activator = new JobActivator(),
            SchedulePollingInterval = TimeSpan.FromMilliseconds(100),
            FilterProvider = new JobFilterProviderCollection(filters, new JobFilterAttributeFilterProvider())
        }, storage);
    }

    /// <summary>Waits until the job is in <paramref name="state"/>.</summary>
    public static void Reaches(JobStorage storage, string jobId, string state) => Until(() =>
    {
        using var connection = storage.GetConnection();
        return connection.GetStateData(jobId)?.Name == state;
    }, $"job {jobId} is {state}");

    public static void Until(Func<bool> condition, string because) =>
        SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(30)).ShouldBeTrue(because);

    /// <summary>Returns once the clock has moved, so that what follows is later than what came before.</summary>
    public static void Tick()
    {
        var before = DateTime.UtcNow;
        SpinWait.SpinUntil(() => DateTime.UtcNow > before.AddMilliseconds(20));
    }
}
