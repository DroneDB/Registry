using System;
using Microsoft.Extensions.Caching.Memory;
using Registry.Web.Services.Caching;

namespace Registry.Web.Services.ShareLinks;

/// <summary>
/// What the access check of a link session needs of its link, as it is in the database.
/// </summary>
/// <param name="LinkId">The link.</param>
/// <param name="DatasetId">The dataset the link reads.</param>
/// <param name="PasswordVersion">The version of the password a session must have been opened with.</param>
/// <param name="ExpiresAtUtc">The end date of the link, or null.</param>
/// <param name="HideDownloads">Whether the Hub hides the download buttons from the visitors.</param>
public sealed record ShareLinkSnapshot(
    Guid LinkId,
    int DatasetId,
    int PasswordVersion,
    DateTime? ExpiresAtUtc,
    bool HideDownloads);

/// <summary>
/// Process-wide store of <see cref="ShareLinkSnapshot"/>s (singleton), null for a link that does not exist. A change
/// of a link drops its record at once; another process serves the earlier one for <see cref="Expiration"/> at most.
/// That time is a promise to the editor who revokes a link, so it is fixed and no setting changes it.
/// </summary>
public sealed class ShareLinkCache(IMemoryCache cache)
    : GenerationCache<ShareLinkSnapshot?>(cache, "share-link:", Expiration)
{
    /// <summary>How long the record of a link is served.</summary>
    public static readonly TimeSpan Expiration = TimeSpan.FromSeconds(30);

    /// <summary>The key of a link.</summary>
    public static string KeyOf(Guid linkId) => linkId.ToString("N");

    /// <summary>Drops the record of the link: it was created, changed or deleted.</summary>
    public void Invalidate(Guid linkId) => Invalidate(KeyOf(linkId));
}
