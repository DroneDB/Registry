using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Teams;

/// <summary>What the organizations of a user show to people who are not members.</summary>
public sealed class OwnedOpenData
{
    private readonly RegistryContext _context;
    private readonly ICacheManager _cache;
    private readonly IDdbManager _ddb;
    private readonly TimeProvider _time;

    public OwnedOpenData(RegistryContext context, ICacheManager cache, IDdbManager ddb, TimeProvider time)
    {
        _context = context;
        _cache = cache;
        _ddb = ddb;
        _time = time;
    }

    /// <summary>
    /// The names of the organizations of <paramref name="userId"/> with a public or unlisted dataset, or a share link
    /// that has not ended.
    /// </summary>
    public async Task<IReadOnlyList<string>> OrganizationsAsync(string userId, CancellationToken ct = default)
    {
        var organizations = await _context.Organizations.AsNoTracking()
            .Where(o => o.OwnerId == userId)
            .Include(o => o.Datasets)
            .OrderBy(o => o.Name)
            .ToListAsync(ct);
        if (organizations.Count == 0)
            return [];

        var now = _time.GetUtcNow().UtcDateTime;
        var linked = await _context.DatasetShareLinks.AsNoTracking()
            .Where(l => l.Dataset.Organization.OwnerId == userId &&
                        (l.ExpiresAtUtc == null || l.ExpiresAtUtc > now))
            .Select(l => l.Dataset.Organization.Slug)
            .Distinct()
            .ToListAsync(ct);

        var open = new List<string>();
        foreach (var organization in organizations)
        {
            var shown = linked.Contains(organization.Slug);
            foreach (var dataset in organization.Datasets ?? [])
            {
                if (shown)
                    break;
                // As the access rules read it: a value that cannot be read is private
                shown = await _cache.GetDatasetVisibilityAsync(organization.Slug, dataset.InternalRef, _ddb) is
                    Visibility.Public or Visibility.Unlisted;
            }

            if (shown)
                open.Add(organization.Name);
        }

        return open;
    }
}
