using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using Microsoft.Extensions.Options;
using Registry.Ports.DroneDB;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.Email;
using Registry.Web.Services.Email;

namespace Registry.Web.Hosting;

// The rules of the options. They are the checks Program.VerifySettings ran on the storage
// folder's file before the host started, unchanged, so a configuration that started before starts now;
// they now see the effective configuration (file, environment, command line) and run at host start
// (ValidateOnStart) and in --check. Messages name the configuration key.

/// <summary>Collects the failures of one options class.</summary>
internal sealed class OptionsFailures
{
    private readonly List<string> _failures = [];

    public OptionsFailures Check(bool valid, string failure)
    {
        if (!valid)
            _failures.Add(failure);
        return this;
    }

    public ValidateOptionsResult Result() =>
        _failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(_failures);

    public static string Key(string name) => RegistryOptions.SectionName + ":" + name;

    public static bool AtLeastOneMinute(TimeSpan? value) => value is not { TotalMinutes: < 1 };

    public static bool IsWebAddress(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url) &&
        (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps);
}

internal sealed class AuthTokenOptionsValidator : IValidateOptions<AuthTokenOptions>
{
    public ValidateOptionsResult Validate(string? name, AuthTokenOptions options) => new OptionsFailures()
        .Check(!string.IsNullOrWhiteSpace(options.Secret),
            $"{OptionsFailures.Key(nameof(AuthTokenOptions.Secret))} is empty (the first start of a storage folder generates it)")
        .Check(options.TokenExpirationInDays >= 1,
            $"{OptionsFailures.Key(nameof(AuthTokenOptions.TokenExpirationInDays))} is not valid (must be greater than 0)")
        .Check(!string.IsNullOrWhiteSpace(options.AuthCookieName),
            $"{OptionsFailures.Key(nameof(AuthTokenOptions.AuthCookieName))} is empty")
        .Result();
}

internal sealed class IdentityProviderOptionsValidator : IValidateOptions<IdentityProviderOptions>
{
    public ValidateOptionsResult Validate(string? name, IdentityProviderOptions options)
    {
        var admin = options.DefaultAdmin;
        var ldap = options.LdapSettings;
        var ldapKey = OptionsFailures.Key(nameof(IdentityProviderOptions.LdapSettings));

        return new OptionsFailures()
            .Check(admin is { Email: not null, Password: not null, UserName: not null },
                $"{OptionsFailures.Key(nameof(IdentityProviderOptions.DefaultAdmin))} is not valid (Email, UserName and Password are required)")
            .Check(!options.LdapEnabled || !options.ExternalAuthEnabled,
                $"Cannot enable both LDAP ({ldapKey}:Enabled) and external authentication ({OptionsFailures.Key(nameof(IdentityProviderOptions.ExternalAuthUrl))}) simultaneously")
            .Check(!options.ExternalAuthAcceptsEmail || options.ExternalAuthEnabled,
                $"{OptionsFailures.Key(nameof(IdentityProviderOptions.ExternalAuthAcceptsEmail))} requires {OptionsFailures.Key(nameof(IdentityProviderOptions.ExternalAuthUrl))}")
            .Check(!options.LdapEnabled || !string.IsNullOrWhiteSpace(ldap!.Server),
                $"{ldapKey}:Server is required when LDAP is enabled")
            .Check(!options.LdapEnabled || !string.IsNullOrWhiteSpace(ldap!.BaseDn),
                $"{ldapKey}:BaseDn is required when LDAP is enabled")
            .Check(!options.LdapEnabled || (!string.IsNullOrWhiteSpace(ldap!.SearchFilter) &&
                                            ldap.SearchFilter.Contains("{0}", StringComparison.Ordinal)),
                $"{ldapKey}:SearchFilter must contain the '{{0}}' placeholder for the username")
            .Check(!options.ExternalAuthSendsPlans || options.ExternalAuthEnabled,
                $"{OptionsFailures.Key(nameof(IdentityProviderOptions.ExternalAuthSendsPlans))} requires {OptionsFailures.Key(nameof(IdentityProviderOptions.ExternalAuthUrl))}")
            .Check(string.IsNullOrWhiteSpace(options.ExternalAccountUrl) ||
                   OptionsFailures.IsWebAddress(options.ExternalAccountUrl),
                $"{OptionsFailures.Key(nameof(IdentityProviderOptions.ExternalAccountUrl))} is not valid (must be an absolute http or https URL)")
            .Check(string.IsNullOrEmpty(options.ExternalAccountSecret) ||
                   options.ExternalAccountSecret.Length >= IdentityProviderOptions.MinAccountSecretLength,
                $"{OptionsFailures.Key(nameof(IdentityProviderOptions.ExternalAccountSecret))} is too short (at least {IdentityProviderOptions.MinAccountSecretLength} characters)")
            .Result();
    }
}

