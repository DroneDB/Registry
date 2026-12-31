using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Registry.Web.Data.Models;
using Registry.Web.Services.Caching;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// Drops the cached dataset lookups (<see cref="IDatasetLookupCache"/>) of every dataset or
/// organization row a <c>SaveChanges</c> modifies or deletes, and of every organization whose members
/// it adds, changes or removes: one hook for every EF write, so no
/// caller has to remember to invalidate. The lookups are dropped before the save and again after
/// it, so a lookup that loads the old row while the save commits cannot keep it. A save that changes the members or
/// the owner of an organization changes who is listed what, so it also renews the dataset listings after it.
/// </summary>
public sealed class DatasetChangeInterceptor(IDatasetLookupCache lookups, CacheGenerations generations)
    : SaveChangesInterceptor
{
    // What the save in progress touches, per context (the interceptor is shared)
    private readonly ConditionalWeakTable<DbContext, Touched> _saving = new();

    private sealed record Touched(HashSet<string> Organizations, bool Access);

    private const string All = "*";

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        BeforeSave(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        BeforeSave(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        if (AfterSave(eventData.Context))
            RenewListingsAsync().GetAwaiter().GetResult();
        return result;
    }

    public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
        CancellationToken cancellationToken = default)
    {
        if (AfterSave(eventData.Context))
            await RenewListingsAsync();
        return result;
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => AfterSave(eventData.Context);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        AfterSave(eventData.Context);
        return Task.CompletedTask;
    }

    private Task RenewListingsAsync() => generations.RenewAsync(CacheCategories.StacGeneration);

    private void BeforeSave(DbContext? context)
    {
        if (context == null) return;

        var organizations = new HashSet<string>();
        var access = false;
        foreach (var entry in context.ChangeTracker.Entries())
        {
            // Cached lookups carry the organization's members: a new member counts too
            if (entry.Entity is OrganizationUser member &&
                entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            {
                organizations.Add(member.OrganizationSlug ?? member.Organization?.Slug ?? All);
                access = true;
                continue;
            }

            if (entry.State is not (EntityState.Modified or EntityState.Deleted))
                continue;

            switch (entry.Entity)
            {
                case Organization org:
                    organizations.Add(OriginalSlug(entry) ?? org.Slug);
                    organizations.Add(org.Slug);
                    access |= entry.State == EntityState.Modified &&
                              entry.Property(nameof(Organization.OwnerId)).IsModified;
                    break;
                case Dataset { Organization: not null } ds:
                    organizations.Add(ds.Organization.Slug);
                    break;
                case Dataset:
                    // Organization not loaded: drop every lookup rather than miss this one
                    organizations.Add(All);
                    break;
            }
        }

        if (organizations.Count == 0) return;
        Invalidate(organizations);
        _saving.AddOrUpdate(context, new Touched(organizations, access));
    }

    // Whether the save changed who is listed what
    private bool AfterSave(DbContext? context)
    {
        if (context == null || !_saving.TryGetValue(context, out var touched)) return false;
        _saving.Remove(context);
        Invalidate(touched.Organizations);
        return touched.Access;
    }

    private void Invalidate(HashSet<string> organizations)
    {
        if (organizations.Contains(All))
        {
            lookups.InvalidateAll();
            return;
        }

        foreach (var org in organizations)
            lookups.InvalidateOrganization(org);
    }

    private static string? OriginalSlug(EntityEntry entry) =>
        entry.Properties.FirstOrDefault(p => p.Metadata.Name == nameof(Organization.Slug))?.OriginalValue as string;
}
