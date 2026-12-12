using Registry.Web.Utilities.Auth;

namespace Registry.Web.Exceptions;

/// <summary>
/// The caller's account is deactivated: whatever it asked for, its session has ended (HTTP 403, as any refusal of a
/// signed-in caller). <see cref="Utilities.ApiErrorResponder"/> writes the <c>sessionEnded</c> member of the ProblemDetails
/// body, the one thing a client reads to end the session; the detail is
/// <see cref="AccessDeniedMessages.SessionEnded"/> and says nothing about the account, the dataset or the organization.
/// </summary>
public sealed class SessionEndedException : ForbiddenException
{
    public SessionEndedException() : base(AccessDeniedMessages.SessionEnded)
    {
    }
}
