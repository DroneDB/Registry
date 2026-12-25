using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Registry.Common;
using Registry.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.JobsConsole;

/// <summary>What a host uses of its resources; a value that can not be read is null.</summary>
public sealed record HostUsage(double? CpuPercent, long? MemoryUsedBytes, long? MemoryTotalBytes, double? Load1);

/// <summary>
/// Reads the use of the processor, the memory and the load from <c>/proc</c>, within the limits of the control group
/// where there are some (a container), so the figures are those of what the process may use. The processor use is the
/// difference between two readings, so the first one has none. A system without <c>/proc</c> (Windows) gives the memory
/// of the machine as the host budget has it with what the runtime sees in use, and neither processor use nor load.
/// </summary>
public sealed class HostResourceReader(IFileSystem files, HostResourceBudget budget, TimeProvider time)
{
    private const string ControlGroup = "/sys/fs/cgroup/";

    // The files of the memory of a control group: version 2, then version 1 (whose unlimited is a huge number)
    private static readonly (string Limit, string Usage, string Stat, string Reclaimable)[] MemoryGroups =
    [
        ("memory.max", "memory.current", "memory.stat", "inactive_file"),
        ("memory/memory.limit_in_bytes", "memory/memory.usage_in_bytes", "memory/memory.stat", "total_inactive_file")
    ];

    private (double Busy, double Capacity)? _previous;

    public HostUsage Read()
    {
        var (used, total) = Memory();
        return new HostUsage(Cpu(), used, total,
            Words("/proc/loadavg") is [var load, ..] &&
            double.TryParse(load, CultureInfo.InvariantCulture, out var value)
                ? value
                : null);
    }

    private (long? Used, long? Total) Memory()
    {
        var machine = Fields("/proc/meminfo");
        if (!machine.TryGetValue("MemTotal", out var totalKiB))
        {
            var load = GC.GetGCMemoryInfo().MemoryLoadBytes;
            return (load > 0 ? load : null, budget.Machine.MemoryBytes);
        }

        var total = totalKiB * 1024;
        foreach (var group in MemoryGroups)
        {
            // The file cache the kernel gives back under pressure is not memory in use
            if (Number(ControlGroup + group.Limit) is { } limit && limit < total &&
                Number(ControlGroup + group.Usage) is { } usage)
                return (Math.Max(0, usage - Fields(ControlGroup + group.Stat).GetValueOrDefault(group.Reclaimable)),
                    limit);
        }

        return (machine.TryGetValue("MemAvailable", out var free) ? total - free * 1024 : null, total);
    }

    private double? Cpu()
    {
        if (Sample() is not { } now)
            return null;

        var previous = _previous;
        _previous = now;
        return previous is { } before && now.Capacity > before.Capacity
            ? Math.Clamp(100 * (now.Busy - before.Busy) / (now.Capacity - before.Capacity), 0, 100)
            : null;
    }

    // The busy processor time and the time there was for it, in one unit: those of the control group when it has a
    // quota (a limited container), else those of the machine
    private (double Busy, double Capacity)? Sample()
    {
        var seconds = (double)time.GetTimestamp() / time.TimestampFrequency;

        // "cpu.max" is "<quota> <period>", with "max" for no quota
        if (Words(ControlGroup + "cpu.max") is [var max, var every] && Parse(max) is { } quota &&
            Parse(every) is { } period and > 0 &&
            Fields(ControlGroup + "cpu.stat").TryGetValue("usage_usec", out var microseconds))
            return (microseconds / 1e6, seconds * quota / period);

        if (Number(ControlGroup + "cpu/cpu.cfs_quota_us") is { } quota1 and > 0 &&
            Number(ControlGroup + "cpu/cpu.cfs_period_us") is { } period1 and > 0 &&
            Number(ControlGroup + "cpuacct/cpuacct.usage") is { } nanoseconds)
            return (nanoseconds / 1e9, seconds * quota1 / period1);

        // "cpu user nice system idle iowait irq softirq steal ...": the guest times that follow are already in user
        if (Words("/proc/stat") is not ["cpu", .. var fields])
            return null;

        var ticks = fields.Take(8).Select(field => Parse(field) ?? 0).ToList();
        if (ticks.Count < 5)
            return null;

        var all = ticks.Sum();
        return (all - ticks[3] - ticks[4], all);
    }

    private long? Number(string path) => Words(path) is [var word, ..] ? Parse(word) : null;

    private static long? Parse(string word) =>
        long.TryParse(word, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    // The words of the first line
    private string[] Words(string path) => Lines(path) is [var first, ..] ? Split(first) : [];

    // Lines of "name value", the name with or without a colon
    private Dictionary<string, long> Fields(string path)
    {
        var fields = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var words in Lines(path).Select(Split))
        {
            if (words.Length > 1 && Parse(words[1]) is { } value)
                fields[words[0].TrimEnd(':')] = value;
        }

        return fields;
    }

    private static string[] Split(string line) => line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private string[] Lines(string path) => BestEffort.Get(
        () => files.Exists(path) ? files.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries) : [],
        _ => []);
}
