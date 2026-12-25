using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

/// <summary>A state as the store keeps it, with its data. The time is UTC.</summary>
internal sealed record StateRow(string Name, DateTime At, string? Reason, IDictionary<string, string>? Data)
{
    public string? Value(string key) => Data?.TryGetValue(key, out var value) == true ? value : null;
}

/// <summary>What the data of the states of a job says, whichever way it was read.</summary>
internal static class StoredStates
{
    /// <summary>The job parameter Hangfire gives to the jobs a recurring job creates.</summary>
    public const string RecurringJobIdParameter = "RecurringJobId";

    /// <param name="job">The loaded job, or null.</param>
    /// <param name="invocation">The stored type and method, for a job that could not be loaded.</param>
    /// <param name="current">The state the job is in; null for a job that has none yet.</param>
    /// <param name="processing">The data of the last Processing state.</param>
    /// <param name="enqueued">The data of the last Enqueued state.</param>
    public static MonitoredJob Read(string id, Job? job, InvocationData? invocation, StateRow? current,
        StateRow? processing, StateRow? enqueued, string? recurringJobId)
    {
        var state = current?.Name ?? string.Empty;
        DateTime? startedAt = processing == null ? null : Time(processing.Value("StartedAt")) ?? processing.At;

        TimeSpan? duration = null;
        if (state == SucceededState.StateName &&
            long.TryParse(current!.Value("PerformanceDuration"), CultureInfo.InvariantCulture, out var milliseconds))
            duration = TimeSpan.FromMilliseconds(milliseconds);
        else if (state == FailedState.StateName && startedAt is { } start)
            duration = current!.At - start;

        // A retry waits in Scheduled: the reason of that state carries the message of the failed attempt
        var error = current?.Value("ExceptionMessage") ??
                    (state == ScheduledState.StateName ? current!.Reason : null);

        return new MonitoredJob(id, job, Method(job, invocation), state, current?.At, current?.Reason,
            enqueued?.Value("Queue") ?? job?.Queue, recurringJobId, processing?.Value("ServerId"), startedAt, duration,
            error);
    }

    /// <summary>A job from the details of the monitoring API, which list the states the newest first.</summary>
    public static MonitoredJob Read(string id, Hangfire.Storage.Monitoring.JobDetailsDto details)
    {
        var history = details.History.Select(entry =>
            new StateRow(entry.StateName, Utc(entry.CreatedAt), entry.Reason, entry.Data)).ToList();

        return Read(id, details.Job, details.InvocationData, history.FirstOrDefault(),
            history.FirstOrDefault(s => s.Name == ProcessingState.StateName),
            history.FirstOrDefault(s => s.Name == EnqueuedState.StateName),
            SerializedParameter(Stored(details.Properties, RecurringJobIdParameter)));
    }

    // The store keeps a job parameter as the text it is given, and nothing in that text says who gave it: Hangfire
    // serializes its own parameters, the Registry writes its own (JobParamKeys) as they are. Which of the two reads
    // applies follows from the name alone, since a slug or a user id such as "123" is also valid JSON

    /// <summary>A parameter of Hangfire, such as <see cref="RecurringJobIdParameter"/>.</summary>
    public static string? SerializedParameter(string? value) => string.IsNullOrEmpty(value)
        ? null
        : SerializationHelper.Deserialize<string>(value, SerializationOption.User);

    /// <summary>A parameter of the Registry, one of <see cref="JobParamKeys"/>.</summary>
    public static string? RegistryParameter(IDictionary<string, string>? parameters, string name) =>
        Stored(parameters, name) is { Length: > 0 } value ? value : null;

    private static string? Stored(IDictionary<string, string>? parameters, string name) =>
        parameters?.TryGetValue(name, out var value) == true ? value : null;

    /// <summary>The stores keep UTC times, which some reads return with no kind.</summary>
    public static DateTime Utc(DateTime time) => DateTime.SpecifyKind(time, DateTimeKind.Utc);

    private static DateTime? Time(string? value) =>
        string.IsNullOrEmpty(value) ? null : Utc(JobHelper.DeserializeDateTime(value));

    private static string Method(Job? job, InvocationData? invocation)
    {
        if (job != null)
            return job.Type.Name + "." + job.Method.Name;

        if (invocation?.Type is not { } type)
            return string.Empty;

        // "Namespace.Type, Assembly"
        var name = type.Split(',')[0];
        return name[(name.LastIndexOf('.') + 1)..] + "." + invocation.Method;
    }
}
