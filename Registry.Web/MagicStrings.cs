namespace Registry.Web;

// This class is the definition of a bad idea
public static class MagicStrings
{
    public const string PublicOrganizationSlug = "public";
    public const string DefaultDatasetSlug = "default";
    public const string AnonymousUserName = "anonymous";
    public const string MaxStorageKey = "maxStorageMB";

    /// <summary>The e-mail address in the metadata an external login provider returns.</summary>
    public const string EmailKey = "email";

    public const string TileCacheSeed = "tile";
    public const string ThumbnailCacheSeed = "thumb";
    public const string BuildPendingTrackerCacheSeed = "build-pending-tracker";
    public const string TasksListCacheSeed = "tasks-list-v2"; // v2: rows with the owner of each task (the per-caller actions, D-024)
    public const string DatasetVisibilityCacheSeed = "dataset-visibility";
    public const string DatasetNameCacheSeed = "dataset-name";
    public const string OrganizationsListCacheSeed = "organizations-list";
    public const string DatasetsListCacheSeed = "datasets-list";
    public const string OgcRenderCacheSeed = "ogc-render";

    public const string AutoBuildServiceUserId = "auto-build-service";

    public const string IdentityConnectionName = "IdentityConnection";
    public const string RegistryConnectionName = "RegistryConnection";
    public const string HangfireConnectionName = "HangfireConnection";

    public const string HangFireUrl = "/hangfire";
    public const string SwaggerUrl = "/swagger";
    public const string ScalarUrl = "/scalar/v1";
    public const string QuickHealthUrl = "/quickhealth";
    public const string HealthUrl = "/health";

    /// <summary>
    /// Anonymous liveness probe (container HEALTHCHECK): the process serves HTTP, nothing more.
    /// Mapped by every HTTP host (web server and thumbnail generator), see <c>LivenessEndpoint</c>.
    /// </summary>
    public const string LivenessUrl = "/health/live";
    public const string VersionUrl = "/version";

    public const string DefaultHost = "localhost";
    public const string SpaRoot = "ClientApp";
    public const string DdbArchive = "ddb";
    public const string AppSettingsFileName = "appsettings.json";
    public const string AppSettingsDefaultFileName = "appsettings-default.json";

    /// <summary>The identity of the deployment, created at the first start (JSON, in the storage folder all nodes share).</summary>
    public const string InstanceIdFileName = ".instance-id";

    /// <summary>The public URL a request was served on, for the update check when no external URL is configured.</summary>
    public const string ObservedBaseUrlFileName = ".observed-base-url";

    /// <summary>What an administrator declared about the use of the deployment (the Hub's "Usage and contact").</summary>
    public const string UpdateCheckSettingsFileName = ".update-check-settings.json";

    /// <summary>The last update check result, the time of the last failure and the last version e-mailed about.</summary>
    public const string UpdateCheckCacheFileName = ".update-check-cache.json";

    /// <summary>
    /// The datasets the upgrade rescans have rescanned (JSON, in the storage folder all nodes share), so that a
    /// dataset is rescanned once (<see cref="Services.Initialization.UpgradeRescanStartupTask"/>).
    /// </summary>
    public const string UpgradeRescansFileName = ".upgrade-rescans.json";

    /// <summary>
    /// The lock file of the upgrade rescans, next to <see cref="UpgradeRescansFileName"/>: the instance that holds it
    /// open runs them; another instance on the same storage skips them and tries again at its next start.
    /// </summary>
    public const string UpgradeRescansLockFileName = ".upgrade-rescans.lock";

    /// <summary>The texts administrators gave to the editable e-mails, by template name (JSON, in the storage folder all nodes share).</summary>
    public const string EmailTemplatesFileName = ".email-templates.json";

    /// <summary>
    /// Marker file dropped inside the embedded Hub archive (and therefore in the
    /// extracted folder) carrying the Hub semantic version. Used by Registry to
    /// decide whether the on-disk Hub needs to be re-extracted after an upgrade.
    /// </summary>
    public const string HubVersionFile = "version.txt";

    /// <summary>
    /// Folder under <c>StoragePath</c> hosting user-supplied branding assets
    /// (logos, favicons, manifest). Preserved across Hub upgrades.
    /// </summary>
    public const string BrandingFolder = "branding";

    /// <summary>
    /// Folder under <c>StoragePath</c> for the files an organization owns (one subfolder per organization slug): the
    /// logos of its report templates. Not served as static files: the endpoints that read them check access first.
    /// </summary>
    public const string OrganizationAssetsFolder = "org-assets";

    /// <summary>The folder of the storage that holds the files of the brands, one folder for each brand.</summary>
    public const string BrandAssetsFolder = "brand-assets";

    /// <summary>
    /// URL prefix at which the branding folder is served.
    /// </summary>
    public const string BrandingUrlPrefix = "/branding";

    public const string DdbReleasesPageUrl = "https://github.com/DroneDB/DroneDB/releases";
    public const string DdbInstallPageUrl = "https://docs.dronedb.app/docs/self-hosting/install#native";
}