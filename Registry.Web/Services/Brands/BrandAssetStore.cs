using System;
using System.IO;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Ports;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.OrganizationAssets;
using Registry.Web.Services.Organizations;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Brands;

/// <summary>
/// The files of the brands, at <c>{StoragePath}/brand-assets/{brandId}/{file}</c>. A file has no extension and no row in
/// a database: a brand has a logo exactly when the file exists.
/// </summary>
public sealed class BrandAssetStore : AssetStore
{
    public const string Logo = "logo";
    public const string LogoDark = "logo-dark";

    /// <summary>The PNG of the logo that e-mails show: mail programs block SVG.</summary>
    public const string LogoMail = "logo-mail";

    public const string Icon = "icon";

    public BrandAssetStore(IFileSystem fs, IOptions<StorageOptions> storage, ILogger<BrandAssetStore> logger)
        : base(fs, Path.GetFullPath(Path.Combine(storage.Value.StoragePath ?? ".", MagicStrings.BrandAssetsFolder)), logger)
    {
    }

    /// <summary>Whether <paramref name="file"/> is one of the files a brand has.</summary>
    public static bool IsFile(string file) => file is Logo or LogoDark or LogoMail or Icon;

    /// <summary>The folder of the brand <paramref name="id"/>.</summary>
    public static string KeyOf(Guid id) => id.ToString("D");

    /// <summary>The file of the brand, or null when it is not there.</summary>
    public FileInfo? InfoOf(Guid id, string file) => InfoOf(KeyOf(id), file);

    /// <summary>
    /// Where the file of the brand is, relative to the server, with its version so that a browser keeps it until it
    /// changes; null when the brand does not have it.
    /// </summary>
    public string? UrlOf(Guid id, string file) => InfoOf(id, file) is { } info
        ? $"/{RoutesHelper.BrandsRadix}/{KeyOf(id)}/{file}?v={OrganizationLogoLinks.VersionOf(info)}"
        : null;

    protected override bool IsKey(string key) => Guid.TryParseExact(key, "D", out var id) && key == KeyOf(id);
}
