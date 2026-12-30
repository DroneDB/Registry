using Microsoft.AspNetCore.Http;

namespace Registry.Web.Exceptions;

/// <summary>The resource was there and is no longer available (HTTP 410): a share link that has ended.</summary>
public class GoneException : RegistryException
{
    public GoneException(string message) : base(StatusCodes.Status410Gone, message)
    {
    }
}
