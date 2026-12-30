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
/// What the table of the share links must do on each database, checked on a database the migrations made.
/// </summary>
public static class ShareLinkStorageChecks
{
    /// <summary>
    /// Tokens that differ in letter case only are two links, each found by its exact token; a token is not stored twice;
    /// an end date comes back as written; a stale version does not overwrite; the deletion of a dataset deletes its links.
    /// </summary>
    public static async Task RunAsync(IServiceProvider host, int datasetId)
    {
        var lower = new string('a', DatasetShareLink.TokenLength);
        var upper = lower.ToUpperInvariant();
        var expiresAt = new DateTime(2027, 3, 1, 10, 20, 30, 123, DateTimeKind.Utc);

        DatasetShareLink Link(string token) => new()
        {
            Id = Guid.NewGuid(), DatasetId = datasetId, Token = token, ExpiresAtUtc = expiresAt,
            CreatedAtUtc = expiresAt, CreatedBy = "owner", Version = 1
        };

        async Task<T> With<T>(Func<RegistryContext, Task<T>> work)
        {
            using var scope = host.CreateScope();
            return await work(scope.ServiceProvider.GetRequiredService<RegistryContext>());
        }

        var first = Link(lower);
        var second = Link(upper);
        await With(c =>
        {
            c.DatasetShareLinks.AddRange(first, second);
            return c.SaveChangesAsync();
        });

        Task<DatasetShareLink?> Find(string token) =>
            With(c => c.DatasetShareLinks.AsNoTracking().FirstOrDefaultAsync(l => l.Token == token));

        (await Find(lower)).ShouldNotBeNull().Id.ShouldBe(first.Id);
        (await Find(upper)).ShouldNotBeNull().Id.ShouldBe(second.Id);
        (await Find("A" + lower[1..])).ShouldBeNull();
        (await Find(lower)).ShouldNotBeNull().ExpiresAtUtc.ShouldBe(expiresAt);

        await Should.ThrowAsync<DbUpdateException>(() => With(c =>
        {
            c.DatasetShareLinks.Add(Link(lower));
            return c.SaveChangesAsync();
        }));

        await With(async c =>
        {
            var stale = await c.DatasetShareLinks.AsTracking().SingleAsync(l => l.Id == first.Id);
            await With(async other =>
            {
                var current = await other.DatasetShareLinks.AsTracking().SingleAsync(l => l.Id == first.Id);
                current.Name = "current";
                current.Version++;
                return await other.SaveChangesAsync();
            });

            stale.Name = "stale";
            stale.Version++;
            await Should.ThrowAsync<DbUpdateConcurrencyException>(() => c.SaveChangesAsync());
            return 0;
        });
        (await Find(lower)).ShouldNotBeNull().Name.ShouldBe("current");

        await With(c => c.Datasets.Where(d => d.Id == datasetId).ExecuteDeleteAsync());
        (await With(c => c.DatasetShareLinks.CountAsync())).ShouldBe(0);
    }
}
