using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Ports;
using Registry.Ports.Archives;
using Registry.Ports.DroneDB;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Brands;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.HeavyTasks.Tools;
using Registry.Web.Services.Hub;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Processing;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Features;

/// <summary>
/// One part of <see cref="FeaturesDto"/>, from one concern's settings and services: a new feature is a new section,
/// not one more dependency of a builder.
/// </summary>
public interface IFeatureSection
{
    Task FillAsync(FeaturesDto features);
}

/// <summary>The platform features the Hub adapts to (<c>GET /sys/features</c>, anonymous).</summary>
public sealed class FeaturesBuilder
{
    private readonly IReadOnlyList<IFeatureSection> _sections;

    public FeaturesBuilder(IEnumerable<IFeatureSection> sections) => _sections = [.. sections];

    public async Task<FeaturesDto> BuildAsync(CancellationToken ct = default)
    {
        var features = new FeaturesDto();
        foreach (var section in _sections)
        {
            ct.ThrowIfCancellationRequested();
            await section.FillAsync(features);
        }

        return features;
    }
}

/// <summary>Accounts: member and user management, e-mail sign-in, the storage limiter, the password policy.</summary>
public sealed class AccountFeatures : IFeatureSection
{
    private readonly AccountOptions _accounts;
    private readonly IdentityProviderOptions _identity;
    private readonly ILoginManager _loginManager;

    public AccountFeatures(IOptions<AccountOptions> accounts, IOptions<IdentityProviderOptions> identity,
        ILoginManager loginManager)
    {
        _accounts = accounts.Value;
        _identity = identity.Value;
        _loginManager = loginManager;
    }

    public Task FillAsync(FeaturesDto features)
    {
        features.OrganizationMemberManagement = _accounts.EnableOrganizationMemberManagement;
        features.Invitations = _accounts.EnableInvitations;
        features.AddMemberByName = _accounts.OnlyAdministratorsAddByName(_identity) ? "administrators" : "managers";
        // The active provider's capability: LDAP, Remote and any external provider report false
        features.UserManagement = _loginManager.Capabilities.SupportsLocalUserManagement;
        features.StorageLimiter = _accounts.EnableStorageLimiter;
        features.EmailSignIn = _identity.ExternalAuthAcceptsEmail;
        features.PasswordPolicy = _identity.PasswordPolicy is { } policy
            ? new PasswordPolicyDto
            {
                MinLength = policy.MinLength,
                RequireDigit = policy.RequireDigit,
                RequireUppercase = policy.RequireUppercase,
                RequireLowercase = policy.RequireLowercase,
                RequireNonAlphanumeric = policy.RequireNonAlphanumeric
            }
            : null;
        return Task.CompletedTask;
    }
}

/// <summary>
/// Brands and sites. On the site of a customer the Hub options carry the customer's brand, so it shows before sign-in;
/// this section runs after <see cref="HubFeatures"/>, whose options it replaces there.
/// </summary>
public sealed class SiteFeatures : IFeatureSection
{
    private readonly SiteAddresses _addresses;
    private readonly BrandReader _brands;
    private readonly IHttpContextAccessor _http;

    public SiteFeatures(SiteAddresses addresses, BrandReader brands, IHttpContextAccessor http)
    {
        _addresses = addresses;
        _brands = brands;
        _http = http;
    }

    public async Task FillAsync(FeaturesDto features)
    {
        features.Branding = _addresses.BrandsEnabled;
        features.SiteDomain = _addresses.BaseDomain;

        if (RequestSite.Of(_http.HttpContext) is not { } site || await _brands.OfAsync(site.OwnerId) is not { } brand)
            return;

        features.Site = brand;
        features.MainAddress = site.MainOrigin;
        features.HubOptions = features.HubOptions?.ForBrand(brand);
    }
}

/// <summary>The input rules and the system role names, each from its one definition (<see cref="InputRules"/>, <see cref="SystemRoles"/>).</summary>
public sealed class InputRuleFeatures : IFeatureSection
{
    public Task FillAsync(FeaturesDto features)
    {
        features.InputRules = InputRules.Describe();
        features.SystemRoles = [.. SystemRoles.Names];
        return Task.CompletedTask;
    }
}

/// <summary>E-mail: whether the server sends it, as <see cref="IEmailService"/> decides.</summary>
public sealed class EmailFeatures : IFeatureSection
{
    private readonly IEmailService _email;

    public EmailFeatures(IEmailService email) => _email = email;

    public Task FillAsync(FeaturesDto features)
    {
        features.EmailEnabled = _email.IsEnabled;
        return Task.CompletedTask;
    }
}

/// <summary>Downloads and exports: the limits, the bulk download threshold, the dataset thumbnail candidates.</summary>
public sealed class DownloadFeatures : IFeatureSection
{
    private readonly DownloadOptions _downloads;
    private readonly ThumbnailOptions _thumbnails;
    private readonly ProcessingPlatformSettings _platform;

    public DownloadFeatures(IOptions<DownloadOptions> downloads, IOptions<ThumbnailOptions> thumbnails,
        IOptions<ProcessingPlatformSettings> platform)
    {
        _downloads = downloads.Value;
        _thumbnails = thumbnails.Value;
        _platform = platform.Value;
    }

