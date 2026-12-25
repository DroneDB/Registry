using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// What a repeated piece of work costs, logged once an hour: the 95th percentile and the maximum of the durations added
/// in the hour that started with the first of them. Nothing is logged for an hour without any.
/// </summary>
public sealed class HourlyCostLog : IDisposable
{
    private static readonly TimeSpan Period = TimeSpan.FromHours(1);

    private readonly string _subject;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly Lock _gate = new();
    private List<double> _milliseconds = [];
    private ITimer? _timer;

    /// <summary>Initializes a new instance of the <see cref="HourlyCostLog"/> class.</summary>
    /// <param name="subject">What is measured, as the log line names it.</param>
    /// <param name="time">The clock of the hour.</param>
    /// <param name="log">Where the line goes.</param>
    public HourlyCostLog(string subject, TimeProvider time, ILogger log)
    {
        _subject = subject;
        _time = time;
        _log = log;
    }

    /// <summary>Adds the duration of one run.</summary>
    public void Add(TimeSpan duration)
    {
        lock (_gate)
        {
            _milliseconds.Add(duration.TotalMilliseconds);
            _timer ??= _time.CreateTimer(_ => Write(), null, Period, Timeout.InfiniteTimeSpan);
        }
    }

    private void Write()
    {
        List<double> measured;
        lock (_gate)
        {
            measured = _milliseconds;
            _milliseconds = [];
            _timer?.Dispose();
            _timer = null;
        }

        if (Percentile.Of(measured, 95) is not { } p95) return;

        // Of sorted values: the last is the maximum
        _log.LogInformation("{Subject}: p95 {P95Ms:F0} ms, maximum {MaxMs:F0} ms over {Count} runs in the last hour",
            _subject, p95, measured[^1], measured.Count);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }
}
