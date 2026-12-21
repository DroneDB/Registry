using System;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Web.Services.Jobs;

namespace Registry.Web.Filters;

/// <summary>
/// Fails a job that a worker takes again after its server failed while it ran (<see cref="LostRun"/>) once that happened
/// <see cref="LostRun.MaxCrashes"/> times. Without a limit, a job that takes more memory than the server has ends the
/// server, comes back one invisibility timeout later and ends it again, with every other job that runs there. A planned
/// stop does not count. The failure is an ordinary one: the task shows its reason, and a later build of the same content
/// is put off as after any failed build.
/// </summary>
public sealed class LostRunLimitFilter : JobFilterAttribute, IElectStateFilter
{
    private readonly ILogger<LostRunLimitFilter> _log;

    public LostRunLimitFilter(ILogger<LostRunLimitFilter> log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        // After the retry policies: they must not queue the job once more
        Order = int.MaxValue;
    }

    public void OnStateElection(ElectStateContext context)
    {
        if (!LostRun.Follows(context.CurrentState, context.CandidateState.Name))
            return;

        var jobId = context.BackgroundJob.Id;
        // 0 after a planned stop. The job runs when the count cannot be kept: that is no reason to fail it
        var crashes = BestEffort.Get(
            () => LostRun.EndedWithServerStop(LostRun.StopOf(context.Connection, jobId),
                LostRun.StartOf(context.Connection, jobId))
                ? 0
                : LostRun.CountCrash(context.Connection, jobId),
            ex =>
            {
                _log.LogWarning(ex, "Cannot count the runs of job {JobId} lost to a failure of its server", jobId);
                return 0;
            });
        if (crashes < LostRun.MaxCrashes)
            return;

        _log.LogError("Job {JobId} ({Job}) is not run again: its server failed {Crashes} times while it ran", jobId,
            context.BackgroundJob.Job?.ToString(), crashes);
        context.CandidateState = new FailedState(new ServerFailedWhileRunningException(crashes))
        {
            Reason = "The server failed each time this job ran"
        };
    }
}
