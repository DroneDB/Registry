using System;

namespace Registry.Web.Data.Models;

/// <summary>
/// A share link of a dataset: the address <c>/s/{token}</c> that lets whoever has it (and its password, when it has one)
/// read the dataset until its end date. One dataset has many links; deleted with its dataset.
/// </summary>
public class DatasetShareLink
{
    /// <summary>Characters of <see cref="Token"/>.</summary>
    public const int TokenLength = 32;

    /// <summary>The longest <see cref="Name"/>.</summary>
    public const int NameMaxLength = 100;

    /// <summary>Id of the link (primary key).</summary>
    public Guid Id { get; set; }

    /// <summary>Id of the dataset the link reads.</summary>
    public int DatasetId { get; set; }

    /// <summary>The dataset the link reads.</summary>
    public Dataset Dataset { get; set; } = null!;

    /// <summary>The random text of the address. Kept as it is, so that an editor can copy the address again.</summary>
    public string Token { get; set; } = null!;

    /// <summary>What the editor calls the link, or null.</summary>
    public string? Name { get; set; }

    /// <summary>Hash of the password (ASP.NET Core Identity's password hasher), or null: no password.</summary>
    public string? PasswordHash { get; set; }

    /// <summary>Increases at each change or removal of the password: the sessions opened with the earlier one end.</summary>
    public int PasswordVersion { get; set; }

    /// <summary>Whether the Hub hides its download buttons from the visitors of the link.</summary>
    public bool HideDownloads { get; set; }

    /// <summary>When the link ends (UTC), or null: no end date.</summary>
    public DateTime? ExpiresAtUtc { get; set; }

    /// <summary>When the link was created (UTC).</summary>
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>User name of the creator.</summary>
    public string CreatedBy { get; set; } = null!;

    /// <summary>
    /// Counts the writes (1 once created). A concurrency token: a change that read an older version does not
    /// overwrite a newer one.
    /// </summary>
    public int Version { get; set; }
}
