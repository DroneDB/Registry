using System;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Caching;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// Process-wide store of <see cref="UserAuthSnapshot"/>s (singleton), by user id. A snapshot is kept for
/// <see cref="CachingOptions.AuthorizationCacheExpiration"/>; <see cref="GenerationCache{TValue}.Invalidate"/> drops
/// it at once, so a role change has effect on the next request of this process.
/// </summary>
public class UserAuthSnapshotCache : GenerationCache<UserAuthSnapshot>
{
    public static readonly TimeSpan DefaultExpiration = TimeSpan.FromSeconds(30);

    public UserAuthSnapshotCache(IMemoryCache cache, IOptions<CachingOptions> settings)
        : this(cache, settings.Value.AuthorizationCacheExpiration ?? DefaultExpiration)
    {
    }

    public UserAuthSnapshotCache(IMemoryCache cache, TimeSpan expiration)
        : base(cache, "user-auth-snapshot:", expiration)
    {
    }
}