    public Task FillAsync(FeaturesDto features)
    {
        features.MaxConcurrentDownloadsPerUser = _downloads.MaxConcurrentDownloadsPerUser;
        features.DisableAnonymousBulkDownloads = _downloads.DisableAnonymousBulkDownloads;
        features.MaxExportSizeBytes = _downloads.MaxExportSizeBytes;
        features.MaxWcsCoverageSizePixels = _downloads.WcsCoverageSizeInForce();
        features.BulkDownloadAsyncThresholdBytes = _platform.BulkDownloadAsyncThresholdBytes;
        features.DatasetThumbnailCandidates = _thumbnails.Candidates;
        return Task.CompletedTask;
    }
}

/// <summary>Tasks: the tools with their gating for the caller, and the task states.</summary>
public sealed class TaskFeatures : IFeatureSection
{
    private readonly IHeavyToolRegistry _tools;
    private readonly IHeavyToolGating _gating;

    public TaskFeatures(IHeavyToolRegistry tools, IHeavyToolGating gating)
    {
        _tools = tools;
        _gating = gating;
    }

    public async Task FillAsync(FeaturesDto features)
    {
        // No organization here: the organization allow-list applies on the org-scoped tools endpoint
        var states = await Task.WhenAll(_tools.All.Select(t => _gating.EvaluateAsync(t.Id, orgSlug: null)));

        features.TaskTools =
        [
            .. _tools.All.Zip(states, (t, st) => new TaskToolInfoDto(t.Id, t.Version, t.Title,
                t.RequiredAccess.ToString(), t.ProducesArtifact, t.ResultExtension, st.Hidden, st.Disabled,
                st.DisabledMessage))
        ];
        features.TaskStates = [.. TaskStateCatalog.All.Select(s => new TaskStateInfoDto(s, TaskStateCatalog.IsTerminal(s)))];
    }
}

/// <summary>The nodes users add: whether they are on for the caller, as far as the switch and the roles tell.</summary>
public sealed class UserNodeFeatures : IFeatureSection
{
    private readonly UserNodeAccess _access;

    public UserNodeFeatures(UserNodeAccess access) => _access = access;

    public async Task FillAsync(FeaturesDto features)
    {
        // No organization here: the organization list applies on the routes of an organization
        features.UserNodesEnabled = await _access.EnabledAsync(orgSlug: null);
    }
}

/// <summary>The Hub: its options and the versions of the Hub, Registry and libddb.</summary>
public sealed class HubFeatures : IFeatureSection
{
    private readonly HubOptions _hub;
    private readonly IDdbWrapper _ddbWrapper;
    private readonly ILogger<HubFeatures> _logger;

    public HubFeatures(IOptions<HubOptions> hub, IDdbWrapper ddbWrapper, ILogger<HubFeatures> logger)
    {
        _hub = hub.Value;
        _ddbWrapper = ddbWrapper;
        _logger = logger;
    }

    public Task FillAsync(FeaturesDto features)
    {
        features.HubOptions = _hub;
        features.HubVersion = HubInfo.CurrentVersion;
        features.RegistryVersion = RegistryVersion.Current;
        features.DdbVersion = DdbVersion();
        return Task.CompletedTask;
    }

    private string? DdbVersion()
    {
        try
        {
            return LibddbVersion.Semver(_ddbWrapper.GetVersion());
        }
        catch (Exception ex)
        {
            // The Hub reads the features when it starts: the version is not worth failing them
            _logger.LogWarning(ex, "Cannot read the libddb version");
            return null;
        }
    }
}

/// <summary>The entry types: what libddb reports (<c>DDBGetEntryTypes</c>), passed through.</summary>
public sealed class EntryTypeFeatures : IFeatureSection
{
    private readonly IBuildArtifactResolver _builds;

    public EntryTypeFeatures(IBuildArtifactResolver builds) => _builds = builds;

    public Task FillAsync(FeaturesDto features)
    {
        features.EntryTypes =
        [
            .. _builds.EntryTypes.Select(t => new EntryTypeDto((int)t.Id, t.Name, t.Buildable, t.Thumbnail,
                [.. t.SidecarExtensions], [.. t.Roles]))
        ];
        return Task.CompletedTask;
    }
}

/// <summary>The archives Registry extracts into a dataset: the extractor's own rule, not a copy of it.</summary>
public sealed class ArchiveFeatures : IFeatureSection
{
    private readonly IArchiveExtractor _archives;

    public ArchiveFeatures(IArchiveExtractor archives) => _archives = archives;

    public Task FillAsync(FeaturesDto features)
    {
        features.ArchiveExtensions = [.. _archives.SupportedExtensions.Select(e => e.TrimStart('.'))];
        return Task.CompletedTask;
    }
}

/// <summary>The update check: whether it runs, and the hash that proves which deployment answers.</summary>
public sealed class UpdateCheckFeatures : IFeatureSection
{
    private readonly UpdateCheckOptions _options;
    private readonly IInstanceIdentity _identity;

    public UpdateCheckFeatures(IOptions<UpdateCheckOptions> options, IInstanceIdentity identity)
    {
        _options = options.Value;
        _identity = identity;
    }

    public Task FillAsync(FeaturesDto features)
    {
        features.UpdateCheckEnabled = _options.Enabled;
        features.InstanceHash = _identity.Current.Hash;
        return Task.CompletedTask;
    }
}
