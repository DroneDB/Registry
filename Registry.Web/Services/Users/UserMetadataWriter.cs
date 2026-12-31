using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Registry.Common;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Models;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Caching;
using Registry.Web.Services.Objects;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.Users;

/// <summary>
/// The one writer of <see cref="User.Metadata"/>, which holds the plan and the storage quota: a write is made with the
/// user's lock held (<see cref="LockAsync"/>) and applies to the next request of this process (<see cref="SaveAsync"/>).
/// </summary>
public sealed class UserMetadataWriter
{
    // One per process: the sign-in, the plan and the metadata of an administrator replace parts of one column
    private static readonly KeyedAsyncLock Writes = new();

    // When the sign-in service last sent the plan of a user by itself. The website has one web server that writes, so
    // the memory of this process is enough; an entry is kept far longer than an answer can wait to be stored
    private static readonly MemoryCache SentPlans = new(new MemoryCacheOptions());
    private static readonly TimeSpan SentPlanKept = TimeSpan.FromHours(1);

    private readonly ApplicationDbContext _context;
    private readonly UserAuthSnapshotCache _snapshots;
    private readonly IDatasetListingInvalidator _listings;

    public UserMetadataWriter(ApplicationDbContext context, UserAuthSnapshotCache snapshots,
        IDatasetListingInvalidator listings)
    {
        _context = context;
        _snapshots = snapshots;
        _listings = listings;
    }

    /// <summary>
    /// Holds the metadata of <paramref name="user"/> for a read and the write that follows it, and reads the user again
    /// as stored. Not reentrant: hold it around one write, and do not call another writer of the same user inside.
    /// </summary>
    /// <returns>The lease; disposing it releases the lock.</returns>
    public async Task<IDisposable> LockAsync(User user, CancellationToken ct = default)
    {
        var lease = await Writes.AcquireAsync([user.Id], ct);
        try
        {
            var entry = _context.Entry(user);
            if (entry.State != EntityState.Detached)
                await entry.ReloadAsync(ct);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Puts <paramref name="previous"/> back after a step that wrote <paramref name="written"/> and then failed; nothing
    /// when another writer has stored something else since.
    /// </summary>
    public async Task RestoreAsync(User user, Dictionary<string, object> written, Dictionary<string, object> previous)
    {
        using var writes = await LockAsync(user);
        if (!user.Metadata.IsSameAs(written) || written.IsSameAs(previous))
            return;

        var stored = user.Metadata;
        user.Metadata = previous;
        await SaveAsync(user, stored);
    }

    /// <summary>
    /// Saves <paramref name="user"/>, whose metadata was <paramref name="previous"/>, and drops what was decided from the
    /// old one: the authorization snapshot of the user and, when the plan changed, the dataset listings.
    /// </summary>
    public async Task SaveAsync(User user, Dictionary<string, object> previous)
    {
        await _context.SaveChangesAsync();
        _snapshots.Invalidate(user.Id);

        if (AccountPlan.Stored(previous) != AccountPlan.Stored(user.Metadata))
            await _listings.AccessChangedAsync();
    }

    /// <summary>
    /// <see cref="SaveAsync"/> of a plan that the sign-in service sent by itself, which is newer than the answer to a
    /// sign-in that was asked before (<see cref="PlanSentSince"/>).
    /// </summary>
    public async Task SaveSentPlanAsync(User user, Dictionary<string, object> previous)
    {
        await SaveAsync(user, previous);
        SentPlans.Set(user.Id, Stopwatch.GetTimestamp(), SentPlanKept);
    }

    /// <summary>
    /// Whether the sign-in service sent the plan of <paramref name="user"/> by itself after <paramref name="askedAt"/>
    /// (<see cref="Models.DTO.LoginResultDto.AskedAt"/>). Ask with the lock of the user held.
    /// </summary>
    public static bool PlanSentSince(User user, long? askedAt) =>
        askedAt != null && SentPlans.TryGetValue(user.Id, out long sentAt) && sentAt >= askedAt;

    /// <summary>
    /// Saves a change of the role list, which no column of the user row tells: every column is written, and the
    /// authorization snapshot dropped.
    /// </summary>
    public Task SaveUserAsync(User user)
    {
        _context.Entry(user).State = EntityState.Modified;
        return SaveAsync(user, user.Metadata);
    }
}
