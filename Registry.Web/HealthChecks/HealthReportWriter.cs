using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HealthChecks.UI.Client;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Registry.Web.HealthChecks;

/// <summary>
/// The writer of the full health report (<c>/health</c>): the JSON of the health checks UI, with the value of every
/// data key that names a credential (a password, a secret, a token, a key of an API, a credential) replaced by
/// <see cref="Redacted"/>. A check may put what it worked with in its data to explain a failure; the report goes to
/// whoever holds the monitor token as well as to the administrators, and a credential is never part of it.
/// </summary>
public static class HealthReportWriter
{
    /// <summary>What the report shows instead of a credential.</summary>
    public const string Redacted = "[redacted]";

    // Parts of a data key that make it a credential, compared without regard to case
    private static readonly string[] CredentialParts = ["password", "passwd", "secret", "token", "apikey", "api_key",
        "credential", "privatekey", "private_key"];

    /// <summary>Writes <paramref name="report"/> with its credentials redacted.</summary>
    public static Task WriteAsync(HttpContext context, HealthReport report) =>
        UIResponseWriter.WriteHealthCheckUIResponse(context, Redact(report));

    /// <summary>Whether the data key <paramref name="key"/> names a credential.</summary>
    public static bool IsCredential(string key) =>
        CredentialParts.Any(part => key.Contains(part, StringComparison.OrdinalIgnoreCase));

    /// <summary><paramref name="report"/> with the value of every credential of its entries' data redacted.</summary>
    public static HealthReport Redact(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var entries = report.Entries.ToDictionary(item => item.Key, item => Redact(item.Value), StringComparer.Ordinal);
        return new HealthReport(entries, report.Status, report.TotalDuration);
    }

    private static HealthReportEntry Redact(HealthReportEntry entry)
    {
        if (!entry.Data.Keys.Any(IsCredential))
            return entry;

        var data = entry.Data.ToDictionary(item => item.Key,
            item => IsCredential(item.Key) ? Redacted : item.Value, StringComparer.Ordinal);
        return new HealthReportEntry(entry.Status, entry.Description, entry.Duration, entry.Exception,
            data, entry.Tags);
    }
}
