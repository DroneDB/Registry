using System;
using System.Collections.Generic;

namespace Registry.Web.Models.DTO;

/// <summary>
/// Summary of a single task for the admin dashboard. Extends the
/// per-dataset task summary with org/dataset and owner identity columns; <c>Error</c>, <c>WaitingForFiles</c>,
/// <c>MissingFiles</c>, <c>TargetLabel</c>, <c>Actions</c>, <c>WaitingForNode</c> and <c>CancelledBy</c> as in
/// <see cref="TaskSummaryDto"/>. <c>Queue</c> is the queue the task was last put on, <c>AttemptCount</c> how many times
/// it started (null: not known), <c>NodeId</c> and <c>NodeLabel</c> the processing node it was submitted to.
/// </summary>
public sealed record AdminTaskSummaryDto(
    string TaskId,
    string OrgSlug,
    string DsSlug,
    string ToolId,
    string Version,
    string State,
    int? ProgressPercent,
    string? PhaseMessage,
    DateTime CreatedAt,
    DateTime? StartedAt,
    DateTime? FinishedAt,
    string? Path,
    string? UserId,
    string? Owner,
    string? ErrorType,
    string? Error,
    DateTime? ArtifactExpiresAt,
    bool WaitingForFiles = false,
    IReadOnlyList<string>? MissingFiles = null,
    string? TargetLabel = null,
    IReadOnlyList<string>? Actions = null,
    bool WaitingForNode = false,
    string? CancelledBy = null,
    string? Queue = null,
    int? AttemptCount = null,
    string? NodeId = null,
    string? NodeLabel = null);

/// <summary>Paged result of the admin task list.</summary>
public sealed record AdminTaskListDto(
    IReadOnlyList<AdminTaskSummaryDto> Items,
    long Total,
    int Skip,
    int Take);
