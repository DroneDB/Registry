using System;
using Hangfire.States;
using Hangfire.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Web.Filters;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// Updates the JobIndex on every state change (Processing, Succeeded, Failed, Deleted, Scheduled, etc.). The start of a
/// run that takes the place of a lost one (<see cref="LostRun"/>) keeps the task's first start and notes the loss in its
/// log; the server log says it once, as a normal outcome when a stop of the server ended the lost run and as a warning
/// otherwise (a crash, or a stop that did not wait for the run).
/// </summary>
public sealed class JobIndexStateFilter(IServiceScopeFactory scopes, ILogger<JobIndexStateFilter> log) : IApplyStateFilter
{
    public void OnStateApplied(ApplyStateContext context, IWriteOnlyTransaction transaction) =>
        StateFilterGuard.Run(log, context, "updating the job index", () =>
        {
            using var scope = scopes.CreateScope();
            var writer = scope.ServiceProvider.GetRequiredService<IJobIndexWriter>();
            var jobId = context.BackgroundJob.Id;
            if (!LostRun.Follows(context.OldStateName, context.NewState.Name))
            {
                var change = context.NewState is EnqueuedState enqueued
                    ? writer.MarkEnqueuedAsync(jobId, enqueued.Queue, DateTime.UtcNow)
                    : writer.UpdateStateAsync(jobId, context.NewState.Name, DateTime.UtcNow);
                change.GetAwaiter().GetResult();
                // No run of the job is there to say why it failed
                if (context.NewState is FailedState { Exception: ServerFailedWhileRunningException failure })
                    writer.UpdateErrorAsync(jobId, failure.GetType().Name, failure.Message).GetAwaiter().GetResult();
                return;
            }

            var lostRunStart = writer.StartAfterLostRunAsync(jobId, DateTime.UtcNow).GetAwaiter().GetResult();
            LogLostRun(context, jobId, lostRunStart);
        });

    private void LogLostRun(ApplyStateContext context, string jobId, DateTime? lostRunStart)
    {
        var stoppedAt = BestEffort.Get(() => LostRun.StopOf(context.Connection, jobId), ex =>
        {
            log.LogDebug(ex, "Cannot read whether a stop of its server ended the last run of job {JobId}", jobId);
            return null;
        });

        if (LostRun.EndedWithServerStop(stoppedAt, lostRunStart))
            log.LogInformation("Job {JobId} runs again from the start: its server stopped while it ran", jobId);
        else
            log.LogWarning("Job {JobId} runs again from the start: its last run was lost without a stop of its " +
                           "server (the server failed, or its stop did not wait for the run)", jobId);
    }

    public void OnStateUnapplied(ApplyStateContext context, IWriteOnlyTransaction transaction)
    {
        // Not needed: we only care about the new state being applied
        log.LogDebug("JobIndexStateFilter.OnStateUnapplied: job {JobId} state unapplied to {NewState}",
            context.BackgroundJob?.Id,
            context.NewState?.Name ?? "<null>");
        
    }
}