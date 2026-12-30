using System.Collections.Generic;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using static Registry.Web.Services.Configuration.ConfigurationFields;

namespace Registry.Web.Services.Configuration;

/// <summary>The admin configuration sections of what the Hub shows: its options, the organization management, the thumbnails.</summary>
public sealed class HubSections : IConfigurationSectionBuilder
{
    private readonly ConfigurationView _view;

    public HubSections(ConfigurationView view)
    {
        _view = view;
    }

    public IEnumerable<PlacedSection> Build() =>
    [
        new(ConfigurationSection.HubOptions, BuildHubOptionsSection()),
        new(ConfigurationSection.OrgManagement, BuildOrgManagementSection()),
        new(ConfigurationSection.Sites, BuildSitesSection()),
        new(ConfigurationSection.Thumbnails, BuildThumbnailsSection())
    ];

    private ConfigurationSectionDataDto BuildHubOptionsSection()
    {
        var ho = _view.ConfiguredOrNull<HubOptions>();
        // The defaults in effect when appsettings-default.json has no such section are the class's (FR-ADM-14)
        var do_ = _view.Shipped<HubOptions>();
        return Section("HubOptions", "Hub Options",
            "UI branding, white-label customization, and feature visibility toggles.",
            [
                StringField("AppLogo", "App Logo",
                    "URL of the navbar logo. Use /branding/... for user-supplied assets.",
                    ho?.AppLogo, do_.AppLogo),

                StringField("AppLogoDark", "App Logo (dark theme)",
                    "URL of the navbar logo on the dark theme. When empty, the shipped banner uses its dark version and a custom App Logo is shown on both themes.",
                    ho?.AppLogoDark, do_.AppLogoDark),

                StringField("AppName", "App Name",
                    "Display name used as document title. Defaults to 'DroneDB' when null.",
                    ho?.AppName, do_.AppName),

                StringField("AppIcon", "App Icon",
                    "CSS icon class or URL shown next to app name. Defaults to 'icon-dronedb'.",
                    ho?.AppIcon, do_.AppIcon),

                BoolField("ShowRegistrationLink", "Show Registration Link",
                    "Whether to show the registration link on the login page.",
                    ho?.ShowRegistrationLink ?? true, do_.ShowRegistrationLink),

                StringField("PasswordResetUrl", "Password Reset URL",
                    "Web page where users reset a forgotten password. When set, the login page links to it.",
                    ho?.PasswordResetUrl, do_.PasswordResetUrl),

                StringField("PrivacyUrl", "Privacy URL",
                    "Privacy policy linked by the Hub. No link when empty.",
                    ho?.PrivacyUrl, do_.PrivacyUrl),

                StringField("TermsUrl", "Terms URL",
                    "Terms of use linked by the Hub. No link when empty.",
                    ho?.TermsUrl, do_.TermsUrl),

                StringField("AbuseUrl", "Abuse URL",
                    "Where abuse is reported. No link when empty.",
                    ho?.AbuseUrl, do_.AbuseUrl),

                StringField("PlansUrl", "Plans URL",
                    "Page of the plans. No link when empty.",
                    ho?.PlansUrl, do_.PlansUrl),

                BoolField("DisableDatasetCreation", "Disable Dataset Creation",
                    "Hides the 'New dataset' button and all dataset creation entry-points.",
                    ho?.DisableDatasetCreation ?? false, do_.DisableDatasetCreation),

                BoolField("DisableStorageInfo", "Disable Storage Info",
                    "Hides the per-user storage indicator in the header.",
                    ho?.DisableStorageInfo ?? false, do_.DisableStorageInfo),

                BoolField("DisableAccountManagement", "Disable Account Management",
                    "Hides account-management menu items. Useful with external auth.",
                    ho?.DisableAccountManagement ?? false, do_.DisableAccountManagement),

                StringField("SingleOrganization", "Single Organization",
                    "When set, routes users directly to this organization slug (single-tenant mode).",
                    ho?.SingleOrganization, do_.SingleOrganization),

                BoolField("ReadOnlyOrgs", "Read-Only Organizations",
                    "Hides organization create/delete/edit actions.",
                    ho?.ReadOnlyOrgs ?? false, do_.ReadOnlyOrgs),

                JsonField("Favicon", "Favicon / Web Manifest",
                    "Favicon and web manifest configuration: FaviconIco, Favicon16, Favicon32, AppleTouchIcon, Manifest, ThemeColor. Files should be placed under {StoragePath}/branding/.",
                    ho?.Favicon, do_.Favicon)
            ]);
    }

