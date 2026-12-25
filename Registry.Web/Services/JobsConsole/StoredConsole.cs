using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Hangfire;
using Hangfire.Common;
using Hangfire.Storage;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// The lines Hangfire.Console keeps of the runs of a job. Its own API reads every line of a run, however many there are;
/// this reads only the end of the set that holds them, in the form version 1.4 of the package stores them.
/// </summary>
internal static class StoredConsole
{
    /// <summary>A line as it is stored: seconds after the start (t), text (s), whether the text is a field of the hash (r), progress (p).</summary>
    private sealed record Line(double T, string S, bool R, double? P);

    /// <summary>
    /// The newest lines of the runs that started at <paramref name="runStarts"/> (the oldest first), at most
    /// <paramref name="count"/>, the oldest first.
    /// </summary>
    public static List<ConsoleEntry> Newest(JobStorage storage, string jobId, IReadOnlyList<DateTime> runStarts,
        int count)
    {
        using var connection = (JobStorageConnection)storage.GetConnection();
        var lines = new List<ConsoleEntry>();

        for (var run = runStarts.Count - 1; run >= 0 && lines.Count < count; run--)
        {
            var start = runStarts[run];
            var id = ConsoleId(jobId, start);
            var stored = (int)connection.GetSetCount("console:" + id);
            if (stored == 0) continue;

            // Both ends are included
            var items = connection.GetRangeFromSet("console:" + id, Math.Max(0, stored - (count - lines.Count)),
                stored - 1);
            lines.InsertRange(0, items
                .Select(item => SerializationHelper.Deserialize<Line>(item, SerializationOption.User))
                // The steps of a progress bar are not text
                .Where(line => line.P == null)
                .Select(line => new ConsoleEntry(StoredStates.Utc(start.AddSeconds(line.T)),
                    // A line too long for the set is in a hash
                    line.R ? connection.GetValueFromHash("console:refs:" + id, line.S) ?? string.Empty : line.S)));
        }

        return lines;
    }

    // The start of the run in milliseconds, as 11 hexadecimal digits in reverse order, then the job
    private static string ConsoleId(string jobId, DateTime start) =>
        string.Concat(((long)(start - DateTime.UnixEpoch).TotalMilliseconds)
            .ToString("x11", CultureInfo.InvariantCulture).Reverse()) + jobId;
}
