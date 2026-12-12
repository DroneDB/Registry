using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.HeavyTasks.Adapters;

/// <summary>
/// Quota and concurrency guard evaluated before enqueueing a heavy task. First failure wins.
/// Every concurrency limit counts only the active tasks of users (<see cref="UserTasks"/>).
/// </summary>
public sealed class HeavyTaskQuota
{
    private readonly IJobIndexQuery _query;
    private readonly ProcessingPlatformSettings _settings;

    public HeavyTaskQuota(IJobIndexQuery query, IOptions<ProcessingPlatformSettings> settings)
    {
        _query = query;
        _settings = settings.Value;
    }

    // The bound of the tasks a user has on nodes users define: its own setting, or else the number of tasks the user runs at
    // once. At least one: a limit of 0 would refuse every task
    private int UserNodeTaskLimit =>
        Math.Max(1, _settings.MaxConcurrentTasksOnUserDefinedNodes ?? _settings.MaxConcurrentTasksPerUser);

    /// <param name="request">The submit (or the retry of a failed task) being admitted.</param>
    /// <param name="plan">What the tool plans for the request.</param>
    /// <param name="node">The processing node the task runs on, when the tool runs on one: a task on a node users define is
    /// also bounded by <see cref="ProcessingPlatformSettings.MaxConcurrentTasksOnUserDefinedNodes"/>.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<HeavyTaskQuotaResult> EvaluateAsync(
        HeavyTaskSubmitRequest request, HeavyToolPlan plan, TaskNode? node = null, CancellationToken ct = default)
    {
        // 1. Estimated output size (413).
        if (plan.EstimatedOutputBytes is { } est && est > _settings.MaxEstimatedOutputBytesPerSubmit)
            return new HeavyTaskQuotaResult(HeavyTaskQuotaCode.TooLarge,
                $"Estimated output size ({est} bytes) exceeds the per-submit limit " +
                $"({_settings.MaxEstimatedOutputBytesPerSubmit} bytes).");

        // 2. Global concurrency.
        var global = await _query.CountActiveUserTasksAsync(null, null, ct: ct);
        if (global >= _settings.MaxConcurrentTasksGlobal)
            return new HeavyTaskQuotaResult(HeavyTaskQuotaCode.Exceeded,
                "The platform is at maximum task concurrency; please retry shortly.");

        // 3. Per-org concurrency.
        var perOrg = await _query.CountActiveUserTasksAsync(request.OrgSlug, null, ct: ct);
        if (perOrg >= _settings.MaxConcurrentTasksPerOrg)
            return new HeavyTaskQuotaResult(HeavyTaskQuotaCode.Exceeded,
                "Your organization has reached its concurrent task limit.");

        // 4. Per-user concurrency / queue.
        if (!string.IsNullOrEmpty(request.UserId))
        {
            var perUser = await _query.CountActiveUserTasksAsync(null, request.UserId, ct: ct);
            if (perUser >= _settings.MaxQueuedTasksPerUser)
                return new HeavyTaskQuotaResult(HeavyTaskQuotaCode.Exceeded,
                    "You have too many queued or running tasks; wait for some to finish.");

            // 4b. A task on a node that users define (an organization's node, a shared-token node): the user may have only
            //     so many of them active at once, whatever their other tasks. The tasks on the operator's own nodes are not
            //     counted, so the operator's capacity is never what a user's node usage uses up.
            if (NodeSources.IsUserDefined(node?.Source))
            {
                var onUserNodes = await _query.CountActiveUserNodeTasksAsync(request.UserId, ct);
                if (onUserNodes >= UserNodeTaskLimit)
                    return new HeavyTaskQuotaResult(HeavyTaskQuotaCode.Exceeded, NodeSentences.TooManyOnUserNodes);
            }

            // 5. Per-tool per-user limit: bulk-download is expensive (ZIP compression +
            //    disk space). Reject if the user already has the configured number of
            //    active bulk-download tasks (default 1). This prevents a user from
            //    queueing multiple simultaneous ZIP compressions.
            if (request.ToolId == "bulk-download")
            {
                var perUserPerTool = await _query.CountActiveUserTasksAsync(null, request.UserId, "bulk-download", ct);
                if (perUserPerTool >= _settings.MaxConcurrentBulkDownloadsPerUser)
                    return new HeavyTaskQuotaResult(HeavyTaskQuotaCode.Exceeded,
                        "You already have an active download archive being prepared. " +
                        "Please wait for it to complete before starting another.");
            }

            // 6. Per-tool per-user limit: import-file downloads a remote file server-side.
            //    Bound the number of concurrent downloads a single user can trigger
            //    (default 2) so a user cannot saturate outbound bandwidth / disk.
            if (request.ToolId == "import-file")
            {
                var perUserPerTool = await _query.CountActiveUserTasksAsync(null, request.UserId, "import-file", ct);
                if (perUserPerTool >= _settings.MaxConcurrentUrlImportsPerUser)
                    return new HeavyTaskQuotaResult(HeavyTaskQuotaCode.Exceeded,
                        "You already have the maximum number of active URL imports. " +
                        "Please wait for one to complete before starting another.");
            }
        }

        return HeavyTaskQuotaResult.Ok;
    }
}
