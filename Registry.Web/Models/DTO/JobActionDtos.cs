using System;
using System.Collections.Generic;

namespace Registry.Web.Models.DTO;

/// <summary>One action on several jobs.</summary>
/// <param name="Action"><c>cancel</c>, <c>retry</c>, <c>delete</c> or <c>requeue</c>.</param>
/// <param name="Ids">The jobs, 1 to 20.</param>
public sealed record JobActionRequestDto(string? Action, IReadOnlyList<string?>? Ids);

/// <summary>What the action did, job by job.</summary>
public sealed record JobActionResultsDto(IReadOnlyList<JobActionResultDto> Results);

/// <summary>What the action did to one job.</summary>
/// <param name="Id">The job id.</param>
/// <param name="Result"><c>done</c> or <c>refused</c>.</param>
/// <param name="Reason">Why it was refused.</param>
public sealed record JobActionResultDto(string Id, string Result, string? Reason);

/// <summary>The tasks that failed in a window and are still failed, grouped by what went wrong.</summary>
/// <param name="Range">The window: <c>24h</c>, <c>7d</c> or <c>30d</c>.</param>
/// <param name="Total">The failed tasks of the window.</param>
/// <param name="Groups">The groups, the largest first.</param>
public sealed record FailureReportDto(string Range, int Total, IReadOnlyList<FailureGroupDto> Groups);

/// <summary>The failed tasks of one tool that failed the same way.</summary>
/// <param name="Fingerprint">What tells the group from the others.</param>
/// <param name="ToolId">The tool.</param>
/// <param name="ErrorType">The type of the error.</param>
/// <param name="Message">The error message; with placeholders where the messages of the group differ.</param>
/// <param name="Count">How many tasks.</param>
/// <param name="Trend">The tasks in each of 24 equal slices of the window, the oldest first.</param>
/// <param name="FirstSeen">The first failure.</param>
/// <param name="LastSeen">The last failure.</param>
/// <param name="Organizations">The organizations with the most of these failures, 10 at most.</param>
/// <param name="OrganizationCount">How many organizations have one.</param>
/// <param name="SampleTaskId">The task that failed last.</param>
/// <param name="TaskIds">The tasks, the last failed first, 500 at most.</param>
public sealed record FailureGroupDto(
    string Fingerprint,
    string ToolId,
    string? ErrorType,
    string? Message,
    int Count,
    IReadOnlyList<int> Trend,
    DateTime FirstSeen,
    DateTime LastSeen,
    IReadOnlyList<string> Organizations,
    int OrganizationCount,
    string SampleTaskId,
    IReadOnlyList<string> TaskIds);
