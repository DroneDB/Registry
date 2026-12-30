namespace Registry.Web.Models.Configuration;

/// <summary>Brands of the owners and their sites at subdomains of one domain (<c>AppSettings:Sites</c>).</summary>
public sealed class SiteOptions
{
    /// <summary>Turns brands and sites on.</summary>
    public bool Enabled { get; set; }

    /// <summary>The domain the sites are subdomains of, such as <c>example.com</c>. Without it there are brands but no sites.</summary>
    public string? BaseDomain { get; set; }

    /// <summary>Subdomain names no owner may take, added to the ones the server keeps for itself.</summary>
    public string[] ReservedNames { get; set; } = [];
}