/// <summary>
/// Invitations: they add members, with an external sign-in service they need its account service, and their e-mails need
/// the public address for the link.
/// </summary>
internal sealed class AccountOptionsValidator : IValidateOptions<AccountOptions>
{
    private readonly IOptions<IdentityProviderOptions> _identity;
    private readonly IOptions<SmtpSettings> _smtp;
    private readonly IOptions<HttpHostOptions> _http;

    public AccountOptionsValidator(IOptions<IdentityProviderOptions> identity, IOptions<SmtpSettings> smtp,
        IOptions<HttpHostOptions> http)
    {
        _identity = identity;
        _smtp = smtp;
        _http = http;
    }

    public ValidateOptionsResult Validate(string? name, AccountOptions options)
    {
        if (!options.EnableInvitations)
            return ValidateOptionsResult.Success;

        var identity = _identity.Value;
        var key = OptionsFailures.Key(nameof(AccountOptions.EnableInvitations));
        var external = identity.ExternalAuthEnabled;

        return new OptionsFailures()
            .Check(options.EnableOrganizationMemberManagement,
                $"{key} requires {OptionsFailures.Key(nameof(AccountOptions.EnableOrganizationMemberManagement))}")
            .Check(!external || !string.IsNullOrWhiteSpace(identity.ExternalAccountUrl),
                $"{key} with an external sign-in service requires {OptionsFailures.Key(nameof(IdentityProviderOptions.ExternalAccountUrl))}")
            .Check(!external || !string.IsNullOrWhiteSpace(identity.ExternalAccountSecret),
                $"{key} with an external sign-in service requires {OptionsFailures.Key(nameof(IdentityProviderOptions.ExternalAccountSecret))}")
            .Check(!external || identity.ExternalAuthAcceptsEmail,
                $"{key} with an external sign-in service requires {OptionsFailures.Key(nameof(IdentityProviderOptions.ExternalAuthAcceptsEmail))}")
            // Without it no invitation could be sent: the Host header of a request can be forged, so it makes no link
            .Check(!_smtp.Value.Enabled || EmailLinks.WebUrl(_http.Value.ExternalUrlOverride) != null,
                $"{key} with e-mail ({OptionsFailures.Key("Smtp")}:{nameof(SmtpSettings.Enabled)}) requires {OptionsFailures.Key(nameof(HttpHostOptions.ExternalUrlOverride))}, " +
                "the public http or https address that the links in the e-mails start with")
            .Result();
    }
}

internal sealed class StorageOptionsValidator : IValidateOptions<StorageOptions>
{
    public ValidateOptionsResult Validate(string? name, StorageOptions options) => new OptionsFailures()
        .Check(!string.IsNullOrWhiteSpace(options.DatasetsPath),
            $"{OptionsFailures.Key(nameof(StorageOptions.DatasetsPath))} is empty")
        .Check(!string.IsNullOrWhiteSpace(options.CachePath),
            $"{OptionsFailures.Key(nameof(StorageOptions.CachePath))} is empty")
        .Result();
}

