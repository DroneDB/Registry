using System;
using System.Globalization;
using Hangfire.Server;
using Hangfire.States;
using Hangfire.Storage;

namespace Registry.Web.Services.Jobs;

/// <summary>
/// A run of a job that ended without an outcome, and the run that takes its place. A worker that stops with its server
/// (the job's token fires and the job ends with the cancellation) or dies with it leaves the job Processing: Hangfire
/// queues it again, at once after a stop and one invisibility timeout after a crash, and the next worker applies
/// Processing over Processing. That transition is the one sign of a lost run, for every job (<see cref="Follows"/>): the
/// job index keeps the first start of the task there and adds <see cref="Note"/> to its log, after the lines of the lost
/// run it stored (<c>IJobIndexWriter.StartAfterLostRunAsync</c>), and the new run continues that log.
/// <para>
/// A run that its server's stop ended marks the stop on its job (<see cref="MarkStop"/>, at the end of the run): a lost
/// run whose mark is not older than its start ended with a planned stop, a normal outcome; one without it ended with its
/// server (a crash, or a stop that did not wait for it).
/// </para>
/// </summary>
public static class LostRun
{
    /// <summary>The line the log of a task gets where the run after a lost one starts.</summary>
    public const string Note = "The server stopped while this task ran; it runs again from the start";

    /// <summary>The job parameter that holds when the last run its server's stop ended stopped (UTC, round-trip format).</summary>
    public const string StoppedAtParameter = "RunStoppedWithServerAt";

    /// <summary>Whether a change from <paramref name="oldStateName"/> to <paramref name="newStateName"/> starts a run after a lost one.</summary>
    public static bool Follows(string? oldStateName, string? newStateName) =>
        newStateName == ProcessingState.StateName && oldStateName == ProcessingState.StateName;

    /// <summary>Whether the run ended because its server stops: the cancellation of the server's stop ended it.</summary>
    public static bool EndedByServerStop(PerformedContext context) =>
        context.Exception is OperationCanceledException &&
        context.CancellationToken?.ShutdownToken.IsCancellationRequested == true;

    /// <summary>Marks on the job of <paramref name="context"/> that its server's stop ended this run, at <paramref name="atUtc"/>.</summary>
    public static void MarkStop(PerformedContext context, DateTime atUtc) =>
        context.Connection.SetJobParameter(context.BackgroundJob.Id, StoppedAtParameter,
            atUtc.ToString("O", CultureInfo.InvariantCulture));

    /// <summary>When the last run of the job that its server's stop ended stopped, or null when none did (or the mark is unreadable).</summary>
    public static DateTime? StopOf(IStorageConnection connection, string jobId) =>
        DateTime.TryParse(connection.GetJobParameter(jobId, StoppedAtParameter), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var at)
            ? at.ToUniversalTime()
            : null;

    /// <summary>
    /// Whether the lost run, which started at <paramref name="lostRunStartUtc"/>, ended with a stop of its server: the
    /// last stop mark of the job (<paramref name="stoppedAtUtc"/>) is not older than its start. The mark of an earlier run
    /// is; and a run whose start is unknown cannot be told from a crash.
    /// </summary>
    public static bool EndedWithServerStop(DateTime? stoppedAtUtc, DateTime? lostRunStartUtc) =>
        stoppedAtUtc is { } stop && lostRunStartUtc is { } start && stop >= start;
}
