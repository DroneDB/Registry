using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.JobsConsole;

/// <summary>The actions of an administrator on jobs, by the name a request gives them.</summary>
public static class JobActionNames
{
    public const string Cancel = "cancel";
    public const string Retry = "retry";
    public const string Delete = SystemJobs.Delete;
    public const string Requeue = SystemJobs.Requeue;

    public static readonly IReadOnlyList<string> All = [Cancel, Retry, Delete, Requeue];
}

/// <summary>
/// One action on several jobs: each one is done or refused on its own, whatever happens to the others, and logged.
/// </summary>
public sealed class JobActionsService(IServiceScopeFactory scopes, IAuthManager auth,
    ILogger<JobActionsService> logger)
{
    public const int MaxIds = 20;

    /// <summary>The longest job id (the key of the task history).</summary>
    private const int MaxIdLength = 64;

    /// <summary>The reason of a refusal for an error nobody expected, which the server log describes.</summary>
    public const string FailedMessage = "The action failed: see the server log";

    /// <exception cref="InvalidFieldException">The action or the ids are refused (400).</exception>
    public async Task<JobActionResultsDto> RunAsync(JobActionRequestDto request, CancellationToken ct = default)
    {
        var action = ParseAction(request.Action);
        var ids = ParseIds(request.Ids);
        var admin = await auth.GetCurrentUser();

        var results = new List<JobActionResultDto>(ids.Count);
        foreach (var id in ids)
        {
            // Between two jobs only: an action that started is not abandoned half way
            ct.ThrowIfCancellationRequested();

            // A scope per job: what a failed write left in the database context does not reach the next job
            var refusal = await BestEffort.GetAsync(
                () => scopes.RunAsync<JobActionExecutor, string?>(executor => executor.RunAsync(action, id)),
                ex => Reason(ex, action, id), ct);

            JobAudit.Write(logger, admin, action, id, refusal);
            results.Add(new JobActionResultDto(id, refusal == null ? JobAudit.Done : JobAudit.Refused, refusal));
        }

        return new JobActionResultsDto(results);
    }

    // What the API would tell of the failure of the same action on one job, without the paths of the server
    private string Reason(Exception ex, string action, string jobId)
    {
        var error = ApiExceptionClassifier.Classify(ex, authenticated: true);
        if (error.StatusCode != StatusCodes.Status500InternalServerError)
            return JobLogText.UserMessage(error.Message, null);

        logger.LogError(ex, "Cannot {Action} job {JobId}", action, jobId);
        return FailedMessage;
    }

    private static string ParseAction(string? action) =>
        action != null && JobActionNames.All.Contains(action, StringComparer.Ordinal)
            ? action
            : throw new InvalidFieldException("action",
                $"'{action}' is not an action. Use one of: {string.Join(", ", JobActionNames.All)}.");

    // A job named twice is acted on once
    private static List<string> ParseIds(IReadOnlyList<string?>? values)
    {
        var ids = new List<string>();
        foreach (var id in (values ?? []).Distinct(StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > MaxIdLength || id.Any(char.IsControl))
                throw new InvalidFieldException("ids", "Every id must be a job id.");
            ids.Add(id);
        }

        return ids.Count is > 0 and <= MaxIds
            ? ids
            : throw new InvalidFieldException("ids", $"Name 1 to {MaxIds} jobs, not {ids.Count}.");
    }
}
