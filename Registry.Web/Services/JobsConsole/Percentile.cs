using System;
using System.Collections.Generic;

namespace Registry.Web.Services.JobsConsole;

/// <summary>Percentiles of a set of measures kept in memory (MySQL has no percentile function).</summary>
internal static class Percentile
{
    /// <summary>
    /// The smallest value of <paramref name="values"/> that at least <paramref name="percent"/> of them do not exceed
    /// (nearest rank, so always one of them); null for no values. Sorts the list.
    /// </summary>
    public static double? Of(List<double> values, int percent)
    {
        if (values.Count == 0) return null;

        values.Sort();
        // Integer arithmetic: 0.95 * 20 in floating point is not 19
        var rank = (int)Math.Max(1, ((long)values.Count * percent + 99) / 100);
        return values[rank - 1];
    }
}
