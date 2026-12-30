using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Registry.Web.Services.Email;

namespace Registry.Web.Services.Ports;

/// <summary>
/// The brand an e-mail wears: the one of a customer when the e-mail is about that customer alone and the brand is shown
/// to others, null for the brand of the installation.
/// </summary>
public interface IBrandEmails
{
    /// <summary>The brand of an e-mail about the account of <paramref name="ownerId"/>.</summary>
    Task<EmailBranding?> OfOwnerAsync(string? ownerId, CancellationToken ct = default);

    /// <summary>
    /// The brand of an e-mail about the data of these organizations: a customer's only when they all have that one
    /// owner.
    /// </summary>
    Task<EmailBranding?> OfOrganizationsAsync(IReadOnlyCollection<string> orgSlugs, CancellationToken ct = default);
}
