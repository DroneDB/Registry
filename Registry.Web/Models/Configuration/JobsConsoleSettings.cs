namespace Registry.Web.Models.Configuration;

/// <summary>The admin console of the jobs (the <c>AppSettings:JobsConsole</c> section).</summary>
public sealed class JobsConsoleSettings
{
    /// <summary>The default of <see cref="SnapshotIntervalSeconds"/>.</summary>
    public const int DefaultSnapshotIntervalSeconds = 3;

    /// <summary>The shortest <see cref="SnapshotIntervalSeconds"/>.</summary>
    public const int MinSnapshotIntervalSeconds = 1;

    /// <summary>The longest <see cref="SnapshotIntervalSeconds"/>.</summary>
    public const int MaxSnapshotIntervalSeconds = 60;

    /// <summary>
    /// How often the live picture of the jobs is read while someone watches the console. One read serves every viewer,
    /// and a read that turns out slow makes the console read less often by itself.
    /// </summary>
    public int SnapshotIntervalSeconds { get; set; } = DefaultSnapshotIntervalSeconds;

    /// <summary>When the console reports a problem.</summary>
    public JobHealthSettings Health { get; set; } = new();
}

/// <summary>The levels of the health rules of the jobs console (<c>AppSettings:JobsConsole:Health</c>).</summary>
public sealed class JobHealthSettings
{
    /// <summary>Age of the heartbeat of a job server above which it is a warning.</summary>
    public int ServerHeartbeatWarningMinutes { get; set; } = 1;

    /// <summary>Age of the heartbeat of a job server above which it is a failure.</summary>
    public int ServerHeartbeatFailureMinutes { get; set; } = 5;

    /// <summary>Time without a sign of a job host above which it is reported as lost.</summary>
    public int HostLostMinutes { get; set; } = 5;

    /// <summary>Time the oldest job of a queue has waited above which it is a warning.</summary>
    public int QueueLatencyWarningMinutes { get; set; } = 15;

    /// <summary>Time the oldest job of a queue has waited above which it is a failure.</summary>
    public int QueueLatencyFailureMinutes { get; set; } = 60;

    /// <summary>A job runs long when it runs more than this many times the usual long run (the 95th percentile) of its tool.</summary>
    public int LongRunFactor { get; set; } = 3;

    /// <summary>No job runs long before it has run this long, however fast its tool usually is.</summary>
    public int LongRunMinimumMinutes { get; set; } = 60;

    /// <summary>The run time above which a job with no usual run time (a system job, a rarely used tool) runs long.</summary>
    public int LongRunWithoutP95Hours { get; set; } = 12;

    /// <summary>Share of the tasks of the last hour that failed above which it is a warning.</summary>
    public int FailureRateWarningPercent { get; set; } = 10;

    /// <summary>The fewest failed tasks of the last hour for the warning.</summary>
    public int FailureRateWarningMinimumFailures { get; set; } = 5;

    /// <summary>Share of the tasks of the last hour that failed above which it is a failure.</summary>
    public int FailureRateFailurePercent { get; set; } = 30;

    /// <summary>The fewest failed tasks of the last hour for the failure.</summary>
    public int FailureRateFailureMinimumFailures { get; set; } = 10;

    /// <summary>How long past its next run a recurring job is late.</summary>
    public int RecurringLateMinutes { get; set; } = 10;

    /// <summary>Share of the ids of a table of the job storage in use from which it is a warning (MySQL only).</summary>
    public int IdHeadroomWarningPercent { get; set; } = 50;

    /// <summary>Share of the ids of a table of the job storage in use from which it is a failure (MySQL only).</summary>
    public int IdHeadroomFailurePercent { get; set; } = 80;

    /// <summary>Share of free space of a storage folder at or below which it is a warning.</summary>
    public int DiskFreeWarningPercent { get; set; } = 10;
}
