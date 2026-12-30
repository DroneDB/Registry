using System;

namespace Registry.Web.Services.ShareLinks;

/// <summary>The state of a share link: the one rule of when it has ended.</summary>
public static class ShareLinkState
{
    /// <summary>The end date of the link has not passed, or it has none.</summary>
    public const string Active = "active";

    /// <summary>The end date of the link has passed.</summary>
    public const string Ended = "ended";

    /// <summary>Whether a link whose end date is <paramref name="expiresAtUtc"/> has ended at <paramref name="now"/>.</summary>
    public static bool IsEnded(DateTime? expiresAtUtc, DateTimeOffset now) => expiresAtUtc <= now.UtcDateTime;

    /// <summary>The state of a link whose end date is <paramref name="expiresAtUtc"/> at <paramref name="now"/>.</summary>
    public static string Of(DateTime? expiresAtUtc, DateTimeOffset now) => IsEnded(expiresAtUtc, now) ? Ended : Active;
}
