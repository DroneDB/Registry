using System;
using Registry.Web.Data;
using Serilog.Core;
using Serilog.Events;

namespace Registry.Web.Hosting;

/// <summary>
/// EF Core logs a save that the database refused at Error ("An exception occurred in the database while saving
/// changes", with the exception) before the code that saved sees the exception. A broken unique
/// key is a lost race for a unique value (two requests checked that a slug was free and both saved it): the code answers
/// it as the request that found the value taken, a client error, so the line of EF Core is not one of the server's
/// errors. The filter drops those lines of EF Core only: a unique key that no code answers still ends the request as a
/// 500, which the API logs with its exception, and every other failure of a save keeps the line of EF Core.
/// </summary>
public static class UniqueKeyRaceLogFilter
{
    private const string EntityFrameworkCategory = "Microsoft.EntityFrameworkCore.";

    /// <summary>Whether <paramref name="logEvent"/> is the line of EF Core about a save that broke a unique key.</summary>
    public static bool IsEntityFrameworkLineOfALostRace(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);

        return logEvent.Exception != null &&
               logEvent.Properties.TryGetValue(Constants.SourceContextPropertyName, out var source) &&
               source is ScalarValue { Value: string category } &&
               category.StartsWith(EntityFrameworkCategory, StringComparison.Ordinal) &&
               UniqueKeyViolation.Is(logEvent.Exception);
    }
}
