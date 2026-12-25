using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Common;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Utilities;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// Reads the live picture of the jobs while someone watches it, and shares each read with every viewer: the number of
/// open consoles does not change the load. A read that takes more than a quarter of the interval makes it read less
/// often, until the reads are fast again.
/// </summary>
public sealed class JobsSnapshotPublisher : IDisposable
{
    /// <summary>The type of the server-sent event that carries a picture.</summary>
    public const string EventType = "snapshot";

    private const int SlowShareOfInterval = 4;
    private const int FastReadsToRestore = 5;

    private static readonly TimeSpan Linger = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LongestBackOff = TimeSpan.FromSeconds(30);

    private readonly Func<CancellationToken, Task> _prepare;
    private readonly Func<CancellationToken, Task<JobsSnapshotDto>> _read;
    private readonly TimeSpan _setting;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly HourlyCostLog _cost;
    private readonly CancellationTokenSource _stopping;
    // Kept apart: a read that ends after the disposal still asks for it
    private readonly CancellationToken _stopped;
    private readonly Lock _gate = new();
    private readonly HashSet<Channel<ServerSentEvent>> _viewers = [];

    private TimeSpan _interval;
    private int _fastReads;
    private bool _failing;
    private bool _watching;
    private ITimer? _tick;
    private ITimer? _linger;
    private Task<JobsSnapshotDto>? _reading;
    private (JobsSnapshotDto Picture, ServerSentEvent Event, long At)? _last;

    public JobsSnapshotPublisher(IServiceScopeFactory scopes, JobHealthInputs inputs,
        IOptions<JobsConsoleSettings> settings, TimeProvider time, IHostApplicationLifetime lifetime,
        ILogger<JobsSnapshotPublisher> log)
        : this(inputs.RefreshAsync, ReadIn(scopes), TimeSpan.FromSeconds(settings.Value.SnapshotIntervalSeconds), time, log,
            lifetime.ApplicationStopping)
    {
    }

    /// <param name="prepare">Refreshes what a picture takes from rare reads, before each one; not part of its cost.</param>
    /// <param name="read">Reads one picture: its whole duration is the cost that is logged and that sets the pace.</param>
    /// <param name="interval">The interval of the setting.</param>
    /// <param name="time">The clock of the reads.</param>
    /// <param name="log">Where the slow and failed reads and their hourly cost go.</param>
    /// <param name="stopping">Ends the reads: they belong to no caller.</param>
    internal JobsSnapshotPublisher(Func<CancellationToken, Task> prepare,
        Func<CancellationToken, Task<JobsSnapshotDto>> read, TimeSpan interval, TimeProvider time, ILogger log,
        CancellationToken stopping = default)
    {
        _prepare = prepare;
        _read = read;
        _setting = _interval = interval;
        _time = time;
        _log = log;
        _cost = new HourlyCostLog("Snapshots of the jobs console", time, log);
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _stopped = _stopping.Token;
    }

    // Each read in a scope of its own, so with a database context of its own
    private static Func<CancellationToken, Task<JobsSnapshotDto>> ReadIn(IServiceScopeFactory scopes) =>
        ct => scopes.RunAsync<JobsSnapshotService, JobsSnapshotDto>(service => service.BuildAsync(ct));

    /// <summary>
    /// A new viewer: it gets the last picture at once when it is fresh, then every new one. A viewer that falls behind
    /// gets the newest only. Disposing ends the subscription.
    /// </summary>
    public Subscription Subscribe()
    {
        var channel = Channel.CreateBounded<ServerSentEvent>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        bool start;
        lock (_gate)
        {
            _viewers.Add(channel);
            _linger?.Dispose();
            _linger = null;

            var fresh = Fresh();
            if (fresh != null)
                channel.Writer.TryWrite(fresh.Value.Event);

            start = !_watching;
            _watching = true;
            // A fresh picture was just read: the next one is due an interval after it
            if (start && fresh != null)
            {
                Arm(_interval - _time.GetElapsedTime(fresh.Value.At));
                start = false;
            }
        }

        if (start)
            _ = ReadAsync();

        return new Subscription(this, channel);
    }

