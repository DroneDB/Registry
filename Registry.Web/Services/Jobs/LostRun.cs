using System;
using System.Globalization;
using Hangfire.Common;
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

    /// <summary>The job parameter that holds how many runs of the job ended with a failure of their server.</summary>
    public const string CrashesParameter = "RunsLostInACrash";

    /// <summary>
    /// How many runs of a job may be lost to a failure of their server. The first may be the fault of another job in the
    /// same process, so the job runs again; a job that is running each time its server fails is the likely cause.
    /// </summary>
    public const int MaxCrashes = 2;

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

    /// <summary>When the current run of the job started, from its Processing state, or null when the job has no such state.</summary>
    public static DateTime? StartOf(IStorageConnection connection, string jobId) =>
        connection.GetStateData(jobId) is { Data: { } data } state && state.Name == ProcessingState.StateName &&
        data.TryGetValue("StartedAt", out var started)
            ? JobHelper.DeserializeNullableDateTime(started)
            : null;

    /// <summary>Counts one more run of the job lost to a failure of its server, and returns how many there are now.</summary>
    public static int CountCrash(IStorageConnection connection, string jobId)
    {
        _ = int.TryParse(connection.GetJobParameter(jobId, CrashesParameter), NumberStyles.None,
            CultureInfo.InvariantCulture, out var crashes);
        connection.SetJobParameter(jobId, CrashesParameter, (++crashes).ToString(CultureInfo.InvariantCulture));
        return crashes;
    }
}

/// <summary>
/// Why a job is not run again after its server failed <see cref="LostRun.MaxCrashes"/> times while it ran. The message is
/// shown to the user of the task.
/// </summary>
public sealed class ServerFailedWhileRunningException(int runs) : Exception(
    $"The server failed {runs} times while this task ran, so it is not run again. " +
    "The file may need more memory than the server has.");
