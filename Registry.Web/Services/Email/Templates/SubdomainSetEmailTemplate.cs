using Registry.Web.Services.Hub;

namespace Registry.Web.Services.Email.Templates;

/// <summary>What the e-mail about a new custom subdomain shows.</summary>
/// <param name="Host">The host name of the site.</param>
/// <param name="Customer">User name of the owner.</param>
/// <param name="BrandName">The name of the brand.</param>
public sealed record SubdomainSetEmailModel(string Host, string Customer, string BrandName)
{
    /// <summary>The page of the Hub that lists the sites.</summary>
    public const string SitesPath = "/admin/sites";
}

/// <summary>The e-mail that tells the administrators that a customer took a custom subdomain.</summary>
public sealed class SubdomainSetEmailTemplate : EmailTemplate<SubdomainSetEmailModel, SubdomainSetEmail>
{
    /// <summary>The template (it has no state).</summary>
    public static readonly SubdomainSetEmailTemplate Instance = new();

    private SubdomainSetEmailTemplate()
    {
    }

    /// <inheritdoc />
    public override string Subject(SubdomainSetEmailModel model, EmailBranding branding) =>
        $"New custom subdomain: {model.Host}";

    /// <inheritdoc />
    public override string Text(SubdomainSetEmailModel model, EmailBranding branding)
    {
        var link = HubLinks.Under(branding.BaseUrl, SubdomainSetEmailModel.SitesPath);

        return $"A customer took the custom subdomain {model.Host}.\n\nCustomer: {model.Customer}\n" +
               $"Brand: {model.BrandName}\n" +
               (link == null ? "" : $"\nThe sites: {EmailLinks.Address(link)}\n");
    }
}