internal sealed class CachingOptionsValidator : IValidateOptions<CachingOptions>
{
    public ValidateOptionsResult Validate(string? name, CachingOptions options) => new OptionsFailures()
        .Check(OptionsFailures.AtLeastOneMinute(options.ThumbnailsCacheExpiration),
            $"{OptionsFailures.Key(nameof(CachingOptions.ThumbnailsCacheExpiration))} is not valid (must be at least 1 minute)")
        .Check(OptionsFailures.AtLeastOneMinute(options.TilesCacheExpiration),
            $"{OptionsFailures.Key(nameof(CachingOptions.TilesCacheExpiration))} is not valid (must be at least 1 minute)")
        .Check(OptionsFailures.AtLeastOneMinute(options.DatasetVisibilityCacheExpiration),
            $"{OptionsFailures.Key(nameof(CachingOptions.DatasetVisibilityCacheExpiration))} is not valid (must be at least 1 minute)")
        .Check(OptionsFailures.AtLeastOneMinute(options.ClearCacheInterval),
            $"{OptionsFailures.Key(nameof(CachingOptions.ClearCacheInterval))} is not valid (must be at least 1 minute)")
        .Result();
}

internal sealed class HttpHostOptionsValidator : IValidateOptions<HttpHostOptions>
{
    public ValidateOptionsResult Validate(string? name, HttpHostOptions options)
    {
        var failures = new OptionsFailures()
            .Check(string.IsNullOrWhiteSpace(options.ExternalUrlOverride) ||
                   Uri.TryCreate(options.ExternalUrlOverride, UriKind.Absolute, out _),
                $"{OptionsFailures.Key(nameof(HttpHostOptions.ExternalUrlOverride))} is not a valid URL");

        // An invalid entry stops the start-up: ignoring it would silently stop trusting the proxy and
        // key every client on the proxy address
        foreach (var entry in TrustedProxies.InvalidProxies(options))
            failures.Check(false,
                $"{OptionsFailures.Key(nameof(HttpHostOptions.KnownProxies))} contains an invalid IP address: '{entry}'");
        foreach (var entry in TrustedProxies.InvalidNetworks(options))
            failures.Check(false,
                $"{OptionsFailures.Key(nameof(HttpHostOptions.KnownNetworks))} contains an invalid CIDR network: '{entry}'");

        return failures.Result();
    }
}

internal sealed class ShareOptionsValidator : IValidateOptions<ShareOptions>
{
    public ValidateOptionsResult Validate(string? name, ShareOptions options) => new OptionsFailures()
        .Check(options.BatchTokenLength >= 8,
            $"{OptionsFailures.Key(nameof(ShareOptions.BatchTokenLength))} is not valid (must be at least 8)")
        .Check(options.UploadBatchTimeout.TotalMinutes >= 1,
            $"{OptionsFailures.Key(nameof(ShareOptions.UploadBatchTimeout))} is not valid (must be at least 1 minute)")
        .Check(options.RandomDatasetNameLength >= 8,
            $"{OptionsFailures.Key(nameof(ShareOptions.RandomDatasetNameLength))} is not valid (must be at least 8)")
        .Result();
}

/// <summary>
/// The ages of the cache cleanup: libddb accepts whole days from 0 to <see cref="CacheCleanupOptions.MaxDays"/> and
/// refuses the whole cleanup for any other, so a wrong value stops the start instead of failing every night.
/// </summary>
internal sealed class JobScheduleOptionsValidator : IValidateOptions<JobScheduleOptions>
{
    public ValidateOptionsResult Validate(string? name, JobScheduleOptions options) => new OptionsFailures()
        .Check(IsCacheAge(options.CacheCleanupTileDays), CacheAgeFailure(nameof(JobScheduleOptions.CacheCleanupTileDays)))
        .Check(IsCacheAge(options.CacheCleanupDownloadDays), CacheAgeFailure(nameof(JobScheduleOptions.CacheCleanupDownloadDays)))
        .Check(IsCacheAge(options.CacheCleanupDsmDays), CacheAgeFailure(nameof(JobScheduleOptions.CacheCleanupDsmDays)))
        .Check(IsCacheAge(options.CacheCleanupTempDays), CacheAgeFailure(nameof(JobScheduleOptions.CacheCleanupTempDays)))
        .Result();

