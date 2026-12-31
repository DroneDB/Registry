using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Registry.Web.Data.Models;

namespace Registry.Web.Data;

/// <summary>
/// The facets of the model that depend on the provider, which an <see cref="IEntityTypeConfiguration{TEntity}"/> cannot tell
/// (it does not know the provider): applied once, after every entity is configured.
/// </summary>
internal static class ProviderModelFacets
{
    /// <summary>The binary collation of the MySQL and MariaDB character set the Registry uses.</summary>
    internal const string MySqlBinaryCollation = "utf8mb4_bin";

    /// <summary>
    /// MySQL and MariaDB compare text without regard to letter case unless the column says otherwise, and SQLite compares it
    /// binary. The title key of a processing node is lowercased by the application, which is what tells two titles apart:
    /// its column compares binary on MySQL, so the unique index calls two keys the same only when the application does.
    /// The id of an upload is the client's, compared as it is written (as SQLite and the application compare it): an id
    /// that differs from another in letter case only is another upload. The token of a share link is random text in both
    /// cases: a token that differs in letter case only opens no link. The hash of the token of an invitation compares
    /// binary for the same reason, and its address because it is stored in lower case and the application compares it as
    /// written: an address that differs in an accent only is another person. The names of the custom
    /// subdomains are stored in lower case and compared as they are.
    /// </summary>
    /// <param name="model">The model being built.</param>
    /// <param name="database">The database of the context, which says the provider.</param>
    internal static void Apply(IMutableModel model, DatabaseFacade database)
    {
        if (!database.IsMySql())
            return;

        model.FindEntityType(typeof(OrganizationProcessingNode))!
            .FindProperty(nameof(OrganizationProcessingNode.TitleKey))!
            .SetCollation(MySqlBinaryCollation);
        model.FindEntityType(typeof(UploadReceiptRecord))!
            .FindProperty(nameof(UploadReceiptRecord.UploadId))!
            .SetCollation(MySqlBinaryCollation);
        model.FindEntityType(typeof(DatasetShareLink))!
            .FindProperty(nameof(DatasetShareLink.Token))!
            .SetCollation(MySqlBinaryCollation);
        model.FindEntityType(typeof(OrganizationInvitation))!
            .FindProperty(nameof(OrganizationInvitation.TokenHash))!
            .SetCollation(MySqlBinaryCollation);
        model.FindEntityType(typeof(CustomerBrand))!
            .FindProperty(nameof(CustomerBrand.Subdomain))!
            .SetCollation(MySqlBinaryCollation);
        model.FindEntityType(typeof(ReleasedSubdomain))!
            .FindProperty(nameof(ReleasedSubdomain.Name))!
            .SetCollation(MySqlBinaryCollation);
        model.FindEntityType(typeof(OrganizationInvitation))!
            .FindProperty(nameof(OrganizationInvitation.Email))!
            .SetCollation(MySqlBinaryCollation);
    }
}
