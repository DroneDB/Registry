using System;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;
using Registry.Web.Data.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Brands;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>The public URLs (<see cref="Services.Adapters.UrlBuilder"/>).</summary>
[TestFixture]
public class UrlBuilderTests
{
    private static readonly Dataset Dataset = new() { Slug = "survey", Organization = new Organization { Slug = "acme" } };

    [TestCase("https://hub.example", false, "https://hub.example")]
    [TestCase("https://hub.example:8443/", false, "https://hub.example:8443")]
    [TestCase("http://hub.example", true, "ddb+unsafe://hub.example")]
    [TestCase("https://hub.example", true, "ddb://hub.example")]
    public void ExternalUrlOverride_IsTheHost(string external, bool ddbScheme, string expected)
    {
        var urls = TestPorts.Urls(Microsoft.Extensions.Options.Options.Create(
            new HttpHostOptions { ExternalUrlOverride = external }));

        urls.GetLocalHost(ddbScheme).ShouldBe(expected);
    }

    [Test]
    public void WithoutOverride_TheRequestsHost()
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString("registry.local:5000");
        context.Request.Scheme = "https";
        var urls = TestPorts.Urls(accessor: new HttpContextAccessor { HttpContext = context });

        urls.GenerateDatasetUrl(Dataset).ShouldBe("https://registry.local:5000/orgs/acme/ds/survey");
        urls.GenerateDatasetUrl(Dataset, useDdbScheme: true).ShouldBe("ddb://registry.local:5000/acme/survey");
    }

    [Test]
    public void OnASite_TheSitesAddress_InPlaceOfTheOverride()
    {
        var context = new DefaultHttpContext();
        new RequestSite(Guid.NewGuid(), "owner", "https://acme.example.com", "https://hub.example.com").Set(context);
        var urls = TestPorts.Urls(Microsoft.Extensions.Options.Options.Create(
                new HttpHostOptions { ExternalUrlOverride = "https://hub.example.com" }),
            new HttpContextAccessor { HttpContext = context });

        urls.GenerateDatasetUrl(Dataset).ShouldBe("https://acme.example.com/orgs/acme/ds/survey");
        urls.GenerateDatasetUrl(Dataset, useDdbScheme: true).ShouldBe("ddb://acme.example.com/acme/survey");
    }

    // The names a custom subdomain can have
    [TestCase("acme", true)]
    [TestCase("a1b", true)]
    [TestCase("my-company-2", true)]
    [TestCase("ab", false)]
    [TestCase("-acme", false)]
    [TestCase("acme-", false)]
    [TestCase("xn--acme", false)]
    [TestCase("ab--cd", false)]
    [TestCase("Acme", false)]
    [TestCase("a.cme", false)]
    [TestCase("acme\n", false)]
    [TestCase("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", false)]
    public void TheShapeOfASubdomainName(string name, bool valid) => SubdomainRules.IsValid(name).ShouldBe(valid);

    // What a host under the base domain asks for
    [TestCase("acme.example.com", "acme")]
    [TestCase("ACME.Example.Com.", "acme")]
    [TestCase("acme.example.com:8443", "acme")]
    [TestCase("a.b.example.com", "a.b")]
    [TestCase("hub.example.com", null)]
    [TestCase("example.com", null)]
    [TestCase("acme.example.com.evil.org", null)]
    [TestCase("notexample.com", null)]
    [TestCase("localhost", null)]
    public void TheNameOfAHost(string host, string? name) =>
        new SiteAddresses(
                Microsoft.Extensions.Options.Options.Create(new SiteOptions { Enabled = true, BaseDomain = "Example.com" }),
                Microsoft.Extensions.Options.Options.Create(
                    new HttpHostOptions { ExternalUrlOverride = "https://hub.example.com" }))
            .NameOf(new HostString(host)).ShouldBe(name);

    [Test]
    public void WithoutARequest_Localhost()
    {
        TestPorts.Urls().GetLocalHost().ShouldBe("http://localhost");
    }
}
