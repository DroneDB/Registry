using System;
using System.Text.Json.Serialization;

namespace Registry.Web.Models.DTO;

/// <summary>A share link of a dataset, as its editors see it. It never carries the password or its hash.</summary>
public class ShareLinkDto
{
    /// <summary>Id of the link.</summary>
    public Guid Id { get; set; }

    /// <summary>The text of the address <c>/s/{token}</c>.</summary>
    public string Token { get; set; } = null!;

    /// <summary>What the editor calls the link, or null.</summary>
    public string? Name { get; set; }

    /// <summary>Whether the link asks for a password.</summary>
    public bool HasPassword { get; set; }

    /// <summary>Whether the Hub hides the download buttons from the visitors.</summary>
    public bool HideDownloads { get; set; }

    /// <summary>When the link ends (UTC), or null.</summary>
    public DateTime? ExpiresAt { get; set; }

    /// <summary><c>active</c> or <c>ended</c>.</summary>
    public string State { get; set; } = null!;

    /// <summary>When the link was created (UTC).</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>User name of the creator.</summary>
    public string CreatedBy { get; set; } = null!;

    /// <summary>The version a change of the link names.</summary>
    public int Version { get; set; }
}

/// <summary>A new share link.</summary>
public class ShareLinkCreateDto
{
    /// <summary>Optional name.</summary>
    public string? Name { get; set; }

    /// <summary>Optional password.</summary>
    public string? Password { get; set; }

    /// <summary>Optional end date, ISO 8601 (without an offset it is UTC).</summary>
    public string? ExpiresAt { get; set; }

    /// <summary>Whether the Hub hides the download buttons; required.</summary>
    public bool? HideDownloads { get; set; }
}

/// <summary>
/// The new values of a share link. <see cref="Name"/>, <see cref="ExpiresAt"/>, <see cref="HideDownloads"/> and
/// <see cref="Version"/> are required; a null name or end date means none.
/// </summary>
public class ShareLinkUpdateDto
{
    private string? _name;
    private string? _expiresAt;

    /// <summary>The name, or null.</summary>
    public string? Name
    {
        get => _name;
        set
        {
            _name = value;
            HasName = true;
        }
    }

    /// <summary>The end date, ISO 8601, or null.</summary>
    public string? ExpiresAt
    {
        get => _expiresAt;
        set
        {
            _expiresAt = value;
            HasExpiresAt = true;
        }
    }

    /// <summary>Whether the request has <see cref="Name"/> (null is a value).</summary>
    [JsonIgnore]
    public bool HasName { get; private set; }

    /// <summary>Whether the request has <see cref="ExpiresAt"/> (null is a value).</summary>
    [JsonIgnore]
    public bool HasExpiresAt { get; private set; }

    /// <summary>A new password; without it and <see cref="RemovePassword"/> the password stays.</summary>
    public string? Password { get; set; }

    /// <summary>True removes the password.</summary>
    public bool? RemovePassword { get; set; }

    /// <summary>Whether the Hub hides the download buttons.</summary>
    public bool? HideDownloads { get; set; }

    /// <summary>The version of the link the request changes.</summary>
    public int? Version { get; set; }
}

/// <summary>A visitor asks to open a share link.</summary>
public class ShareLinkOpenDto
{
    /// <summary>The token of the address.</summary>
    public string? Token { get; set; }

    /// <summary>The password, when the visitor was asked for it.</summary>
    public string? Password { get; set; }
}

/// <summary>The answer to a visitor who asks to open a share link.</summary>
public class ShareLinkOpenResultDto
{
    /// <summary><c>open</c>, or <c>password-required</c>.</summary>
    public string State { get; set; } = null!;

    /// <summary>Organization of the dataset, when the link is open.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OrgSlug { get; set; }

    /// <summary>The dataset, when the link is open.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DsSlug { get; set; }
}

/// <summary>
/// The property <c>sharedLink</c> of the root entry of a dataset: the caller reads it only through a share link.
/// </summary>
public class SharedLinkDto
{
    /// <summary>Whether the Hub hides the download buttons.</summary>
    public bool HideDownloads { get; set; }

    /// <summary>When the link ends (UTC), or null.</summary>
    public DateTime? ExpiresAt { get; set; }
}
