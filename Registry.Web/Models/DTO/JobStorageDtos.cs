using System.Collections.Generic;

namespace Registry.Web.Models.DTO;

/// <summary>How full the job storage and the task history are.</summary>
/// <param name="Available">
/// Whether the job storage has tables to report (MySQL or MariaDB); false: only the jobs of each state are counted.
/// </param>
/// <param name="Tables">
/// The tables of the job storage, and that of the task history when the registry database is a MySQL one. Their rows and
/// sizes are the estimates of the storage engine; the next ids are current.
/// </param>
/// <param name="StateCounts">The jobs of each state; a state with no job is left out.</param>
/// <param name="Retention">How long ended jobs are kept.</param>
/// <param name="Cleanups">The recurring jobs that clean up, with the outcome of their last run.</param>
public sealed record JobStorageDto(
    bool Available,
    IReadOnlyList<JobTableDto> Tables,
    IReadOnlyList<JobStateCountDto> StateCounts,
    JobStorageRetentionDto Retention,
    IReadOnlyList<RecurringJobDto> Cleanups);

/// <summary>One table. The ids are null for a table that does not number its rows.</summary>
/// <param name="Name">The name of the table.</param>
/// <param name="Rows">The rows, as estimated by the storage engine.</param>
/// <param name="DataBytes">The size of the data.</param>
/// <param name="IndexBytes">The size of the indexes.</param>
/// <param name="AutoIncrement">The id the next row gets.</param>
/// <param name="MaxId">The largest id the column holds.</param>
/// <param name="UsedFraction">The share of the ids in use, 0 to 1.</param>
/// <param name="Level"><c>warning</c> or <c>failure</c> when the ids are running out.</param>
public sealed record JobTableDto(
    string Name,
    long Rows,
    long DataBytes,
    long IndexBytes,
    ulong? AutoIncrement,
    ulong? MaxId,
    double? UsedFraction,
    string? Level);

/// <summary>The number of jobs in one state.</summary>
public sealed record JobStateCountDto(string State, long Count);

/// <summary>How long ended jobs are kept.</summary>
/// <param name="HangfireDays">The days of the job storage; null when the storage does not use the setting.</param>
/// <param name="TaskDays">The days of the task history.</param>
public sealed record JobStorageRetentionDto(int? HangfireDays, int TaskDays);
