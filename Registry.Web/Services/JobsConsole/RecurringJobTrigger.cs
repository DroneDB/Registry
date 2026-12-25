using System;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Microsoft.Extensions.Logging;
using Registry.Web.Exceptions;
using Registry.Web.Identity.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

/// <summary>Runs a recurring job of the application now, besides its schedule.</summary>
public sealed class RecurringJobTrigger(RecurringJobsReader recurring, IRecurringJobManagerV2 manager,
    IAuthManager auth, ILogger<RecurringJobTrigger> logger)
{
    private const string Action = "run now";

    /// <summary>
    /// Starts a run and answers its job id. A run that finds another one of its job in progress still gets an id, and
    /// ends as skipped.
    /// </summary>
    /// <exception cref="NotFoundException">The application has no such recurring job, or it is switched off (404).</exception>
    /// <exception cref="ConflictException">The job storage could not create the run (409).</exception>
    public async Task<JobAcceptedDto> TriggerAsync(string id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var admin = await auth.GetCurrentUser();

        if (!recurring.IsSwitchedOn(id))
            throw Refuse(admin, id, new NotFoundException($"There is no recurring job '{id}' to run"));

        string? jobId;
        try
        {
            jobId = manager.TriggerJob(id);
        }
        // A stored schedule or job type that can not be read
        catch (AggregateException ex)
        {
            throw Refuse(admin, id,
                new ConflictException("The job can not be run: " + JobLogText.UserMessage(ex, null)));
        }

        // Hangfire creates no job for a recurring job its storage does not have
        if (jobId == null)
            throw Refuse(admin, id,
                new ConflictException("The job is not scheduled: restart the Registry to schedule it again"));

        JobAudit.Write(logger, admin, Action, id, null);
        return new JobAcceptedDto(jobId);
    }

    private RegistryException Refuse(User? admin, string id, RegistryException refusal)
    {
        JobAudit.Write(logger, admin, Action, id, refusal.Message);
        return refusal;
    }
}