    private static bool IsCacheAge(int days) => days is >= 0 and <= CacheCleanupOptions.MaxDays;

    private static string CacheAgeFailure(string key) =>
        $"{OptionsFailures.Key(key)} is not valid (must be between 0 and {CacheCleanupOptions.MaxDays} days)";
}

/// <summary>The keys of <c>AppSettings:HostBudget</c> (a new section, so new rules break nothing).</summary>
internal sealed class HostResourceOptionsValidator : IValidateOptions<HostResourceOptions>
{
    public ValidateOptionsResult Validate(string? name, HostResourceOptions options)
    {
        var budget = options.HostBudget;
        var key = OptionsFailures.Key(nameof(HostResourceOptions.HostBudget));

        return new OptionsFailures()
            .Check(budget.Cores >= 0, $"{key}:Cores must not be negative")
            .Check(budget.MemoryMb >= 0, $"{key}:MemoryMb must not be negative")
            .Check(budget.WebServers >= 0 && budget.ProcessingNodes >= 0 && budget.ThumbnailGenerators >= 0,
                $"{key}: the process counts must not be negative")
            .Check(budget.WebServerWeight > 0 && budget.ProcessingNodeWeight > 0 && budget.ThumbnailGeneratorWeight > 0,
                $"{key}: the weights must be greater than 0")
            .Check(budget.IoThreads >= 0, $"{key}:IoThreads must not be negative")
            .Result();
    }
}

/// <summary>The update check: an HTTPS endpoint and a known e-mail mode (the cron needs no rule: Hangfire reads it).</summary>
internal sealed class UpdateCheckOptionsValidator : IValidateOptions<UpdateCheckOptions>
{
    public ValidateOptionsResult Validate(string? name, UpdateCheckOptions options) => new OptionsFailures()
        .Check(Uri.TryCreate(options.UpdateCheckEndpoint, UriKind.Absolute, out var endpoint) &&
               endpoint.Scheme == Uri.UriSchemeHttps,
            $"{OptionsFailures.Key(nameof(UpdateCheckOptions.UpdateCheckEndpoint))} is not valid (must be an absolute HTTPS URL)")
        .Check(options.EmailMode != null,
            $"{OptionsFailures.Key(nameof(UpdateCheckOptions.UpdateCheckEmail))} is not valid (must be security, all or off)")
        .Result();
}

/// <summary>The Hub options: the links the Hub opens are web addresses.</summary>
internal sealed class HubOptionsValidator : IValidateOptions<HubOptions>
{
    public ValidateOptionsResult Validate(string? name, HubOptions options)
    {
        var failures = new OptionsFailures();
        foreach (var (key, value) in new[]
                 {
                     (nameof(HubOptions.PasswordResetUrl), options.PasswordResetUrl),
                     (nameof(HubOptions.PrivacyUrl), options.PrivacyUrl),
                     (nameof(HubOptions.TermsUrl), options.TermsUrl),
                     (nameof(HubOptions.AbuseUrl), options.AbuseUrl),
                     (nameof(HubOptions.PlansUrl), options.PlansUrl)
                 })
            failures.Check(value is null || OptionsFailures.IsWebAddress(value),
                $"{OptionsFailures.Key("HubOptions")}:{key} is not valid (must be an absolute http or https URL)");

        return failures.Result();
    }
}

