using System;

namespace Registry.Web.Data.Models;

/// <summary>
/// What a host that runs jobs last said about itself: one row per machine, written by the host every few seconds. The
/// jobs console reads it, and reports a host whose row stops changing.
/// </summary>
public class JobHostHeartbeat
{
    /// <summary>The name of the machine, the key: processes of one machine share the row.</summary>
    public required string Machine { get; set; }

    /// <summary>The instance type of the process.</summary>
    public required string Role { get; set; }

    /// <summary>The versions the host runs, as text.</summary>
    public required string Version { get; set; }

    public DateTime StartedAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }

    /// <summary>The processing budget of the host, as JSON.</summary>
    public string? BudgetJson { get; set; }

    /// <summary>Null until a second reading, and where it cannot be read.</summary>
    public double? CpuPercent { get; set; }

    public long? MemoryUsedBytes { get; set; }

    public long? MemoryTotalBytes { get; set; }

    /// <summary>Load average of the last minute; null on a system that has none.</summary>
    public double? Load1 { get; set; }

    public int Cores { get; set; }

    /// <summary>The free and total bytes of each storage folder, as JSON.</summary>
    public required string DisksJson { get; set; }
}
