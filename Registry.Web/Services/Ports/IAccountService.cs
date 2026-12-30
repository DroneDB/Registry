using System.Threading.Tasks;
using Registry.Web.Exceptions;

namespace Registry.Web.Services.Ports;

/// <summary>What became of a request to make an account.</summary>
public enum AccountCreation
{
    /// <summary>The account exists now.</summary>
    Created,

    /// <summary>The address has an account: nothing was made.</summary>
    EmailExists,

    /// <summary>Another account has the user name, or the service refuses it: nothing was made.</summary>
    UserNameExists,

    /// <summary>The service refuses the address: nothing was made.</summary>
    EmailRefused,

    /// <summary>The service refuses the password: nothing was made.</summary>
    PasswordRefused
}

/// <summary>
/// The service of the website that makes the account of an invited person, on a server whose accounts are those of the
/// website.
/// </summary>
public interface IAccountService
{
    /// <summary>Makes the account. It is not repeated: a request without an answer may have made it.</summary>
    /// <exception cref="TransientException">The service cannot answer now.</exception>
    Task<AccountCreation> CreateAsync(string email, string userName, string password);
}
