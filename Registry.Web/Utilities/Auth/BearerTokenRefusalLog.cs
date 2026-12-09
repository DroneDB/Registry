using System;
using System.Linq;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Serilog.Core;
using Serilog.Events;

namespace Registry.Web.Utilities.Auth;

/// <summary>
/// A bearer token the server refuses (malformed, signed with another key, expired) is a 401 and one line of the log:
/// the JWT bearer handler's "Bearer was not authenticated. Failure message: ..." with the reason of IdentityModel, at
/// Information, which it writes for every refusal. Before that line the handler writes its own record of the same
/// refusal ("Failed to validate the token.") with the whole exception of IdentityModel, a stack trace of its internals
/// for what is a client's input and says nothing the line does not: this filter leaves that record out, and only it.
/// An error of the handler that is not a refusal of the token keeps its record and its exception.
/// </summary>
public sealed class BearerTokenRefusalLog : ILogEventFilter
{
    /// <summary>The category the JWT bearer handler logs with, its type name.</summary>
    internal static readonly string HandlerCategory = typeof(JwtBearerHandler).FullName!;

    /// <summary>The event name of the handler's record of a refused token.</summary>
    internal const string TokenValidationFailedEvent = "TokenValidationFailed";

    /// <summary>Whether <paramref name="logEvent"/> is kept: all but the handler's record of a refused token.</summary>
    public bool IsEnabled(LogEvent logEvent) => !IsHandlerRecordOfARefusedToken(logEvent);

    internal static bool IsHandlerRecordOfARefusedToken(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);

        return logEvent.Properties.TryGetValue(Constants.SourceContextPropertyName, out var source) &&
               source is ScalarValue { Value: string category } &&
               string.Equals(category, HandlerCategory, StringComparison.Ordinal) &&
               logEvent.Properties.TryGetValue("EventId", out var eventId) &&
               eventId is StructureValue structure &&
               structure.Properties.Any(p => p.Name == "Name" &&
                                             p.Value is ScalarValue { Value: TokenValidationFailedEvent });
    }
}
