using System;
using System.Globalization;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;

namespace Registry.Web.Services.ShareLinks;

/// <summary>The rules of the fields of a share link. Each refusal names the field of the request.</summary>
public static class ShareLinkRules
{
    /// <summary>The most links one dataset has, ended ones included.</summary>
    public const int MaxLinksPerDataset = 50;

    public const int PasswordMinLength = 8;
    public const int PasswordMaxLength = 128;

    // ISO 8601, with or without the seconds and their fraction; K is "Z", an offset or nothing
    private static readonly string[] DateFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
        "yyyy-MM-dd'T'HH:mmK",
        "yyyy-MM-dd"
    ];

    /// <summary>The name to store: trimmed, null when empty.</summary>
    /// <exception cref="InvalidFieldException">It is too long.</exception>
    public static string? Name(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        return trimmed.Length <= DatasetShareLink.NameMaxLength
            ? trimmed
            : throw new InvalidFieldException("name",
                $"The name must have {DatasetShareLink.NameMaxLength} characters or fewer");
    }

    /// <summary>The password as it was given; null is none.</summary>
    /// <exception cref="InvalidFieldException">It is too short or too long.</exception>
    public static string? Password(string? password) =>
        password == null || password.Length is >= PasswordMinLength and <= PasswordMaxLength
            ? password
            : throw new InvalidFieldException("password",
                $"The password must have {PasswordMinLength} to {PasswordMaxLength} characters");

    /// <summary>
    /// The end date to store: UTC (a date without an offset is UTC already), in whole milliseconds; null is none.
    /// </summary>
    /// <exception cref="InvalidFieldException">It is not an ISO 8601 date.</exception>
    public static DateTime? ExpiresAt(string? expiresAt)
    {
        if (expiresAt == null)
            return null;

        if (!DateTimeOffset.TryParseExact(expiresAt, DateFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsed))
            throw new InvalidFieldException("expiresAt", "The end date must be an ISO 8601 date and time");

        var ticks = parsed.UtcTicks;
        return new DateTime(ticks - ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
    }

    /// <summary>Refuses an end date a request sets or changes that is not later than <paramref name="now"/>.</summary>
    /// <param name="expiresAt">The end date of the request.</param>
    /// <param name="stored">The end date the link has: a request may repeat it, also when it has passed.</param>
    /// <param name="now">The time of the request.</param>
    /// <exception cref="InvalidFieldException">The new date is not in the future.</exception>
    public static void EnsureFuture(DateTime? expiresAt, DateTime? stored, DateTimeOffset now)
    {
        if (expiresAt != stored && ShareLinkState.IsEnded(expiresAt, now))
            throw new InvalidFieldException("expiresAt", "The end date must be in the future");
    }

    /// <summary>A field the request must have.</summary>
    /// <exception cref="InvalidFieldException">The request does not have it.</exception>
    public static T Required<T>(T? value, string field) where T : struct =>
        value ?? throw Missing(field);

    /// <summary>The refusal of a request without <paramref name="field"/>.</summary>
    public static InvalidFieldException Missing(string field) => new(field, $"{field} is required");
}