    private ConfigurationSectionDataDto BuildOrgManagementSection()
    {
        var account = _view.Configured<AccountOptions>();
        var accountDefault = _view.Shipped<AccountOptions>();
        return Section("OrgManagement", "Organization Management",
            "Controls for organization member management and default user organizations.",
            [
                BoolField("EnableOrganizationMemberManagement", "Enable Member Management",
                    "When enabled, organization owners can manage members. When disabled, only system admins can.",
                    account.EnableOrganizationMemberManagement, accountDefault.EnableOrganizationMemberManagement),

                BoolField("EnableInvitations", "Enable Invitations",
                    "Invitations by e-mail and the People page. Requires member management.",
                    account.EnableInvitations, accountDefault.EnableInvitations),

                BoolField("EnableDefaultUserOrganization", "Enable Default User Organization",
                    "When enabled, new users automatically get a personal default organization.",
                    account.EnableDefaultUserOrganization, accountDefault.EnableDefaultUserOrganization)
            ]);
    }

    private ConfigurationSectionDataDto BuildSitesSection()
    {
        var sites = _view.Configured<SiteOptions>();
        var sitesDefault = _view.Shipped<SiteOptions>();
        return Section("Sites", "Brands and Sites",
            "Brands of the owners and their sites at subdomains of one domain.",
            [
                BoolField("Enabled", "Enabled", "Turns brands and sites on.",
                    sites.Enabled, sitesDefault.Enabled),

                StringField("BaseDomain", "Base Domain",
                    "Domain the sites are subdomains of. Without it there are brands but no sites.",
                    sites.BaseDomain, sitesDefault.BaseDomain),

                ArrayField("ReservedNames", "Reserved Names",
                    "Subdomain names no owner may take, added to the ones the server keeps.",
                    sites.ReservedNames, sitesDefault.ReservedNames)
            ]);
    }

    private ConfigurationSectionDataDto BuildThumbnailsSection()
    {
        var host = _view.Configured<HostResourceOptions>().WithDefaults();
        var hostDefault = _view.Shipped<HostResourceOptions>().WithDefaults();
        var thumbnails = _view.Configured<ThumbnailOptions>();
        var thumbnailsDefault = _view.Shipped<ThumbnailOptions>();
        return Section("Thumbnails", "Thumbnails",
            "Remote thumbnail generator URL, default size, and candidate file names.",
            [
                StringField("RemoteThumbnailGeneratorUrl", "Remote Thumbnail Generator URL",
                    "URL of a remote thumbnail generator service. Null uses the local generator.",
                    thumbnails.RemoteThumbnailGeneratorUrl, thumbnailsDefault.RemoteThumbnailGeneratorUrl),

                SensitiveField("ThumbnailGeneratorToken", "Thumbnail Generator Token",
                    "Shared secret between the web server and the ThumbnailGenerator host. Generated on first start when empty.",
                    thumbnails.ThumbnailGeneratorToken, thumbnailsDefault.ThumbnailGeneratorToken),

                NumberField("DefaultThumbnailSize", "Default Thumbnail Size",
                    "Default thumbnail size in pixels when no size is specified.",
                    thumbnails.DefaultThumbnailSize, thumbnailsDefault.DefaultThumbnailSize,
                    unit: "pixels"),

                ArrayField("DatasetThumbnailCandidates", "Dataset Thumbnail Candidates",
                    "File names (in dataset root) considered as dataset thumbnail candidates, in priority order.",
                    thumbnails.Candidates, thumbnailsDefault.Candidates),

                NumberField("NativeConcurrency.Tiles", "Concurrent Tile Renders",
                    "Map tiles and map images rendered at once by this instance. 0 = half the CPU cores (at least 2).",
                    host.NativeConcurrency.Tiles, hostDefault.NativeConcurrency.Tiles, minValue: 0),

                NumberField("NativeConcurrency.Heavy", "Concurrent Thumbnail Renders",
                    "Thumbnails and coverages rendered at once by this instance. 0 = a quarter of the CPU cores (at least 1).",
                    host.NativeConcurrency.Heavy, hostDefault.NativeConcurrency.Heavy, minValue: 0)
            ]);
    }
}
