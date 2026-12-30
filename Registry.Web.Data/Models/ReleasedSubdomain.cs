using System;

namespace Registry.Web.Data.Models;

/// <summary>
/// A custom subdomain that its owner gave up: nobody else may take it for a while, so its old links do not lead to
/// another customer.
/// </summary>
public class ReleasedSubdomain
{
    /// <summary>The name (primary key).</summary>
    public string Name { get; set; } = null!;

    /// <summary>Id of the owner who had it.</summary>
    public string OwnerId { get; set; } = null!;

    /// <summary>When it was given up (UTC).</summary>
    public DateTime ReleasedAtUtc { get; set; }
}
