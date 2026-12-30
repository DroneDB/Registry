using Microsoft.AspNetCore.Http;

namespace Registry.Web.Exceptions;

/// <summary>
/// The external login service accepted the credentials, but the account has no active plan or trial: 402. It is not a
/// <see cref="ForbiddenException"/>, which an anonymous request (as every sign-in is) reads as a 401.
/// </summary>
public class NoActivePlanException : RegistryException
{
    public NoActivePlanException()
        : this("Your account has no active plan or trial. Renew it on the website where you registered, then sign in again.")
    {
    }

    /// <param name="message">Client-facing message.</param>
    public NoActivePlanException(string message)
        : base(StatusCodes.Status402PaymentRequired, message, noRetry: true)
    {
    }
}
