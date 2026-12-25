using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Initialization;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// The recurring jobs of the application: what defines them (<see cref="RecurringJobIds.All"/> and their settings) with
/// what the job storage keeps of them. A job that is switched off is listed too.
/// </summary>
public sealed class RecurringJobsReader(IJobsMonitor monitor, IOptions<JobScheduleOptions> schedule,
    IOptions<UpdateCheckOptions> updateCheck)
{
    public const string Enabled = "enabled";
    public const string Disabled = "disabled";
    public const string NotScheduled = "not-scheduled";

    /// <summary>The outcome of a last run that failed.</summary>
    public const string Failed = "failed";

    public IReadOnlyList<RecurringJobDto> Read()
    {
        var facts = monitor.Recurring(RecurringJobIds.All.Select(job => job.Id).ToList());
        return RecurringJobIds.All.Zip(facts, Row).ToList();
    }

    /// <summary>Whether <paramref name="id"/> is a recurring job of the application that is not switched off.</summary>
    public bool IsSwitchedOn(string id) => RecurringJobIds.All.Any(job => job.Id == id && !IsSwitchedOff(job));

    private bool IsSwitchedOff(RecurringJobInfo info) =>
        info.Schedule != null && CronSetting.IsDisabled(info.Schedule(schedule.Value, updateCheck.Value));

    private RecurringJobDto Row(RecurringJobInfo info, RecurringFacts facts)
    {
        var status = IsSwitchedOff(info) ? Disabled
            : facts.ScheduleError != null || facts.NextRun == null ? NotScheduled
            : Enabled;

        return new RecurringJobDto(info.Id, info.Name, info.Description, facts.Cron, info.Setting, facts.NextRun, status,
            JsonNamingPolicy.KebabCaseLower.ConvertName(facts.Outcome.ToString()), facts.LastRun, facts.LastJobId,
            facts.Duration?.TotalSeconds, Readable(facts.Error), Readable(facts.ScheduleError));
    }

    private static string? Readable(string? error) => error == null ? null : JobLogText.UserMessage(error, null);
}
