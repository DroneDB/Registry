using System;
using System.Threading;
using Hangfire.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Web.Data;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;

namespace Registry.Web.Filters;

/// <summary>
/// Hangfire server filter that captures the console output of build/maintenance
/// jobs (<see cref="DdbJobKind.Build"/>, <see cref="DdbJobKind.RebuildInBackground"/>, <see cref="DdbJobKind.BuildPending"/>,
/// <see cref="DdbJobKind.Cleanup"/>, <see cref="DdbJobKind.MaskBorders"/>) into a per-job <see cref="LogRingBuffer"/> and persists it to
/// <c>JobIndex.LogTailJson</c> when the job finishes. This makes the Task
/// History "View log" dialog show build logs the same way it already shows
/// heavy-task logs (which persist their own tail via HangfireProgressSink).
/// </summary>
public sealed class BuildLogCaptureFilter(
    IServiceScopeFactory scopes,
    ILogger<BuildLogCaptureFilter> log) : IServerFilter
{
    /// <summary>Key under which the active job's log buffer is stored in <c>PerformContext.Items</c>.</summary>
    public const string BufferKey = "JobLogBuffer";

    public void OnPerforming(PerformingContext context)
    {
        if (DdbJobDescriptor.Of(context.BackgroundJob?.Job) is not { Kind: not DdbJobKind.GenerateThumbnail })
            return;

        // The job retrieves this buffer from context.Items and appends each
        // console line to it; we flush it to the JobIndex when the job ends.
        context.Items[BufferKey] = ContinuedLog(context.BackgroundJob!.Id);
    }

    // The buffer continues the log the job index stored for the job: the lines of a lost run and the note of its loss
    // (LostRun), or of an attempt that runs again. One that cannot be read starts empty, as the log is best-effort
    private LogRingBuffer ContinuedLog(string jobId) =>
        BestEffort.Get(() => scopes.RunAsync<RegistryContext, LogRingBuffer>(db => LogRingBuffer.ContinuingAsync(db,
                jobId, LogRingBuffer.DefaultMaxLines, LogRingBuffer.DefaultMaxBytes, CancellationToken.None))
            .GetAwaiter().GetResult(), ex =>
        {
            log.LogDebug(ex, "BuildLogCaptureFilter: cannot read the stored log of job {JobId}", jobId);
            return new LogRingBuffer();
        });

    public void OnPerformed(PerformedContext context)
    {
        if (!context.Items.TryGetValue(BufferKey, out var raw) || raw is not LogRingBuffer buffer)
            return;

        try
        {
            var jobId = context.BackgroundJob?.Id;
            if (string.IsNullOrEmpty(jobId))
                return;

            string logTailJson;
            lock (buffer)
                logTailJson = buffer.ToJson();

            using var scope = scopes.CreateScope();
            var writer = scope.ServiceProvider.GetRequiredService<IJobIndexWriter>();
            writer.UpdateProgressAsync(jobId, null, null, logTailJson, DateTime.UtcNow)
                .GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            // Logging is best-effort; never let it affect job completion.
            log.LogDebug(ex, "BuildLogCaptureFilter: failed to persist log tail for job {JobId}",
                context.BackgroundJob?.Id);
        }
    }
}
