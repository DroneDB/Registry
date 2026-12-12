using System;
using System.Collections.Generic;
using System.Linq;
using Registry.Web.Models.Configuration;

namespace Registry.Web.Services.Import;

/// <summary>
/// What one family of outbound requests is allowed to reach: whether private addresses are open to it, the hosts that are
/// exempt from the block, how its refusals are worded and what a refusal is called in the log. <see cref="SsrfGuard"/>
/// applies a policy to the addresses a host resolves to; the imports and the processing nodes users add each have their
/// own, built from their own keys, so a host opened to one is not opened to the other.
/// </summary>
public sealed class SsrfPolicy
{
    private readonly Func<bool> _allowPrivateNetworks;
    private readonly Func<IEnumerable<string>?> _allowedHosts;
    private readonly Func<string, string> _blockedMessage;

    private SsrfPolicy(string subject, Func<bool> allowPrivateNetworks, Func<IEnumerable<string>?> allowedHosts,
        Func<string, string> blockedMessage)
    {
        Subject = subject;
        _allowPrivateNetworks = allowPrivateNetworks;
        _allowedHosts = allowedHosts;
        _blockedMessage = blockedMessage;
    }

    /// <summary>What the requests of the policy are called in the log of a refused address (for example <c>Import</c>).</summary>
    public string Subject { get; }

    /// <summary>
    /// The policy of the imports: <see cref="ImportSettings.SsrfAllowPrivateNetworks"/> and
    /// <see cref="ImportSettings.SsrfAllowedHosts"/>, read when a host is judged, so a change of the settings object is seen.
    /// </summary>
    public static SsrfPolicy ForImport(ImportSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new SsrfPolicy("Import", () => settings.SsrfAllowPrivateNetworks, () => settings.SsrfAllowedHosts,
            SsrfGuard.BlockedHostMessage);
    }

    /// <summary>
    /// The policy of the processing nodes users add: <see cref="ProcessingPlatformSettings.AllowPrivateNetworkNodes"/> and
    /// <see cref="ProcessingPlatformSettings.SsrfAllowedHosts"/> (the keys of the processing platform, not the import's).
    /// </summary>
    public static SsrfPolicy ForNodes(ProcessingPlatformSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new SsrfPolicy("Processing node", () => settings.AllowPrivateNetworkNodes, () => settings.SsrfAllowedHosts,
            _ => "This address is on a private or local network, which this Hub does not allow.");
    }

    /// <summary>
    /// Whether <paramref name="host"/> is exempt from the block: private addresses are allowed for every host, or the host
    /// is listed (compared as a whole, without regard to letter case). An exempt host is still resolved: the caller
    /// connects to the result.
    /// </summary>
    public bool Bypasses(string host) =>
        _allowPrivateNetworks() ||
        (_allowedHosts() is { } allowed && allowed.Contains(host, StringComparer.OrdinalIgnoreCase));

    /// <summary>The message of the refusal of <paramref name="host"/>: what the user is told, with no technical detail.</summary>
    public string BlockedMessage(string host) => _blockedMessage(host);
}
