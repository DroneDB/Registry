using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using Registry.Web.Services.Ports;
using Shouldly;

namespace Registry.Web.Test.Support;

/// <summary>
/// The histories of states a task goes through and the count of attempts its row has after each: the same table for the
/// two writers of a state change (the tracked one and the conditional, set-based one), on SQLite and on MariaDB.
/// </summary>
public static class JobAttemptHistories
{
    /// <summary>The count before, the state of the row and its changes, the count after.</summary>
    public static IEnumerable<TestCaseData> Cases()
    {
        yield return History("a start", 0, 1, "Enqueued", "Processing");
        yield return History("an automatic retry", 1, 2, "Processing", "Scheduled", "Enqueued", "Processing");
        yield return History("a manual retry", 1, 2, "Processing", "Failed", "Enqueued", "Processing");
        yield return History("a start written twice", 1, 1, "Processing", "Processing");
        yield return History("a row stored without a count", null, null, "Enqueued", "Processing", "Failed", "Enqueued",
            "Processing");
    }

    private static TestCaseData History(string name, int? before, int? after, params string[] states) =>
        new TestCaseData(before, states, after).SetArgDisplayNames(name);

    /// <summary>
    /// Applies the changes after the first state of <paramref name="states"/> (the state the row has) with one of the two
    /// writers: the conditional one expects the state before each change.
    /// </summary>
    public static async Task ApplyAsync(IJobIndexWriter writer, string jobId, string[] states, bool conditional)
    {
        for (var i = 1; i < states.Length; i++)
            if (conditional)
                (await writer.UpdateStateIfCurrentAsync(jobId, [states[i - 1]], states[i], DateTime.UtcNow)).ShouldBeTrue();
            else
                await writer.UpdateStateAsync(jobId, states[i], DateTime.UtcNow);
    }
}
