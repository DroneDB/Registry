using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Registry.Web.Data;

namespace Registry.Web.Services.Brands;

/// <summary>A custom subdomain that somebody has.</summary>
/// <param name="BrandId">The brand it shows.</param>
/// <param name="OwnerId">The owner of the brand.</param>
/// <param name="Stopped">An administrator stopped it.</param>
public sealed record SiteEntry(Guid BrandId, string OwnerId, bool Stopped);

/// <summary>
/// The custom subdomains, from memory: every request under the base domain is resolved here, so a name that nobody has
/// costs no query. The list is read again when it is older than <see cref="MaxAge"/>, which is how long a change made
/// by another host takes to show, and at once after a change made by this one (<see cref="Invalidate"/>).
/// </summary>
public sealed class SiteDirectory : IDisposable
{
    /// <summary>The oldest the list may be.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan WarningInterval = TimeSpan.FromHours(1);

    // How many hosts are remembered to warn about them once: a request can name any host
    private const int MaxWarnedHosts = 1000;

    private readonly TimeProvider _time;
    private readonly ILogger<SiteDirectory> _logger;
    private readonly SemaphoreSlim _load = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _warned = new(StringComparer.Ordinal);
    private volatile Listing? _listing;
    private long _generation;

    public SiteDirectory(TimeProvider time, ILogger<SiteDirectory> logger)
    {
        _time = time;
        _logger = logger;
    }

    /// <summary>The site of the name, or null when nobody has it.</summary>
    /// <param name="name">The name under the base domain.</param>
    /// <param name="context">The database the list is read from when it is out of date.</param>
    public async Task<SiteEntry?> FindAsync(string name, RegistryContext context)
    {
        var listing = _listing;
        if (listing == null || !IsCurrent(listing))
            listing = await LoadAsync(context);

        return listing.Sites.GetValueOrDefault(name);
    }

    /// <summary>A name was set or removed, or a site stopped or started: the next request reads the list again.</summary>
    public void Invalidate() => Interlocked.Increment(ref _generation);

    /// <summary>Writes one warning an hour for each host that no site answers.</summary>
    public void WarnUnknown(string host)
    {
        var now = _time.GetUtcNow();
        lock (_warned)
        {
            if (_warned.TryGetValue(host, out var last) && now - last < WarningInterval)
                return;

            if (_warned.Count >= MaxWarnedHosts)
            {
                foreach (var old in _warned.Where(w => now - w.Value >= WarningInterval).Select(w => w.Key).ToList())
                    _warned.Remove(old);

                // Full of hosts of the last hour: nothing more is kept, and nothing more is written
                if (_warned.Count >= MaxWarnedHosts)
                    return;
            }

            _warned[host] = now;
        }

        _logger.LogWarning("No site answers the host {Host}", host);
    }

    /// <inheritdoc />
    public void Dispose() => _load.Dispose();

    private bool IsCurrent(Listing listing) =>
        listing.Generation == Interlocked.Read(ref _generation) && _time.GetUtcNow() - listing.ReadAt < MaxAge;

    private async Task<Listing> LoadAsync(RegistryContext context)
    {
        await _load.WaitAsync();
        try
        {
            if (_listing is { } current && IsCurrent(current))
                return current;

            // Taken before the read: a change made while it runs leaves the list out of date
            var generation = Interlocked.Read(ref _generation);
            var readAt = _time.GetUtcNow();

            var sites = await context.CustomerBrands.AsNoTracking()
                .Where(b => b.Subdomain != null)
                .Select(b => new { b.Subdomain, b.Id, b.OwnerId, b.Stopped })
                .ToDictionaryAsync(b => b.Subdomain!, b => new SiteEntry(b.Id, b.OwnerId, b.Stopped),
                    StringComparer.Ordinal);

            return _listing = new Listing(sites, generation, readAt);
        }
        finally
        {
            _load.Release();
        }
    }

    private sealed record Listing(Dictionary<string, SiteEntry> Sites, long Generation, DateTimeOffset ReadAt);
}
