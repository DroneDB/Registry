using Microsoft.AspNetCore.DataProtection;
using Registry.Web.Utilities;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>
/// Encrypts the token of a processing node a user stored (an organization's node, a personal token for a shared-token node)
/// before it is written to the database, and decrypts it where it is used. The token is a credential for somebody's
/// compute account: only its ciphertext is stored, and it is decrypted for each use and never kept.
/// </summary>
public interface INodeCredentialProtector
{
    /// <summary>Encrypts a token. Returns a Base64-encoded ciphertext.</summary>
    /// <param name="plaintext">The token to encrypt.</param>
    /// <returns>The protected token.</returns>
    string Protect(string plaintext);

    /// <summary>Decrypts a ciphertext made by <see cref="Protect"/>; throws when it is not one.</summary>
    /// <param name="ciphertext">The protected token.</param>
    /// <returns>The token.</returns>
    string Unprotect(string ciphertext);
}

/// <summary>
/// <see cref="INodeCredentialProtector"/> backed by ASP.NET Core Data Protection, in a purpose of its own, so a node token
/// cannot be read as an import credential or the other way round. The key ring is the one every host shares
/// (<c>DataProtectionExtensions.AddSharedDataProtection</c>), so the host that runs a task decrypts what the web host
/// encrypted.
/// </summary>
public sealed class NodeCredentialProtector : INodeCredentialProtector
{
    /// <summary>The Data Protection purpose of the tokens of the nodes users add.</summary>
    public const string Purpose = "Registry.NodeOdx.Credentials.v1";

    private readonly IDataProtector _protector;

    /// <summary>Initializes the protector over the shared data protection provider.</summary>
    /// <param name="provider">The shared data protection provider.</param>
    public NodeCredentialProtector(IDataProtectionProvider provider) => _protector = provider.CreateProtector(Purpose);

    /// <inheritdoc />
    public string Protect(string plaintext) => _protector.Protect(plaintext);

    /// <inheritdoc />
    public string Unprotect(string ciphertext) => _protector.UnprotectStored(ciphertext, NodeSentences.TokenUnreadable);
}
