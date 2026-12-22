using System.Threading.Tasks;
using Registry.Web.Models.DTO;

namespace Registry.Web.Services.Ports;

/// <summary>
/// Login provider interface for checking access via credentials or token.
/// </summary>
public interface ILoginManager
{
    /// <summary>Checks the password of <paramref name="userName"/>.</summary>
    /// <exception cref="Registry.Web.Exceptions.NoActivePlanException">The password is right, but the account has no active plan or trial.</exception>
    /// <exception cref="Registry.Web.Exceptions.TransientException">The provider cannot answer now.</exception>
    Task<LoginResultDto> CheckAccess(string userName, string password);

    /// <summary>Checks a token of an external provider.</summary>
    /// <exception cref="Registry.Web.Exceptions.NoActivePlanException">The token is right, but the account has no active plan or trial.</exception>
    /// <exception cref="Registry.Web.Exceptions.TransientException">The provider cannot answer now.</exception>
    Task<LoginResultDto> CheckAccess(string token);

    /// <summary>
    /// Describes what this provider allows to manage locally.
    /// Every implementation must declare this explicitly: <see cref="Registry.Web.Services.Managers.LocalLoginManager"/> returns
    /// <see cref="AuthProviderCapabilities.Local"/>, while external providers (LDAP/Remote) return
    /// <see cref="AuthProviderCapabilities.External"/>. No default is provided so that callers and
    /// test doubles are forced to choose an explicit capability set.
    /// </summary>
    AuthProviderCapabilities Capabilities { get; }
}