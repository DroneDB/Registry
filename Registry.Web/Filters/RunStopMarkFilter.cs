using System;
using Hangfire.Server;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Web.Services.Jobs;

namespace Registry.Web.Filters;

/// <summary>
/// Marks the job of a run that its server's stop ended (<see cref="LostRun.MarkStop"/>), so that the run that takes its
/// place can tell a planned stop from a crash (<see cref="LostRun"/>). Every job: a stop ends the runs of all.
/// </summary>
public sealed class RunStopMarkFilter(ILogger<RunStopMarkFilter> log) : IServerFilter
{
    public void OnPerforming(PerformingContext context)
    {
    }

    public void OnPerformed(PerformedContext context)
    {
        if (!LostRun.EndedByServerStop(context))
            return;

        // A mark that cannot be written leaves the next run to take the loss for a crash
        BestEffort.Run(() => LostRun.MarkStop(context, DateTime.UtcNow),
            ex => log.LogWarning(ex, "Cannot mark that the stop of its server ended the run of job {JobId}",
                context.BackgroundJob?.Id));
    }
}
