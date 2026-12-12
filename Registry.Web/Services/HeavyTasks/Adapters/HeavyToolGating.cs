using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.HeavyTasks.Adapters;

/// <summary>
/// Config-driven implementation of <see cref="IHeavyToolGating"/>. Reads the per-tool
/// gating rules from <c>AppSettings:ProcessingPlatform:Tools</c> and resolves the
/// caller's roles through <see cref="IAuthManager"/>.
/// </summary>
public sealed class HeavyToolGating : IHeavyToolGating
{
    private readonly ProcessingPlatformSettings _settings;
    private readonly IAuthManager _authManager;

    private static readonly HeavyToolConfig DefaultConfig = new();

    public HeavyToolGating(IOptions<ProcessingPlatformSettings> settings, IAuthManager authManager)
    {
        _settings = settings.Value;
        _authManager = authManager;
    }

    public HeavyToolConfig GetConfig(string toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId) || _settings.Tools.Count == 0)
            return DefaultConfig;

        // Tool ids are kebab-case; match case-insensitively for robustness.
        foreach (var kv in _settings.Tools)
        {
            if (kv.Key.Equals(toolId, StringComparison.OrdinalIgnoreCase))
                return kv.Value ?? DefaultConfig;
        }

        return DefaultConfig;
    }

    public async Task<HeavyToolState> EvaluateAsync(string toolId, string? orgSlug)
    {
        var cfg = GetConfig(toolId);

        switch (cfg.Availability)
        {
            // Step 2: globally hidden.
            case HeavyToolAvailability.Hidden:
                return new HeavyToolState(Hidden: true, Disabled: false, DisabledMessage: null);
            // Step 3: globally disabled.
            case HeavyToolAvailability.Disabled:
                return new HeavyToolState(Hidden: false, Disabled: true,
                    DisabledMessage: cfg.DisabledMessage ?? "This tool is currently disabled.");
        }

        // Step 4: role allowlist.
        if (!await GatingAllowLists.RolesAllowedAsync(cfg.AllowedRoles, _authManager))
            return DenyByAllowlist(cfg,
                cfg.DisabledMessage ?? "You do not have the required role to use this tool.");

        // Step 5: organization allowlist (only when an org context is available).
        if (!GatingAllowLists.OrgAllowed(cfg.AllowedOrgs, orgSlug))
            return DenyByAllowlist(cfg,
                cfg.DisabledMessage ?? "This tool is not available for this organization.");

        // Step 6: fully available.
        return HeavyToolState.Enabled;
    }

    private static HeavyToolState DenyByAllowlist(HeavyToolConfig cfg, string message)
    {
        return cfg.HideWhenNotAllowed
            ? new HeavyToolState(Hidden: true, Disabled: false, DisabledMessage: null)
            : new HeavyToolState(Hidden: false, Disabled: true, DisabledMessage: message);
    }
}
