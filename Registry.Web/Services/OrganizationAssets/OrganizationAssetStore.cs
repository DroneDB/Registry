using System.IO;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Ports;
using Registry.Web.Models.Configuration;
using Registry.Web.Utilities;

namespace Registry.Web.Services.OrganizationAssets;

/// <summary>
/// The files an organization owns (a report-template logo, the logo of the organization), at
/// <c>{StoragePath}/org-assets/{orgSlug}/{fileName}</c>.
/// </summary>
public sealed class OrganizationAssetStore : AssetStore
{
    /// <summary>
    /// The file of the logo of the organization: it has no extension and no row in a database, so an organization has a
    /// logo exactly when this file exists, and a logo of another type replaces it instead of sitting beside it.
    /// </summary>
    public const string LogoFileName = "logo";

    public OrganizationAssetStore(IFileSystem fs, IOptions<StorageOptions> storage, ILogger<OrganizationAssetStore> logger)
        : base(fs, RootOf(storage.Value), logger)
    {
    }

    /// <summary>The folder that holds the folders of the organizations.</summary>
    public static string RootOf(StorageOptions storage) =>
        Path.GetFullPath(Path.Combine(storage.StoragePath ?? ".", MagicStrings.OrganizationAssetsFolder));

    /// <summary>Deletes every file of an organization (its folder), with the organization. A failure is logged, never thrown.</summary>
    public void DeleteOrganization(string orgSlug) => DeleteFolder(orgSlug);

    protected override bool IsKey(string key) => SlugRules.IsValid(key);
}
