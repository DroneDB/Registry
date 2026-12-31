using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Shouldly;

namespace Registry.Web.Test.Support;

/// <summary>
/// What the tables of the brands must do on each database, checked on a database the migrations made.
/// </summary>
public static class BrandStorageChecks
{
    /// <summary>
    /// An owner has one brand, a name has one holder while any number of brands have none, and a change made from an
    /// older read of a brand is refused.
    /// </summary>
    /// <param name="host">The services of a migrated database.</param>
    public static async Task RunAsync(IServiceProvider host)
    {
        static CustomerBrand Brand(string owner, string? name) => new()
        {
            Id = Guid.NewGuid(), OwnerId = owner, Name = "Acme \u00e8 \u5730", AccentColor = "#0f766e",
            Subdomain = name, Version = 1, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow
        };

        async Task<T> With<T>(Func<RegistryContext, Task<T>> work)
        {
            using var scope = host.CreateScope();
            return await work(scope.ServiceProvider.GetRequiredService<RegistryContext>());
        }

        Task Add(object entity) => With(c =>
        {
            c.Add(entity);
            return c.SaveChangesAsync();
        });

        await Add(Brand("first", "acme"));
        await Add(Brand("second", null));
        await Add(Brand("third", null));
        await Should.ThrowAsync<DbUpdateException>(() => Add(Brand("first", null)));
        await Should.ThrowAsync<DbUpdateException>(() => Add(Brand("fourth", "acme")));

        (await With(c => c.CustomerBrands.AsNoTracking().SingleAsync(b => b.Subdomain == "acme"))).Name
            .ShouldBe("Acme \u00e8 \u5730");

        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => With(async c =>
        {
            var read = await c.CustomerBrands.SingleAsync(b => b.OwnerId == "first");
            await With(other => other.CustomerBrands.Where(b => b.OwnerId == "first")
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.Version, 2)));
            read.Name = "Older";
            read.Version++;
            return await c.SaveChangesAsync();
        }));

        await Add(new ReleasedSubdomain { Name = "old", OwnerId = "first", ReleasedAtUtc = DateTime.UtcNow });
        await Should.ThrowAsync<DbUpdateException>(() =>
            Add(new ReleasedSubdomain { Name = "old", OwnerId = "second", ReleasedAtUtc = DateTime.UtcNow }));
    }
}
