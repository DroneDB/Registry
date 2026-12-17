using Registry.Web.Utilities.Auth;

namespace Registry.Web.Exceptions;

/// <summary>
/// The caller is not signed in (no credentials, or a token whose user no longer exists) and the request needs a user: the
/// one 401 of the API for that, with <see cref="AccessDeniedMessages.NotSignedIn"/> as the 401 of the authorization
/// middleware has it, and <c>noRetry: false</c> (signing in helps). <see cref="Utilities.ApiErrorResponder"/> adds the
/// <c>WWW-Authenticate</c> challenge to every 401 it writes. A permission refused to an anonymous caller
/// (<see cref="ForbiddenException"/>) is answered the same (<see cref="Utilities.ApiExceptionClassifier"/>).
/// </summary>
public sealed class NotSignedInException : UnauthorizedException
{
    public NotSignedInException() : base(AccessDeniedMessages.NotSignedIn, noRetry: false)
    {
    }
}
