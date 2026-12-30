using System;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Registry.Ports;
using Registry.Web.Data;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Brands;

namespace Registry.Web.Test.Support;

/// <summary>The brands as the application reads them, for tests that build the services by hand.</summary>
public static class TestBrands
{
    /// <summary>The reader of a server without brands, which shows none and asks the database nothing.</summary>
    public static BrandReader None(RegistryContext context) =>
        new(context, TestAuth.FullService(),
            new BrandAssetStore(Mock.Of<IFileSystem>(), Microsoft.Extensions.Options.Options.Create(new StorageOptions()),
                NullLogger<BrandAssetStore>.Instance),
            new SiteAddresses(Microsoft.Extensions.Options.Options.Create(new SiteOptions()),
                Microsoft.Extensions.Options.Options.Create(new HttpHostOptions())));

    /// <summary>The removal of the brand of a deleted user, over <paramref name="context"/>.</summary>
    public static BrandRemoval Removal(RegistryContext context) =>
        new(context,
            new BrandAssetStore(Mock.Of<IFileSystem>(), Microsoft.Extensions.Options.Options.Create(new StorageOptions()),
                NullLogger<BrandAssetStore>.Instance),
            new SiteDirectory(TimeProvider.System, NullLogger<SiteDirectory>.Instance),
            TimeProvider.System);
}