/// <summary>
/// The sites: the base domain is a domain name alone, it comes with the main address (where a site that may not be shown
/// redirects, and what e-mails link to), and no reserved name is blank.
/// </summary>
internal sealed class SiteOptionsValidator : IValidateOptions<SiteOptions>
{
    private readonly IOptions<HttpHostOptions> _http;

    public SiteOptionsValidator(IOptions<HttpHostOptions> http) => _http = http;

    private static string Key(string name) => $"{OptionsFailures.Key("Sites")}:{name}";

    public ValidateOptionsResult Validate(string? name, SiteOptions options) => new OptionsFailures()
        .Check(!options.Enabled || string.IsNullOrWhiteSpace(options.BaseDomain) ||
               OptionsFailures.IsWebAddress(_http.Value.ExternalUrlOverride),
            $"{Key(nameof(SiteOptions.BaseDomain))} requires {OptionsFailures.Key(nameof(HttpHostOptions.ExternalUrlOverride))} " +
            "(an absolute http or https URL: the main address)")
        .Check(string.IsNullOrWhiteSpace(options.BaseDomain) ||
               Uri.CheckHostName(options.BaseDomain) == UriHostNameType.Dns && options.BaseDomain.Contains('.'),
            $"{Key(nameof(SiteOptions.BaseDomain))} is not valid (must be a domain name, such as example.com, without " +
            "scheme, port or path)")
        .Check(options.ReservedNames?.All(entry => !string.IsNullOrWhiteSpace(entry)) != false,
            $"{Key(nameof(SiteOptions.ReservedNames))} has a blank entry")
        .Result();
}

/// <summary>The thumbnail generator fails closed: without the shared token its endpoint would read files for anyone.</summary>
internal sealed class ThumbnailGeneratorTokenValidator : IValidateOptions<ThumbnailOptions>
{
    public ValidateOptionsResult Validate(string? name, ThumbnailOptions options) => new OptionsFailures()
        .Check(!string.IsNullOrWhiteSpace(options.ThumbnailGeneratorToken),
            $"{OptionsFailures.Key(nameof(ThumbnailOptions.ThumbnailGeneratorToken))} is not set: set it to the value " +
            "the web server uses (both read the same appsettings.json)")
        .Result();
}

/// <summary>A processing node shares the job storage with the web server: an in-memory storage is the node's own.</summary>
internal sealed class ProcessingNodeDataStoreValidator : IValidateOptions<DataStoreOptions>
{
    public ValidateOptionsResult Validate(string? name, DataStoreOptions options) => new OptionsFailures()
        .Check(options.HangfireProvider != HangfireProvider.InMemory,
            $"{OptionsFailures.Key(nameof(DataStoreOptions.HangfireProvider))} InMemory is not supported for a processing node")
        .Result();
}

/// <summary>The outgoing e-mail server: checked only when e-mail is enabled.</summary>
internal sealed class SmtpSettingsValidator : IValidateOptions<SmtpSettings>
{
    private static readonly string SmtpKey = OptionsFailures.Key("Smtp");

    public ValidateOptionsResult Validate(string? name, SmtpSettings options)
    {
        if (!options.Enabled)
            return ValidateOptionsResult.Success;

        return new OptionsFailures()
            .Check(!string.IsNullOrWhiteSpace(options.Host),
                $"{SmtpKey}:{nameof(SmtpSettings.Host)} is required when e-mail is enabled")
            .Check(options.Port is >= 1 and <= 65535,
                $"{SmtpKey}:{nameof(SmtpSettings.Port)} is not valid (must be between 1 and 65535)")
            .Check(Enum.IsDefined(options.Security),
                $"{SmtpKey}:{nameof(SmtpSettings.Security)} is not valid (StartTls, SslOnConnect or None)")
            .Check(EmailAddress.IsValid(options.FromAddress),
                $"{SmtpKey}:{nameof(SmtpSettings.FromAddress)} is required when e-mail is enabled and must be one address (name@domain)")
            .Check(options.ReplyTo == null || EmailAddress.IsValid(options.ReplyTo),
                $"{SmtpKey}:{nameof(SmtpSettings.ReplyTo)} is not one address (name@domain)")
            .Check(string.IsNullOrEmpty(options.UserName) == string.IsNullOrEmpty(options.Password),
                $"{SmtpKey}:{nameof(SmtpSettings.UserName)} and {SmtpKey}:{nameof(SmtpSettings.Password)} must be set together (or both left empty for no authentication)")
            .Check(options.TimeoutSeconds >= 1,
                $"{SmtpKey}:{nameof(SmtpSettings.TimeoutSeconds)} is not valid (must be greater than 0)")
            .Result();
    }
}

