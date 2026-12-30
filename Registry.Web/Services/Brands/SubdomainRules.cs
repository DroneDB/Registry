using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Registry.Web.Data;
using Registry.Web.Data.Models;

namespace Registry.Web.Services.Brands;

/// <summary>Which names a custom subdomain may have, and the names that were given up.</summary>
public static partial class SubdomainRules
{
    // Names the server and its operator use, or that would pass for them
    private static readonly string[] Reserved =
    [
        "www", "2020", "hub", "docs", "mail", "redis", "mysqladmin", "api", "status", "login", "admin", "support",
        "billing", "account", "secure", "dronedb", "webodm", "opendronemap"
    ];

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\z", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();

    /// <summary>
    /// Whether <paramref name="name"/> is one label of a host name of 3 to 63 characters, and not one that stands for
    /// another alphabet (<c>xn--</c>, or any with two hyphens there).
    /// </summary>
    public static bool IsValid(string name) => Shape().IsMatch(name) && !(name[2] == '-' && name[3] == '-');

    /// <summary>Whether the server keeps the name, or <paramref name="more"/> (of the configuration) does.</summary>
    public static bool IsKept(string name, IEnumerable<string> more) =>
        Reserved.Contains(name, StringComparer.Ordinal) ||
        more.Any(reserved => string.Equals(reserved.Trim(), name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The moment before which a given-up name is free again.</summary>
    public static DateTime HeldSince(DateTime nowUtc) => nowUtc.AddYears(-1);

    /// <summary>Whether another owner gave the name up too recently for this one to take it.</summary>
    public static Task<bool> IsHeldForAnotherAsync(RegistryContext context, string name, string ownerId,
        DateTime nowUtc, CancellationToken ct = default)
    {
        var since = HeldSince(nowUtc);
        return context.ReleasedSubdomains.AsNoTracking()
            .AnyAsync(r => r.Name == name && r.OwnerId != ownerId && r.ReleasedAtUtc > since, ct);
    }

    /// <summary>Records that the owner gave the name up; written by the next save of the caller.</summary>
    public static async Task ReleaseAsync(RegistryContext context, string name, string ownerId, DateTime nowUtc,
        CancellationToken ct = default)
    {
        var released = await context.ReleasedSubdomains.SingleOrDefaultAsync(r => r.Name == name, ct);
        if (released == null)
            context.ReleasedSubdomains.Add(released = new ReleasedSubdomain { Name = name });

        released.OwnerId = ownerId;
        released.ReleasedAtUtc = nowUtc;
    }

    /// <summary>Forgets that the name was given up: somebody has it now. Written by the next save of the caller.</summary>
    public static async Task TakeAsync(RegistryContext context, string name, CancellationToken ct = default)
    {
        if (await context.ReleasedSubdomains.SingleOrDefaultAsync(r => r.Name == name, ct) is { } released)
            context.ReleasedSubdomains.Remove(released);
    }
}
