using System;
using System.Collections.Generic;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using static Registry.Web.Services.Configuration.ConfigurationFields;

namespace Registry.Web.Services.Configuration;

/// <summary>The admin configuration section of the jobs console (<c>AppSettings:JobsConsole</c>).</summary>
public sealed class JobsConsoleSections : IConfigurationSectionBuilder
{
    private const string Minutes = "minutes";
    private const string Percent = "%";

    private readonly ConfigurationView _view;

    public JobsConsoleSections(ConfigurationView view)
    {
        _view = view;
    }

    public IEnumerable<PlacedSection> Build() =>
    [
        new(ConfigurationSection.JobsConsole, BuildSection())
    ];

    private ConfigurationSectionDataDto BuildSection()
    {
        var options = _view.Configured<JobsConsoleSettings>();
        var shipped = _view.Shipped<JobsConsoleSettings>();

        ConfigurationFieldDataDto Number(string key, string displayName, string description,
            Func<JobsConsoleSettings, int> value, string? unit = null, int minValue = 1, int? maxValue = null) =>
            // A dotted key is its path under AppSettings in the settings file
            NumberField($"JobsConsole.{key}", displayName, description, value(options), value(shipped),
                minValue, maxValue, unit);

        ConfigurationFieldDataDto Level(string key, string displayName, string description,
            Func<JobHealthSettings, int> value, string? unit = null) =>
            Number($"Health.{key}", displayName, description, s => value(s.Health), unit);

        ConfigurationFieldDataDto Share(string key, string displayName, string description,
            Func<JobHealthSettings, int> value) =>
            Number($"Health.{key}", displayName, description, s => value(s.Health), Percent, 0, 100);

        return Section("JobsConsole", "Jobs console",
            "The admin console of the jobs: how often its live picture is read and when it reports a problem. Problems " +
            "are shown in the console only.",
            [
                Number(nameof(JobsConsoleSettings.SnapshotIntervalSeconds), "Live Update Interval",
                    "How often the live picture of the jobs is read while someone watches the console.",
                    s => s.SnapshotIntervalSeconds, "seconds",
                    JobsConsoleSettings.MinSnapshotIntervalSeconds, JobsConsoleSettings.MaxSnapshotIntervalSeconds),
                Level(nameof(JobHealthSettings.ServerHeartbeatWarningMinutes), "Server Heartbeat Warning",
                    "Age of the heartbeat of a job server above which it is a warning.",
                    h => h.ServerHeartbeatWarningMinutes, Minutes),
                Level(nameof(JobHealthSettings.ServerHeartbeatFailureMinutes), "Server Heartbeat Failure",
                    "Age of the heartbeat of a job server above which it is a failure.",
                    h => h.ServerHeartbeatFailureMinutes, Minutes),
                Level(nameof(JobHealthSettings.HostLostMinutes), "Host Lost",
                    "Time without a sign of a job host above which it is reported as lost.",
                    h => h.HostLostMinutes, Minutes),
                Level(nameof(JobHealthSettings.QueueLatencyWarningMinutes), "Queue Latency Warning",
                    "Time the oldest job of a queue has waited above which it is a warning. The rebuilds queue waits by design and is not checked.",
                    h => h.QueueLatencyWarningMinutes, Minutes),
                Level(nameof(JobHealthSettings.QueueLatencyFailureMinutes), "Queue Latency Failure",
                    "Time the oldest job of a queue has waited above which it is a failure.",
                    h => h.QueueLatencyFailureMinutes, Minutes),
                Level(nameof(JobHealthSettings.LongRunFactor), "Long Run Factor",
                    "A job runs long when it runs more than this many times the run time that 95 % of the runs of its tool stay under.",
                    h => h.LongRunFactor),
                Level(nameof(JobHealthSettings.LongRunMinimumMinutes), "Long Run Minimum",
                    "No job runs long before it has run this long.",
                    h => h.LongRunMinimumMinutes, Minutes),
                Level(nameof(JobHealthSettings.LongRunWithoutP95Hours), "Long Run Limit",
                    "Run time above which a system job, or a task of a tool with too few runs, runs long.",
                    h => h.LongRunWithoutP95Hours, "hours"),
                Share(nameof(JobHealthSettings.FailureRateWarningPercent), "Failure Rate Warning",
                    "Share of the tasks of the last hour that failed above which it is a warning.",
                    h => h.FailureRateWarningPercent),
                Level(nameof(JobHealthSettings.FailureRateWarningMinimumFailures), "Failure Rate Warning Minimum",
                    "The fewest failed tasks of the last hour for the warning.",
                    h => h.FailureRateWarningMinimumFailures),
                Share(nameof(JobHealthSettings.FailureRateFailurePercent), "Failure Rate Failure",
                    "Share of the tasks of the last hour that failed above which it is a failure.",
                    h => h.FailureRateFailurePercent),
                Level(nameof(JobHealthSettings.FailureRateFailureMinimumFailures), "Failure Rate Failure Minimum",
                    "The fewest failed tasks of the last hour for the failure.",
                    h => h.FailureRateFailureMinimumFailures),
                Level(nameof(JobHealthSettings.RecurringLateMinutes), "Recurring Job Late",
                    "How long past its next run a recurring job is reported as late.",
                    h => h.RecurringLateMinutes, Minutes),
                Share(nameof(JobHealthSettings.IdHeadroomWarningPercent), "Job Storage Ids Warning",
                    "Share of the ids of a table of the job storage in use from which it is a warning (MySQL only).",
                    h => h.IdHeadroomWarningPercent),
                Share(nameof(JobHealthSettings.IdHeadroomFailurePercent), "Job Storage Ids Failure",
                    "Share of the ids of a table of the job storage in use from which it is a failure (MySQL only).",
                    h => h.IdHeadroomFailurePercent),
                Share(nameof(JobHealthSettings.DiskFreeWarningPercent), "Disk Free Warning",
                    "Share of free space of a storage folder at or below which it is a warning.",
                    h => h.DiskFreeWarningPercent)
            ]);
    }
}