/// <summary>The build notification e-mails: the digest window stays between one minute and one hour.</summary>
internal sealed class BuildNotificationOptionsValidator : IValidateOptions<BuildNotificationOptions>
{
    public ValidateOptionsResult Validate(string? name, BuildNotificationOptions options) => new OptionsFailures()
        .Check(options.DigestMinutes is >= BuildNotificationOptions.MinDigestMinutes and <= BuildNotificationOptions.MaxDigestMinutes,
            $"{OptionsFailures.Key("BuildNotifications")}:{nameof(BuildNotificationOptions.DigestMinutes)} is not valid " +
            $"(must be between {BuildNotificationOptions.MinDigestMinutes} and {BuildNotificationOptions.MaxDigestMinutes})")
        .Result();
}

/// <summary>
/// The jobs console: the interval of its live picture stays between one second and one minute, every level of the health
/// rules is a positive number or a percentage, and no warning level is above the failure level of the same rule.
/// </summary>
internal sealed class JobsConsoleSettingsValidator : IValidateOptions<JobsConsoleSettings>
{
    private static string Key(string name) => $"{OptionsFailures.Key("JobsConsole")}:{name}";

    public ValidateOptionsResult Validate(string? name, JobsConsoleSettings options)
    {
        var health = options.Health;
        var failures = new OptionsFailures()
            .Check(options.SnapshotIntervalSeconds is >= JobsConsoleSettings.MinSnapshotIntervalSeconds
                    and <= JobsConsoleSettings.MaxSnapshotIntervalSeconds,
                $"{Key(nameof(JobsConsoleSettings.SnapshotIntervalSeconds))} is not valid (must be between " +
                $"{JobsConsoleSettings.MinSnapshotIntervalSeconds} and {JobsConsoleSettings.MaxSnapshotIntervalSeconds})");

        AtLeastOne(failures, nameof(health.ServerHeartbeatWarningMinutes), health.ServerHeartbeatWarningMinutes);
        AtLeastOne(failures, nameof(health.HostLostMinutes), health.HostLostMinutes);
        AtLeastOne(failures, nameof(health.QueueLatencyWarningMinutes), health.QueueLatencyWarningMinutes);
        AtLeastOne(failures, nameof(health.LongRunFactor), health.LongRunFactor);
        AtLeastOne(failures, nameof(health.LongRunMinimumMinutes), health.LongRunMinimumMinutes);
        AtLeastOne(failures, nameof(health.LongRunWithoutP95Hours), health.LongRunWithoutP95Hours);
        AtLeastOne(failures, nameof(health.FailureRateWarningMinimumFailures), health.FailureRateWarningMinimumFailures);
        AtLeastOne(failures, nameof(health.RecurringLateMinutes), health.RecurringLateMinutes);

        Percent(failures, nameof(health.FailureRateWarningPercent), health.FailureRateWarningPercent);
        Percent(failures, nameof(health.FailureRateFailurePercent), health.FailureRateFailurePercent);
        Percent(failures, nameof(health.IdHeadroomWarningPercent), health.IdHeadroomWarningPercent);
        Percent(failures, nameof(health.IdHeadroomFailurePercent), health.IdHeadroomFailurePercent);
        Percent(failures, nameof(health.DiskFreeWarningPercent), health.DiskFreeWarningPercent);

        Ordered(failures, nameof(health.ServerHeartbeatFailureMinutes), health.ServerHeartbeatWarningMinutes,
            health.ServerHeartbeatFailureMinutes);
        Ordered(failures, nameof(health.QueueLatencyFailureMinutes), health.QueueLatencyWarningMinutes,
            health.QueueLatencyFailureMinutes);
        Ordered(failures, nameof(health.FailureRateFailurePercent), health.FailureRateWarningPercent,
            health.FailureRateFailurePercent);
        Ordered(failures, nameof(health.FailureRateFailureMinimumFailures), health.FailureRateWarningMinimumFailures,
            health.FailureRateFailureMinimumFailures);
        Ordered(failures, nameof(health.IdHeadroomFailurePercent), health.IdHeadroomWarningPercent,
            health.IdHeadroomFailurePercent);

        return failures.Result();
    }

