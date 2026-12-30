using System;

namespace Registry.Web.Data.Models;

/// <summary>
/// The brand of an owner account and the custom subdomain it has. One for each owner; the files of the brand are in the
/// storage folder, under its id.
/// </summary>
public class CustomerBrand
{
    /// <summary>The longest <see cref="Name"/>.</summary>
    public const int NameMaxLength = 100;

    /// <summary>The length of <see cref="AccentColor"/>: <c>#rrggbb</c>.</summary>
    public const int AccentColorLength = 7;

    /// <summary>The longest <see cref="Subdomain"/>: one label of a host name.</summary>
    public const int SubdomainMaxLength = 63;

    /// <summary>Id of the brand (primary key); it names the brand and its files to other people.</summary>
    public Guid Id { get; set; }

    /// <summary>Id of the owner of the account.</summary>
    public string OwnerId { get; set; } = null!;

    /// <summary>The name shown to other people.</summary>
    public string Name { get; set; } = null!;

    /// <summary>The accent colour, as <c>#rrggbb</c> in lower case.</summary>
    public string AccentColor { get; set; } = null!;

    /// <summary>The name of the custom subdomain (one label, lower case), or null.</summary>
    public string? Subdomain { get; set; }

    /// <summary>An administrator of the server stopped the site. It stays when the name changes or goes.</summary>
    public bool Stopped { get; set; }

    /// <summary>Raised by each change of the name or the colour, so a change made from an older page is refused.</summary>
    public int Version { get; set; }

    /// <summary>When the brand was first saved (UTC).</summary>
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>When the brand, its files or its subdomain last changed (UTC).</summary>
    public DateTime UpdatedAtUtc { get; set; }
}
