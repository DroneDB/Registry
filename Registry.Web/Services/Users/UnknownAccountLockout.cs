using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Registry.Web.Services.Users;

/// <summary>
/// The lockout of the user names that are no account (or a deactivated one), counted as Identity counts the wrong
/// passwords of an account: the same number of failures (<see cref="LockoutOptions.MaxFailedAccessAttempts"/>) locks the
/// name for the same time (<see cref="LockoutOptions.DefaultLockoutTimeSpan"/>), no failure counts while it is locked,
/// and the count starts again after it. Without it a name that is no account was never locked, and the refusal of a
/// locked account told who has one. The names it is given are normalized as Identity compares them
/// (<see cref="UserManager{TUser}.NormalizeName"/>), so "Ghost" and "GHOST" are one name, as they are one account.
/// <para>Held in memory, for at most <see cref="Capacity"/> names: a name is forgotten
/// <see cref="FailureMemory"/> after its last failure or when its lockout ends; when the store is full the name with
/// the oldest failure goes first. Every attempt also counts against its client address (<see cref="SignInThrottle"/>),
/// which bounds how fast the store fills.</para>
/// </summary>
public sealed class UnknownAccountLockout
{
    /// <summary>The most names held at once.</summary>
    public const int Capacity = 10_000;

    /// <summary>How long the failures of a name that is not locked are remembered after the last one.</summary>
    public static readonly TimeSpan FailureMemory = TimeSpan.FromDays(1);

    private readonly TimeProvider _time;
    private readonly int _maxFailures;
    private readonly TimeSpan _lockoutTime;
    private readonly Dictionary<string, Entry> _names = new(StringComparer.Ordinal);
    private readonly object _sync = new();

    public UnknownAccountLockout(IOptions<IdentityOptions> identity, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _maxFailures = identity.Value.Lockout.MaxFailedAccessAttempts;
        _lockoutTime = identity.Value.Lockout.DefaultLockoutTimeSpan;
    }

    /// <summary>The end of the lockout of <paramref name="normalizedName"/>, or null when it is not locked.</summary>
    public DateTimeOffset? LockoutEnd(string normalizedName)
    {
        var now = _time.GetUtcNow();
        lock (_sync)
            return _names.TryGetValue(normalizedName, out var entry) && entry.LockoutEnd > now ? entry.LockoutEnd : null;
    }

    /// <summary>
    /// Counts a wrong password for <paramref name="normalizedName"/>, which must not be locked
    /// (<see cref="LockoutEnd"/>); returns the end of the lockout when this failure locks it, else null.
    /// </summary>
    public DateTimeOffset? AccessFailed(string normalizedName)
    {
        var now = _time.GetUtcNow();
        lock (_sync)
        {
            if (!_names.TryGetValue(normalizedName, out var entry) || entry.IsOver(now))
            {
                MakeRoom(now);
                entry = new Entry();
                _names[normalizedName] = entry;
            }

            entry.LastFailure = now;
            if (++entry.Failures < _maxFailures)
                return null;

            // As Identity does on the last failure: locked, and the count starts again
            entry.Failures = 0;
            entry.LockoutEnd = now + _lockoutTime;
            return entry.LockoutEnd;
        }
    }

    /// <summary>The number of names held (for tests).</summary>
    public int Count
    {
        get
        {
            lock (_sync)
                return _names.Count;
        }
    }

    /// <summary>Under the lock: when full, forgets the names that are over, then the one with the oldest failure.</summary>
    private void MakeRoom(DateTimeOffset now)
    {
        if (_names.Count < Capacity)
            return;

        foreach (var over in _names.Where(n => n.Value.IsOver(now)).Select(n => n.Key).ToList())
            _names.Remove(over);

        if (_names.Count >= Capacity)
            _names.Remove(_names.MinBy(n => n.Value.LastFailure).Key);
    }

    private sealed class Entry
    {
        public int Failures;
        public DateTimeOffset LastFailure;
        public DateTimeOffset? LockoutEnd;

        /// <summary>Nothing left to remember: a lockout that ended, or failures older than the memory.</summary>
        public bool IsOver(DateTimeOffset now) =>
            LockoutEnd is { } end ? end <= now : now - LastFailure >= FailureMemory;
    }
}