    private static string HealthKey(string name) => Key($"{nameof(JobsConsoleSettings.Health)}:{name}");

    private static void AtLeastOne(OptionsFailures failures, string name, int value) =>
        failures.Check(value >= 1, $"{HealthKey(name)} is not valid (must be greater than 0)");

    private static void Percent(OptionsFailures failures, string name, int value) =>
        failures.Check(value is >= 0 and <= 100, $"{HealthKey(name)} is not valid (must be between 0 and 100)");

    private static void Ordered(OptionsFailures failures, string failureName, int warning, int failure) =>
        failures.Check(failure >= warning,
            $"{HealthKey(failureName)} is not valid (must not be below the warning level, {warning})");
}

/// <summary>
/// The processing platform: an archive is extracted with at least one file entry allowed, and the keys of the nodes users
/// add (limits, host lists, the shared-token nodes of the configuration) are ones the feature can run with.
/// </summary>
internal sealed class ProcessingPlatformSettingsValidator : IValidateOptions<ProcessingPlatformSettings>
{
    private static string Key(string name) => $"{OptionsFailures.Key("ProcessingPlatform")}:{name}";

    public ValidateOptionsResult Validate(string? name, ProcessingPlatformSettings options)
    {
        var failures = new OptionsFailures()
            .Check(options.MaxArchiveEntries >= 1,
                $"{Key(nameof(ProcessingPlatformSettings.MaxArchiveEntries))} is not valid (must be greater than 0)")
            .Check(options.MaxNodesPerOrganization >= 1,
                $"{Key(nameof(ProcessingPlatformSettings.MaxNodesPerOrganization))} is not valid (must be greater than 0; " +
                $"turn {nameof(ProcessingPlatformSettings.AllowUserNodes)} off to have no user nodes)")
            .Check(options.NodeProbeMinIntervalSeconds >= 1,
                $"{Key(nameof(ProcessingPlatformSettings.NodeProbeMinIntervalSeconds))} is not valid (must be greater than 0)")
            .Check(options.RemoteNodeRequestTimeoutSeconds >= 1,
                $"{Key(nameof(ProcessingPlatformSettings.RemoteNodeRequestTimeoutSeconds))} is not valid (must be greater than 0)")
            .Check(options.MaxConcurrentTasksOnUserDefinedNodes is null or >= 1,
                $"{Key(nameof(ProcessingPlatformSettings.MaxConcurrentTasksOnUserDefinedNodes))} is not valid " +
                "(must be greater than 0, or not set)");

        CheckList(failures, nameof(ProcessingPlatformSettings.AllowedRoles), options.AllowedRoles, hosts: false);
        CheckList(failures, nameof(ProcessingPlatformSettings.AllowedOrgs), options.AllowedOrgs, hosts: false);
        CheckList(failures, nameof(ProcessingPlatformSettings.NodeAllowedHosts), options.NodeAllowedHosts, hosts: true);
        CheckList(failures, nameof(ProcessingPlatformSettings.SsrfAllowedHosts), options.SsrfAllowedHosts, hosts: true);

        for (var i = 0; i < (options.NodeOdx?.Count ?? 0); i++)
        {
            var node = options.NodeOdx![i];
            var at = $"{Key(nameof(ProcessingPlatformSettings.NodeOdx))}:{i}";
            failures
                .Check(node is not null, $"{at} is empty")
                .Check(node is null || node.MaxImages is null or >= 1,
                    $"{at}:{nameof(NodeOdxNodeConfig.MaxImages)} is not valid (must be greater than 0, or not set)")
                .Check(node is null || node.PresetId is null || !string.IsNullOrWhiteSpace(node.PresetId),
                    $"{at}:{nameof(NodeOdxNodeConfig.PresetId)} is blank (leave it out to link no preset)")
                // The id is the key of each user's token for the node
                .Check(node is null || !node.RequiresUserToken || node.Id is null || node.Id.Trim().Length <= 64,
                    $"{at}:{nameof(NodeOdxNodeConfig.Id)} is too long (at most 64 characters when " +
                    $"{nameof(NodeOdxNodeConfig.RequiresUserToken)} is true)")
                // One URL for every user, each with a token of their own: a token of the entry would be everybody's
                .Check(node is null || !node.RequiresUserToken || string.IsNullOrWhiteSpace(node.Token),
                    $"{at}:{nameof(NodeOdxNodeConfig.Token)} must be empty when " +
                    $"{nameof(NodeOdxNodeConfig.RequiresUserToken)} is true (each user stores their own token)");
        }

        return failures.Result();
    }

