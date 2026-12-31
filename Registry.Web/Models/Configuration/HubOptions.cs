using System.Text.Json.Serialization;
using Registry.Web.Models.DTO;

namespace Registry.Web.Models.Configuration;

/// <summary>
/// User-customizable Hub branding and UI options.
/// All values are surfaced to the Vue frontend through the
/// <see cref="Models.DTO.FeaturesDto"/> (<c>GET /sys/features</c>) and exposed at
/// runtime as <c>window.HubOptions</c>.
/// </summary>
/// <remarks>
/// Null properties are omitted from the JSON payload to preserve the
/// <c>HubOptions.X !== undefined</c> fallback semantics expected by the frontend.
/// </remarks>
public class HubOptions
{
    /// <summary>
    /// URL of the navbar logo. Use a path under <c>/branding/...</c> to point to a
    /// file dropped in <c>{StoragePath}/branding/</c>, or any absolute URL.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppLogo { get; set; }

    /// <summary>
    /// URL of the navbar logo on the dark colour scheme, same forms as <see cref="AppLogo"/>.
    /// When null, the shipped banner shows its own dark drawing and any other
    /// <see cref="AppLogo"/> is shown as it is on both schemes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppLogoDark { get; set; }

    /// <summary>
    /// Display name used as the document title and as fallback when no logo is set.
    /// When null, the frontend defaults to <c>DroneDB</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppName { get; set; }

    /// <summary>
    /// Optional CSS icon class shown next to the app name when no logo is configured.
    /// When null, the frontend defaults to <c>icon-dronedb</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppIcon { get; set; }

    /// <summary>
    /// Whether to show the registration link on the login page. Default is <c>true</c>.
    /// </summary>
    public bool ShowRegistrationLink { get; set; } = true;

    /// <summary>
    /// Web page (absolute <c>http</c> or <c>https</c> URL) where a user resets a forgotten password; the login page
    /// links to it when it is set. A blank value is not set.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PasswordResetUrl
    {
        get;
        set => field = NullWhenBlank(value);
    }

    /// <summary>The privacy policy (absolute <c>http</c> or <c>https</c> URL); no link without it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PrivacyUrl
    {
        get;
        set => field = NullWhenBlank(value);
    }

    /// <summary>The terms of use (absolute <c>http</c> or <c>https</c> URL); no link without it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TermsUrl
    {
        get;
        set => field = NullWhenBlank(value);
    }

    /// <summary>Where abuse is reported (absolute <c>http</c> or <c>https</c> URL); no link without it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AbuseUrl
    {
        get;
        set => field = NullWhenBlank(value);
    }

    /// <summary>The page of the plans (absolute <c>http</c> or <c>https</c> URL); no link without it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlansUrl
    {
        get;
        set => field = NullWhenBlank(value);
    }

    /// <summary>
    /// Hides every dataset creation entry-point in the UI when <c>true</c>.
    /// </summary>
    public bool DisableDatasetCreation { get; set; }

    /// <summary>
    /// Hides storage usage info in the header when <c>true</c>.
    /// </summary>
    public bool DisableStorageInfo { get; set; }

    /// <summary>
    /// Hides account-management entry-points in the UI when <c>true</c>.
    /// </summary>
    public bool DisableAccountManagement { get; set; }

    /// <summary>
    /// When set, the UI is locked to a single organization slug
    /// (typical of self-hosted single-tenant deployments).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SingleOrganization { get; set; }

    /// <summary>
    /// Hides organization-creation/edit entry-points when <c>true</c>.
    /// </summary>
    public bool ReadOnlyOrgs { get; set; }

    /// <summary>
    /// Optional favicon / web-manifest configuration. When null, the Hub falls
    /// back to whatever default favicon ships with the embedded ClientApp.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FaviconOptions? Favicon { get; set; }

    /// <summary>
    /// These options with the name, logos and icon of <paramref name="brand"/>, as the site of a customer shows them. The
    /// web manifest goes: it names the installation.
    /// </summary>
    public HubOptions ForBrand(BrandDto brand)
    {
        var options = (HubOptions)MemberwiseClone();
        options.AppName = brand.Name;
        options.AppIcon = null;
        options.AppLogo = brand.LogoUrl;
        options.AppLogoDark = brand.LogoDarkUrl;
        options.Favicon = new FaviconOptions
        {
            FaviconIco = brand.IconUrl ?? Favicon?.FaviconIco,
            Favicon16 = brand.IconUrl ?? Favicon?.Favicon16,
            Favicon32 = brand.IconUrl ?? Favicon?.Favicon32,
            AppleTouchIcon = brand.IconUrl ?? Favicon?.AppleTouchIcon,
            ThemeColor = brand.AccentColor
        };
        return options;
    }

    private static string? NullWhenBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
