using System;
using System.Collections.Generic;

namespace Registry.Web.Models.DTO;

/// <summary>
/// The tasks that ended in each time bucket of a range. A bucket is named by its first instant (UTC); the last one is the
/// present one, not over yet. Every series has one value per bucket. "Failed" means still failed: a retry clears it.
/// Removed tasks and system jobs are not counted.
/// </summary>
public sealed record JobMetricsDto(
    string Range,
    int BucketSeconds,
    string Group,
    IReadOnlyList<DateTime> Buckets,
    IReadOnlyList<JobSeriesDto> Succeeded,
    IReadOnlyList<JobSeriesDto> Failed,
    IReadOnlyList<double?> WaitP95);

/// <summary>The counts of one group (a kind, a queue or a tool) per bucket.</summary>
public sealed record JobSeriesDto(string Key, IReadOnlyList<int> Values);

/// <summary>
/// The wait and the run of the tasks that ended in a window, in seconds. <c>Count</c> is the number of tasks that
/// succeeded or failed. The wait is that of the tasks that started once; the run is that of the last attempt, whether it
/// succeeded or failed.
/// </summary>
public record JobPercentilesDto(int Count, double? WaitP50, double? WaitP95, double? RunP50, double? RunP95);

/// <summary>The wait and the run of the tasks of one tool.</summary>
public sealed record ToolPercentilesDto(
    string ToolId, int Count, double? WaitP50, double? WaitP95, double? RunP50, double? RunP95)
    : JobPercentilesDto(Count, WaitP50, WaitP95, RunP50, RunP95);

/// <summary>What the tasks of one queue did: the ends of the last hour and the wait and run of the last 24 hours.</summary>
public sealed record QueueMetricsDto(
    string Queue,
    int SucceededLastHour,
    int FailedLastHour,
    JobPercentilesDto? Percentiles);

/// <summary>
/// Who and what stands out in the last 24 hours. <c>BuildRunP95</c> is the run time, in seconds, that 95 % of the
/// successful builds of the last 30 days stayed under; null with too few of them.
/// </summary>
public sealed record JobMetricsTopDto(
    int FailedTasks,
    IReadOnlyList<FailingToolDto> FailingTools,
    IReadOnlyList<OrganizationActivityDto> Organizations,
    IReadOnlyList<UserActivityDto> Users,
    double? BuildRunP95,
    IReadOnlyList<ToolPercentilesDto> Tools);

/// <summary>A tool and how many of its tasks failed.</summary>
public sealed record FailingToolDto(string ToolId, int Failed);

/// <summary>An organization and how many tasks were created in it.</summary>
public sealed record OrganizationActivityDto(string OrgSlug, int Created);

/// <summary>A user and how many tasks were created for them.</summary>
public sealed record UserActivityDto(string UserId, string? UserName, int Created);