    // Entries a list can hold: no blank entry; a host is a name or an address, not a URL or a host with a port
    private static void CheckList(OptionsFailures failures, string key, string[]? entries, bool hosts)
    {
        foreach (var entry in entries ?? [])
        {
            failures.Check(!string.IsNullOrWhiteSpace(entry), $"{Key(key)} has a blank entry");
            if (hosts && !string.IsNullOrWhiteSpace(entry))
                failures.Check(entry.IndexOfAny(['/', '\\', '?', '#', '@', ' ']) < 0 && !entry.Contains("://"),
                    $"{Key(key)} entry '{entry}' is not a host (a name or an address, without scheme or path)");
        }
    }
}

/// <summary>The reverse proxies whose forwarded headers are trusted (<see cref="HttpHostOptions"/>).</summary>
public static class TrustedProxies
{
    /// <summary>The configured proxies (default applied) as addresses; invalid entries are left out (the validator reports them).</summary>
    public static IReadOnlyList<IPAddress> Proxies(HttpHostOptions options) =>
        Entries(options.KnownProxies ?? HttpHostOptions.DefaultKnownProxies)
            .Select(entry => IPAddress.TryParse(entry, out var address) ? address : null)
            .OfType<IPAddress>().ToList();

    /// <summary>The configured networks; invalid entries are left out (the validator reports them).</summary>
    public static IReadOnlyList<System.Net.IPNetwork> Networks(HttpHostOptions options) =>
        Entries(options.KnownNetworks ?? [])
            .Select(entry => System.Net.IPNetwork.TryParse(entry, out var network) ? (System.Net.IPNetwork?)network : null)
            .OfType<System.Net.IPNetwork>().ToList();

    internal static IEnumerable<string?> InvalidProxies(HttpHostOptions options) =>
        (options.KnownProxies ?? []).Where(entry => entry == null || !IPAddress.TryParse(entry.Trim(), out _));

    internal static IEnumerable<string?> InvalidNetworks(HttpHostOptions options) =>
        (options.KnownNetworks ?? []).Where(entry => entry == null || !System.Net.IPNetwork.TryParse(entry.Trim(), out _));

    private static IEnumerable<string> Entries(IEnumerable<string?> entries) =>
        entries.Where(entry => entry != null).Select(entry => entry!.Trim());
}
