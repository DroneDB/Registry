using System;
using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace Registry.Web.Exceptions;

/// <summary>
/// The caller hit a per-user limit (HTTP 429) and may try again after <see cref="RetryAfterSeconds"/>,
/// e.g. the concurrent-download limit of <c>DownloadLimitMiddleware</c>.
/// </summary>
public class TooManyRequestsException : RegistryException
{
    private readonly int _retryAfterSeconds;

    public TooManyRequestsException(string message, int retryAfterSeconds)
        : base(StatusCodes.Status429TooManyRequests, message)
    {
        _retryAfterSeconds = retryAfterSeconds;
    }

    /// <inheritdoc />
    public override int? RetryAfterSeconds => _retryAfterSeconds;

    /// <summary>
    /// The one refusal of a sign-in over a limit, whichever limit it is: the attempts of the client address
    /// (<c>SignInThrottle</c>) or the lockout of the user name after too many wrong passwords, of an account or of a
    /// name that is none (<c>UnknownAccountLockout</c>). One text, status and wait for all of them, so the answer never
    /// tells which accounts exist; the text says how long to wait, as <c>Retry-After</c> does.
    /// </summary>
    public static TooManyRequestsException SignInAttempts(int retryAfterSeconds) =>
        new($"Too many sign-in attempts, try again in {WaitText(retryAfterSeconds)}", retryAfterSeconds);

    /// <summary><see cref="SignInAttempts(int)"/> of a user name locked out until <paramref name="lockoutEnd"/>.</summary>
    public static TooManyRequestsException SignInAttemptsUntil(DateTimeOffset? lockoutEnd) =>
        SignInAttempts(SecondsUntil(lockoutEnd));

    /// <summary>
    /// The refusal of the change of one's own password while the account is locked after too many wrong passwords,
    /// until <paramref name="lockoutEnd"/>. The caller is signed in, so naming the account's lockout tells nothing new.
    /// </summary>
    public static TooManyRequestsException WrongPasswordsUntil(DateTimeOffset? lockoutEnd)
    {
        var seconds = SecondsUntil(lockoutEnd);
        return new($"Too many wrong passwords, try again in {WaitText(seconds)}", seconds);
    }

    /// <summary>
    /// The refusal of the password of a share link over a limit: the attempts of the client address or those of the
    /// link. One text for both, with the wait, as <c>Retry-After</c> says it.
    /// </summary>
    public static TooManyRequestsException IncorrectLinkPasswords(int retryAfterSeconds) =>
        new($"Too many incorrect passwords, try again in {WaitText(retryAfterSeconds)}", retryAfterSeconds);

    /// <summary>
    /// A wait as a person reads it: whole seconds under a minute ("45 seconds", "1 second"), whole minutes from a
    /// minute on, rounded up so the text never promises less than <c>Retry-After</c> ("5 minutes" for 300 or 299).
    /// </summary>
    public static string WaitText(int seconds)
    {
        seconds = Math.Max(1, seconds);
        if (seconds < 60)
            return Plural(seconds, "second");
        return Plural((seconds + 59) / 60, "minute");
    }

    private static string Plural(int count, string unit) =>
        count.ToString(CultureInfo.InvariantCulture) + " " + unit + (count == 1 ? "" : "s");

    /// <summary>Whole seconds until <paramref name="end"/>, at least 1.</summary>
    private static int SecondsUntil(DateTimeOffset? end) =>
        Math.Max(1, (int)Math.Ceiling(((end ?? DateTimeOffset.UtcNow) - DateTimeOffset.UtcNow).TotalSeconds));
}
