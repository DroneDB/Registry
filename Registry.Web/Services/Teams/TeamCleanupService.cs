using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Registry.Web.Data;
using Registry.Web.Services.Brands;
using Registry.Web.Services.Jobs;

namespace Registry.Web.Services.Teams;

/// <summary>
/// The daily deletion of what the accounts leave behind: the records of the log that are too old, which hold personal
/// data and need an end, the invitations that ended a month ago and the given-up custom subdomains that are free again.
/// It runs where the other recurring jobs run (also on the processing nodes), so it
/// needs only the services of every job host.
/// </summary>
[AutomaticRetry(Attempts = 0)]
[OneRunAtATime]
public class TeamCleanupService
{
    /// <summary>How long a record of the log is kept: a constant, not a setting.</summary>
    public const int ActivityRetentionMonths = 24;

    /// <summary>When the job runs: once a day.</summary>
    public const string Cron = "30 5 * * *";

    private readonly RegistryContext _context;
    private readonly ILogger<TeamCleanupService> _logger;
    private readonly TimeProvider _time;

    public TeamCleanupService(RegistryContext context, ILogger<TeamCleanupService> logger, TimeProvider? time = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Deletes what is too old.</summary>
    public async Task CleanupAsync(PerformContext? context, CancellationToken cancellationToken)
    {
        var console = JobConsole.For(_logger, context);
        var cutoff = _time.GetUtcNow().UtcDateTime.AddMonths(-ActivityRetentionMonths);

        var records = await _context.AccountActivities
            .Where(a => a.AtUtc < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        console.Info("Deleted {Count} records of the account log older than {Months} months", records,
            ActivityRetentionMonths);

        var ended = _time.GetUtcNow().UtcDateTime - InvitationRules.KeptAfterEnd;
        var invitations = await _context.OrganizationInvitations
            .Where(i => i.ExpiresAtUtc < ended)
            .ExecuteDeleteAsync(cancellationToken);

        console.Info("Deleted {Count} invitations that ended more than {Days} days ago", invitations,
            InvitationRules.KeptAfterEnd.Days);

        var held = SubdomainRules.HeldSince(_time.GetUtcNow().UtcDateTime);
        var names = await _context.ReleasedSubdomains
            .Where(r => r.ReleasedAtUtc <= held)
            .ExecuteDeleteAsync(cancellationToken);

        console.Info("Freed {Count} custom subdomains given up more than a year ago", names);
    }
}
