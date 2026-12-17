using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Options;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;

namespace Registry.Web.Services.Processing;

/// <summary>
/// A template an administrator adds a node from: the service's name, its address, and where its users get a token. A preset
/// is not a node and never appears where a node is picked; a node made from it names it as its <c>provider</c>.
/// </summary>
/// <param name="Id">The id of the preset, lowercase; the <c>provider</c> of the nodes made from it.</param>
/// <param name="Title">The name of the service.</param>
/// <param name="Url">The address the preset gives its nodes.</param>
/// <param name="LockUrl">Whether the address is fixed: a node made from the preset gets it, whatever address a client sends.</param>
/// <param name="TokenHelpUrl">
/// The page where a user gets a token for the service. Its utm parameters tell the service that the visit comes from a Hub:
/// the Hub opens the link without a referrer. They are the same for every Hub and name neither the server nor the user.
/// </param>
public sealed record NodePreset(string Id, string Title, string Url, bool LockUrl, string? TokenHelpUrl);

/// <summary>
/// The presets the code ships (<c>webodm-lightning</c>) and what the operator allows of them. The list a user adds a node from
/// is empty while <see cref="ProcessingPlatformSettings.DisableBuiltInPresets"/> is on, and a node that names a built-in
/// preset is not added then; a node already stored from one keeps working, and a preset a configured node is linked to
/// still gives its help link, so a switch that hides the templates takes nothing away from what exists.
/// </summary>
public sealed class NodePresetCatalog
{
    /// <summary>The id of the WebODM Lightning preset.</summary>
    public const string WebodmLightningId = "webodm-lightning";

    private static readonly NodePreset[] BuiltIn =
    [
        new(WebodmLightningId, "WebODM Lightning", "https://spark1.webodm.net", LockUrl: true, "https://webodm.net/register?utm_source=dronedb-hub&utm_medium=referral&utm_campaign=webodm-lightning")
    ];

    private readonly bool _disabled;

    /// <summary>Initializes the catalog over the processing platform settings.</summary>
    public NodePresetCatalog(IOptions<ProcessingPlatformSettings> settings) => _disabled = settings.Value.DisableBuiltInPresets;

    /// <summary>The presets a user may add a node from: none while the built-in ones are disabled.</summary>
    public IReadOnlyList<NodePreset> Offered => _disabled ? [] : BuiltIn;

    /// <summary>
    /// The built-in preset with this id (without regard to letter case), offered or not; null when there is none. Static: what
    /// a preset is does not depend on the settings, only whether a new node may be made from it (<see cref="IsOffered"/>).
    /// </summary>
    public static NodePreset? Find(string? id) =>
        BuiltIn.FirstOrDefault(p => string.Equals(p.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a new node may be made from the preset <paramref name="id"/>: it exists and is offered.</summary>
    public bool IsOffered(string? id) => Offered.Any(p => string.Equals(p.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The offered presets, as the route lists them.</summary>
    public IReadOnlyList<NodePresetDto> Describe() =>
        [.. Offered.Select(p => new NodePresetDto(p.Id, p.Title, p.Url, p.LockUrl, p.TokenHelpUrl))];
}
