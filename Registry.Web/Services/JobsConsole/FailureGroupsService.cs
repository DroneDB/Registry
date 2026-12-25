using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// The tasks that failed in a window and are still failed (a retried one is not), grouped by tool, error type and masked
/// message. The groups are made for each request: nothing is stored.
/// </summary>
public sealed class FailureGroupsService(IJobIndexQuery query, TimeProvider time)
{
    public const string DefaultRange = "24h";

    public const int TrendSlices = 24;
    public const int MaxOrganizations = 10;
    public const int MaxTaskIds = 500;

    /// <summary>How much of an error message is read: enough to tell two failures apart and to be read.</summary>
    public const int MaxMessageLength = 1000;

    private static readonly string[] Ranges = [DefaultRange, "7d", "30d"];

    private sealed record Key(string ToolId, string? ErrorType, string? Masked);

    /// <param name="range"><c>24h</c> (when empty), <c>7d</c> or <c>30d</c>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="Exceptions.InvalidFieldException">Another range (400).</exception>
    public async Task<FailureReportDto> GetAsync(string? range, CancellationToken ct = default)
    {
        range = string.IsNullOrEmpty(range) ? DefaultRange : range;
        var length = TimeWindows.LengthOf("range", range, Ranges);
        var from = time.GetUtcNow().UtcDateTime - length;
        var failed = await query.GetFailedAsync(new TimeWindow(from), MaxMessageLength, ct);

        // The same message comes back many times: it is masked once
        var masks = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? Masked(string? message)
        {
            if (message == null) return null;
            if (!masks.TryGetValue(message, out var masked))
                masks[message] = masked = FailureFingerprint.Mask(message);
            return masked;
        }

        var groups = failed
            .GroupBy(task => new Key(task.ToolId, task.ErrorType, Masked(task.ErrorMessage)))
            .Select(group => Group(group.Key, group.OrderByDescending(task => task.FailedAt)
                .ThenBy(task => task.JobId, StringComparer.Ordinal).ToList(), from, length))
            .OrderByDescending(group => group.Count)
            .ThenByDescending(group => group.LastSeen)
            .ThenBy(group => group.Fingerprint, StringComparer.Ordinal)
            .ToList();

        return new FailureReportDto(range, failed.Length, groups);
    }

    // The tasks of one group, the last failed first
    private static FailureGroupDto Group(Key key, List<FailedTask> tasks, DateTime from, TimeSpan length)
    {
        var trend = new int[TrendSlices];
        foreach (var task in tasks)
        {
            // A clock ahead of this one still counts in the last slice
            var slice = (int)((task.FailedAt - from).Ticks * TrendSlices / length.Ticks);
            trend[Math.Clamp(slice, 0, TrendSlices - 1)]++;
        }

        var organizations = tasks.GroupBy(task => task.OrgSlug, StringComparer.Ordinal)
            .OrderByDescending(org => org.Count())
            .ThenBy(org => org.Key, StringComparer.Ordinal)
            .Select(org => org.Key)
            .ToList();

        // A real message while all of them are the same one; where they differ, the placeholders say so
        var message = key.Masked == null ? null
            : tasks.All(task => task.ErrorMessage == tasks[0].ErrorMessage) ? tasks[0].ErrorMessage
            : key.Masked;

        return new FailureGroupDto(FailureFingerprint.Of(key.ToolId, key.ErrorType, key.Masked), key.ToolId,
            key.ErrorType, message, tasks.Count, trend, tasks[^1].FailedAt, tasks[0].FailedAt,
            organizations.Take(MaxOrganizations).ToList(), organizations.Count, tasks[0].JobId,
            tasks.Take(MaxTaskIds).Select(task => task.JobId).ToList());
    }
}
