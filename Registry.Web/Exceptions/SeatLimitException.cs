using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Registry.Web.Models.DTO;

namespace Registry.Web.Exceptions;

/// <summary>
/// The plan of the account that owns the organization has no free place for one more editor or viewer (HTTP 409,
/// <c>code: limit</c>): the body says the limits of the plan and how many places are taken.
/// </summary>
public sealed class SeatLimitException : CodedRefusalException
{
    /// <summary>The <c>code</c> of the refusal.</summary>
    public const string LimitCode = "limit";

    /// <summary>The member of the body with the limits and the counts.</summary>
    public const string LimitsMember = "limits";

    /// <param name="editor">The place that is missing is one of an editor, else of a viewer.</param>
    /// <param name="limits">The limits of the plan and the places taken now.</param>
    public SeatLimitException(bool editor, SeatLimitsDto limits)
        : base(StatusCodes.Status409Conflict, LimitCode,
            $"The plan of this account has no free place for another {(editor ? "editor" : "viewer")}",
            new Dictionary<string, object?> { [LimitsMember] = limits })
    {
        Limits = limits;
    }

    /// <summary>The limits of the plan and the places taken now.</summary>
    public SeatLimitsDto Limits { get; }
}
