using System;
using System.Linq;
using System.Reflection;
using Hangfire;
using Registry.Ports.DroneDB;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Jobs;

/// <summary>
/// Base of the job classes that work on datasets: their one retry policy. Transient DroneDB
/// contention (the index or the build lock is busy, libddb reports a retryable failure such as
/// low disk or a tool idle timeout, or the pending coordinator lock is held) gets a backoff
/// chain; anything else fails fast without burning worker slots. Hangfire reads a job's filters
/// from its class (inherited) and its method; a method attribute overrides this one
/// (<see cref="DdbJobs.Build"/>).
/// </summary>
[AutomaticRetry(Attempts = DdbRetryPolicy.Attempts,
    DelaysInSeconds = [DdbRetryPolicy.Delay1, DdbRetryPolicy.Delay2, DdbRetryPolicy.Delay3, DdbRetryPolicy.Delay4,
        DdbRetryPolicy.Delay5],
    OnAttemptsExceeded = AttemptsExceededAction.Fail,
    OnlyOn = [typeof(DdbBusyException), typeof(DdbBuildInProgressException), typeof(DdbRetryableException),
        typeof(PendingBuildCoordinatorContentionException)])]
public abstract class DdbRetriedJob
{
    private static readonly AutomaticRetryAttribute Policy =
        typeof(DdbRetriedJob).GetCustomAttribute<AutomaticRetryAttribute>(inherit: false)!;

    /// <summary>
    /// Whether the retry policy of these jobs runs a job again after <paramref name="error"/>, the attempts left aside:
    /// the work a job does can let such a failure end the job, for the job to run again.
    /// </summary>
    public static bool IsRetried(Exception error) => Retries(Policy, error);

    /// <summary>Whether <paramref name="policy"/> runs a job again after <paramref name="error"/>, the attempts left aside.</summary>
    internal static bool Retries(AutomaticRetryAttribute policy, Exception error) =>
        policy.Attempts > 0 &&
        (policy.OnlyOn is not { Length: > 0 } onlyOn || onlyOn.Any(type => type.IsInstanceOfType(error)));
}