    /// <summary>The last picture when it is fresh, else a new one, shared by every caller that waits for it.</summary>
    /// <param name="ct">Ends the wait of this caller.</param>
    public Task<JobsSnapshotDto> CurrentAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (Fresh() is { } fresh)
                return Task.FromResult(fresh.Picture);
        }

        return ReadAsync().WaitAsync(ct);
    }

    // Under the lock
    private (JobsSnapshotDto Picture, ServerSentEvent Event, long At)? Fresh() =>
        _last is { } last && _time.GetElapsedTime(last.At) < _interval ? last : null;

    // Under the lock: replaces the next read
    private void Arm(TimeSpan due)
    {
        _tick?.Dispose();
        _tick = _time.CreateTimer(_ => _ = ReadAsync(), null, due, Timeout.InfiniteTimeSpan);
    }

    // The one read in progress, or a new one
    private Task<JobsSnapshotDto> ReadAsync()
    {
        var completion = new TaskCompletionSource<JobsSnapshotDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_reading != null)
                return _reading;
            _reading = completion.Task;
        }

        _ = RunAsync(completion);
        return completion.Task;
    }

    private async Task RunAsync(TaskCompletionSource<JobsSnapshotDto> completion)
    {
        var start = _time.GetTimestamp();
        (JobsSnapshotDto? Picture, Exception? Error) read;
        try
        {
            read = await BestEffort.GetAsync<(JobsSnapshotDto?, Exception?)>(async () =>
            {
                await _prepare(_stopped);
                // An hourly read of a second must not make every picture of the next minute rarer
                start = _time.GetTimestamp();
                return (await _read(_stopped), null);
            }, ex => (null, ex), _stopped);
        }
        catch (OperationCanceledException) when (_stopped.IsCancellationRequested)
        {
            completion.SetCanceled(_stopped);
            return;
        }

        var picture = Publish(read.Picture, read.Error, _time.GetElapsedTime(start));
        if (picture != null)
            completion.SetResult(picture);
        else
        {
            completion.SetException(read.Error!);
            // Observed here: a read of the timer has nobody waiting for it
            _ = completion.Task.Exception;
        }
    }

    private JobsSnapshotDto? Publish(JobsSnapshotDto? picture, Exception? error, TimeSpan elapsed)
    {
        lock (_gate)
        {
            _reading = null;
            Pace(elapsed);
            if (_viewers.Count > 0)
                _cost.Add(elapsed);

            if (picture == null)
            {
                // Once for a run of failures, which would else fill the log
                _log.Log(_failing ? LogLevel.Debug : LogLevel.Error, error,
                    "Cannot read the live picture of the jobs");
                _failing = true;
            }
            else
            {
                _failing = false;
                picture = picture with { IntervalSeconds = (int)_interval.TotalSeconds };
                var message = new ServerSentEvent(EventType, ApiJson.Serialize(picture));
                _last = (picture, message, _time.GetTimestamp());
                foreach (var viewer in _viewers)
                    viewer.Writer.TryWrite(message);
            }

            if (_watching)
                Arm(_interval);
            return picture;
        }
    }

    // Under the lock. Never faster than the setting, also when the setting is above the longest back-off
    private void Pace(TimeSpan elapsed)
    {
        if (elapsed > _interval / SlowShareOfInterval)
        {
            _fastReads = 0;
            var doubled = TimeSpan.FromTicks(Math.Min(LongestBackOff.Ticks, _interval.Ticks * 2));
            if (doubled <= _interval) return;

            if (_interval == _setting)
                _log.LogWarning(
                    "A snapshot of the jobs console took {ElapsedMs:F0} ms: it is read less often than every " +
                    "{Interval} s until it is fast again", elapsed.TotalMilliseconds, _setting.TotalSeconds);
            _interval = doubled;
        }
        else if (elapsed >= _setting / SlowShareOfInterval)
            _fastReads = 0;
        else if (_interval != _setting && ++_fastReads >= FastReadsToRestore)
        {
            _interval = _setting;
            _fastReads = 0;
        }
    }

    private void Unsubscribe(Channel<ServerSentEvent> channel)
    {
        lock (_gate)
        {
            if (!_viewers.Remove(channel) || _viewers.Count > 0) return;

            _linger?.Dispose();
            _linger = _time.CreateTimer(_ => StopIfAlone(), null, Linger, Timeout.InfiniteTimeSpan);
        }
    }

    private void StopIfAlone()
    {
        lock (_gate)
        {
            if (_viewers.Count > 0) return;

            _watching = false;
            _tick?.Dispose();
            _linger?.Dispose();
            _tick = _linger = null;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _stopping.Cancel();
        lock (_gate)
        {
            _watching = false;
            _tick?.Dispose();
            _linger?.Dispose();
            _tick = _linger = null;
        }

        _cost.Dispose();
        _stopping.Dispose();
    }

    /// <summary>One viewer of the live picture.</summary>
    public sealed class Subscription : IDisposable
    {
        private readonly JobsSnapshotPublisher _publisher;
        private readonly Channel<ServerSentEvent> _channel;

        internal Subscription(JobsSnapshotPublisher publisher, Channel<ServerSentEvent> channel)
        {
            _publisher = publisher;
            _channel = channel;
        }

        /// <summary>The pictures, as server-sent events.</summary>
        public ChannelReader<ServerSentEvent> Events => _channel.Reader;

        /// <inheritdoc />
        public void Dispose() => _publisher.Unsubscribe(_channel);
    }
}
