using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>
/// The limit on the requests the server makes to an address a user chose: one probe of a node per user and host in each
/// <see cref="ProcessingPlatformSettings.NodeProbeMinIntervalSeconds"/>. It keeps the time of the last probe of each user and
/// host, so exactly one probe fits in the interval (a fixed window would let two through at its edge). It lives in memory in
/// the web host; a restart forgets it. A caller takes a permit only right before the probe it makes, so an edit that does not
/// probe, and a request the URL rules refuse before any probe, consume nothing.
/// </summary>
public sealed class NodeProbeLimiter
{
    // Past this many remembered pairs the ones whose interval is over are dropped
    private const int PurgeThreshold = 1024;

    private readonly TimeSpan _interval;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, long> _last = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>Initializes the limiter.</summary>
    public NodeProbeLimiter(IOptions<ProcessingPlatformSettings> settings, TimeProvider time)
    {
        _interval = TimeSpan.FromSeconds(Math.Max(1, settings.Value.NodeProbeMinIntervalSeconds));
        _time = time;
    }

    /// <summary>Takes the permit of one probe of <paramref name="host"/> by <paramref name="userId"/>.</summary>
    /// <param name="userId">The user who asks.</param>
    /// <param name="host">The host the probe goes to (any letter case).</param>
    /// <exception cref="TooManyRequestsException">The user probed this host less than the interval ago; carries the wait.</exception>
    public void Acquire(string userId, string host)
    {
        var key = userId + "|" + host.ToLowerInvariant();
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            if (_last.TryGetValue(key, out var last))
            {
                var elapsed = _time.GetElapsedTime(last, now);
                if (elapsed < _interval)
                {
                    var wait = Math.Max(1, (int)Math.Ceiling((_interval - elapsed).TotalSeconds));
                    throw new TooManyRequestsException(
                        $"This node was checked a moment ago: try again in {TooManyRequestsException.WaitText(wait)}", wait);
                }
            }

            if (_last.Count >= PurgeThreshold)
                Purge(now);

            _last[key] = now;
        }
    }

    private void Purge(long now)
    {
        foreach (var key in new List<string>(_last.Keys))
            if (_time.GetElapsedTime(_last[key], now) >= _interval)
                _last.Remove(key);
    }
}
