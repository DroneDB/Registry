using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// <see cref="IUploadReceiptStore"/> on the <c>UploadReceipts</c> table of the registry database. Each call uses a context
/// of its own (a scope of <paramref name="scopes"/>, through <see cref="ScopedServices"/>), so the renewal of a hold can run beside the request that holds it.
/// Every change of a row is one statement that checks what the caller read (its <see cref="UploadReceiptRecord.Version"/>),
/// or an insert that the key refuses when another request made the row first.
/// </summary>
/// <param name="scopes">Scopes that give a <see cref="RegistryContext"/>.</param>
/// <param name="settings">The lifetime of a receipt (<see cref="UploadSettings.ReceiptHours"/>).</param>
/// <param name="time">The clock.</param>
public sealed class DatabaseUploadReceiptStore(IServiceScopeFactory scopes, IOptions<UploadSettings> settings,
    TimeProvider? time = null) : IUploadReceiptStore
{
    /// <summary>
    /// How long a request holds the receipt of an upload it runs without renewing it: a request that stopped lets its
    /// upload id go this long after its last renewal.
    /// </summary>
    public static readonly TimeSpan HoldFor = TimeSpan.FromMinutes(2);

    /// <summary>How often a request that runs an upload renews its hold (a quarter of <see cref="HoldFor"/>).</summary>
    public static readonly TimeSpan RenewEvery = TimeSpan.FromSeconds(30);

    // Lost races are rare (two requests with one id at the same moment); each try reads the row again
    private const int ClaimAttempts = 3;

    private static readonly string Receiving = nameof(UploadReceiptState.Receiving);
    private static readonly string Committing = nameof(UploadReceiptState.Committing);
    private static readonly string Failed = nameof(UploadReceiptState.Failed);
    private static readonly string Done = nameof(UploadReceiptState.Done);

    private readonly TimeSpan _lifetime = TimeSpan.FromHours(Math.Max(1, settings.Value.ReceiptHours));
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <inheritdoc />
    public async Task<UploadReceipt?> ClaimAsync(UploadReceiptKey key, CancellationToken ct = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            var last = attempt >= ClaimAttempts;
            var (decided, receipt) = await scopes.RunAsync<RegistryContext, (bool, UploadReceipt?)>(db =>
                TryClaimAsync(db, key, last, ct));
            if (decided)
                return receipt;
            if (last)
                return await GetAsync(key, ct) ?? throw new Exceptions.RecoverableConflictException(
                    $"Upload '{key.UploadId}' is being started by another request");
        }
    }

    // One try: (true, null) the caller holds the receipt, (true, receipt) it stays, (false, _) another request changed the
    // row since it was read (read it again)
    private async Task<(bool Decided, UploadReceipt? Receipt)> TryClaimAsync(RegistryContext db, UploadReceiptKey key,
        bool last, CancellationToken ct)
    {
        var now = Now;
        var row = await db.UploadReceipts.AsNoTracking().SingleOrDefaultAsync(Of(key), ct);

        if (row == null)
        {
            db.UploadReceipts.Add(new UploadReceiptRecord
            {
                OrgSlug = key.OrgSlug, DsSlug = key.DsSlug, UploadId = key.UploadId, State = Receiving,
                UpdatedAtUtc = now, LeaseUntilUtc = now + HoldFor, Version = 1
            });
            try
            {
                await db.SaveChangesAsync(ct);
                return (true, null);
            }
            catch (DbUpdateException ex) when (UniqueKeyViolation.Is(ex) && !last)
            {
                // Another request made the row since it was read
                return (false, null);
            }
        }

        // Done, or held by a request that runs: it stays, and the caller answers from it
        if (IsReadable(row, now) && row.State != Failed)
            return (true, ToReceipt(row));

        // Failed, past its lifetime, or of a request that stopped: taken, as it was read
        var version = row.Version;
        var taken = await db.UploadReceipts.Where(Of(key)).Where(r => r.Version == version)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.State, Receiving)
                .SetProperty(r => r.Results, (string?)null)
                .SetProperty(r => r.Status, (int?)null)
                .SetProperty(r => r.Error, (string?)null)
                .SetProperty(r => r.UpdatedAtUtc, now)
                .SetProperty(r => r.LeaseUntilUtc, now + HoldFor)
                .SetProperty(r => r.Version, r => r.Version + 1), ct);
        return (taken == 1, null);
    }

    /// <inheritdoc />
    public Task SetAsync(UploadReceiptKey key, UploadReceiptState state,
        IReadOnlyList<UploadPartResultDto>? results = null, int? status = null, string? error = null,
        CancellationToken ct = default)
    {
        var now = Now;
        var stateName = state.ToString();
        var json = results == null ? null : ApiJson.Serialize(results.ToArray());
        var message = error is { Length: > UploadReceiptRecord.ErrorMaxLength }
            ? error[..UploadReceiptRecord.ErrorMaxLength]
            : error;
        DateTime? lease = IsRunning(stateName) ? now + HoldFor : null;

        return scopes.RunAsync<RegistryContext, bool>(async db =>
        {
            Task<int> Update() => db.UploadReceipts.Where(Of(key)).Where(r => r.State != Done || stateName == Done)
                .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.State, stateName)
                .SetProperty(r => r.Results, json)
                .SetProperty(r => r.Status, status)
                .SetProperty(r => r.Error, message)
                .SetProperty(r => r.UpdatedAtUtc, now)
                .SetProperty(r => r.LeaseUntilUtc, lease)
                .SetProperty(r => r.Version, r => r.Version + 1), ct);

            if (await Update() == 1)
                return true;

            // No row (forgotten, or deleted by the cleanup): this outcome is the receipt. The key refuses it when the
            // row is a done one, which stays
            db.UploadReceipts.Add(new UploadReceiptRecord
            {
                OrgSlug = key.OrgSlug, DsSlug = key.DsSlug, UploadId = key.UploadId, State = stateName, Results = json,
                Status = status, Error = message, UpdatedAtUtc = now, LeaseUntilUtc = lease, Version = 1
            });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (UniqueKeyViolation.Is(ex))
            {
                // Made by another request meanwhile: the outcome of this one is the last word, unless the row is done
                db.ChangeTracker.Clear();
                await Update();
            }

            return true;
        });
    }

    /// <inheritdoc />
    public Task<bool> RenewAsync(UploadReceiptKey key, CancellationToken ct = default)
    {
        var until = Now + HoldFor;
        return scopes.RunAsync<RegistryContext, bool>(async db => await db.UploadReceipts.Where(Of(key))
            .Where(r => r.State == Receiving || r.State == Committing)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.LeaseUntilUtc, until), ct) > 0);
    }

    /// <inheritdoc />
    public Task RemoveAsync(UploadReceiptKey key, CancellationToken ct = default) =>
        scopes.RunAsync<RegistryContext, int>(db => db.UploadReceipts.Where(Of(key)).ExecuteDeleteAsync(ct));

    /// <inheritdoc />
    public Task<UploadReceipt?> GetAsync(UploadReceiptKey key, CancellationToken ct = default) =>
        scopes.RunAsync<RegistryContext, UploadReceipt?>(async db =>
        {
            var row = await db.UploadReceipts.AsNoTracking().SingleOrDefaultAsync(Of(key), ct);
            return row != null && IsReadable(row, Now) ? ToReceipt(row) : null;
        });

    /// <inheritdoc />
    public Task<int> RemoveExpiredAsync(CancellationToken ct = default)
    {
        var now = Now;
        var before = now - _lifetime;
        return scopes.RunAsync<RegistryContext, int>(db => db.UploadReceipts
            .Where(r => r.UpdatedAtUtc < before && (r.LeaseUntilUtc == null || r.LeaseUntilUtc < now))
            .ExecuteDeleteAsync(ct));
    }

    // A receipt answers within its lifetime; one of an upload in progress only while its request holds it
    private bool IsReadable(UploadReceiptRecord row, DateTime now) =>
        row.UpdatedAtUtc >= now - _lifetime && (!IsRunning(row.State) || row.LeaseUntilUtc > now);

    private static bool IsRunning(string state) => state == Receiving || state == Committing;

    private static Expression<Func<UploadReceiptRecord, bool>> Of(UploadReceiptKey key) =>
        r => r.OrgSlug == key.OrgSlug && r.DsSlug == key.DsSlug && r.UploadId == key.UploadId;

    private static UploadReceipt ToReceipt(UploadReceiptRecord row) => new(
        Enum.Parse<UploadReceiptState>(row.State),
        row.Results == null ? null : ApiJson.Deserialize<UploadPartResultDto[]>(row.Results),
        row.Status, row.Error, DateTime.SpecifyKind(row.UpdatedAtUtc, DateTimeKind.Utc));
}
