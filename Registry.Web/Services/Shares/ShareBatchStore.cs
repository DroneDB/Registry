using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Datasets;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Entry = Registry.Web.Data.Models.Entry;
using Registry.Web.Models;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.Shares;

/// <summary>The share batches: the running batch of a token (its owner or an administrator only, who may still write to the dataset), its readiness for a path, the batches of a dataset, a new batch, its end, its entries.</summary>
public sealed class ShareBatchStore
{
    private readonly RegistryContext _context;
    private readonly IAuthManager _authManager;
    private readonly IDatasetAccessResolver _access;
    private readonly IBatchTokenGenerator _batchTokenGenerator;
    private readonly TimeProvider _time;
    private readonly IDatasetActivity _activity;
    private readonly ILogger<ShareBatchStore> _logger;

    public ShareBatchStore(RegistryContext context, IAuthManager authManager, IDatasetAccessResolver access, IBatchTokenGenerator batchTokenGenerator, TimeProvider time, IDatasetActivity activity, ILogger<ShareBatchStore> logger)
    {
        _activity = activity;
        _context = context;
        _authManager = authManager;
        _access = access;
        _batchTokenGenerator = batchTokenGenerator;
        _time = time;
        _logger = logger;
    }

    public async Task<Batch> GetRunningAsync(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new BadRequestException("Missing token");

        var batch = await _context.Batches
            .Include(x => x.Dataset.Organization)
            .Include(x => x.Entries)
            .FirstOrDefaultAsync(item => item.Token == token, ct);

        if (batch == null)
            throw new NotFoundException("Cannot find batch");

        // The right to write, asked again at each use: it can be lost while the batch runs (a plan, a membership), and
        // the right to read can stay (a public dataset)
        await _access.EnsureAccessAsync(batch.Dataset, PermissionMatrix.EntryUpload);

        // A batch names its dataset by its token, not by the route the busy-dataset gate reads: every use of a running
        // batch (its info, uploads, commit and rollback) comes through here
        await EnsureNotBusyAsync(batch.Dataset, ct);

        if (batch.Status != BatchStatus.Running)
            throw new BadRequestException("Only running batches can be rollbacked");

        var currentUserName = await _authManager.SafeGetCurrentUserName();

        if (!(await _authManager.IsUserAdmin() || StartedBy(batch, currentUserName)))
            throw new BadRequestException("This batch does not belong to you");

        return batch;
    }

    /// <summary>
    /// Refuses a new share on <paramref name="dataset"/> that would replace <paramref name="running"/>, its running
    /// batches, when one of them is another user's and the current user may not delete files of the dataset
    /// (<see cref="PermissionMatrix.EntryDelete"/>): the replace rolls that batch back, which deletes the files it
    /// added, and that user could not delete them by hand. The caller's own batches need only the right to upload,
    /// which the caller checked. Nothing is touched before the refusal.
    /// </summary>
    /// <exception cref="ForbiddenException">A running batch is another user's, and the current user may not delete
    /// files of the dataset.</exception>
    public async Task EnsureMayReplaceAsync(Dataset dataset, IReadOnlyCollection<Batch> running)
    {
        var currentUserName = await _authManager.SafeGetCurrentUserName();
        var others = running.Count(b => !StartedBy(b, currentUserName));
        if (others == 0 || await _authManager.RequestAccess(dataset, PermissionMatrix.EntryDelete))
            return;

        _logger.LogInformation(
            "Refused to user {User} a share on {OrgSlug}/{DsSlug} that would replace {Count} running batch(es) of " +
            "other users: it needs {Access} access", currentUserName, dataset.Organization?.Slug, dataset.Slug, others,
            PermissionMatrix.EntryDelete.Capability);
        throw await _authManager.RefusalAsync(AccessDeniedMessages.RunningShareOfAnotherUser);
    }

    // A batch is the user's whose name it records
    private static bool StartedBy(Batch batch, string userName) =>
        string.Equals(batch.UserName, userName, StringComparison.Ordinal);

    /// <summary>
    /// Refuses a share on <paramref name="dataset"/> while a task imports it or rescans its index
    /// (<see cref="IDatasetActivity"/>), as a request on its route is refused.
    /// </summary>
    /// <exception cref="DatasetBusyException">The dataset is busy.</exception>
    public Task EnsureNotBusyAsync(Dataset dataset, CancellationToken ct = default) =>
        _activity.EnsureNotBusyAsync(dataset.Organization.Slug, dataset.Slug, ct);

    public async Task<IsBatchReadyResult> IsReadyAsync(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new BadRequestException("Missing token");

        var batch = await _context.Batches
            .Include(x => x.Dataset.Organization)
            .Include(x => x.Entries)
            .FirstOrDefaultAsync(item => item.Token == token, ct);

        if (batch == null)
        {
            _logger.LogDebug("Cannot find batch '{Token}'", token);
            return IsBatchReadyResult.NotReady;
        }

        if (batch.Status != BatchStatus.Running)
        {
            _logger.LogDebug("Cannot upload file to closed batch '{Token}'", token);
            return IsBatchReadyResult.NotReady;
        }

        var currentUserName = await _authManager.SafeGetCurrentUserName();

        if (!(await _authManager.IsUserAdmin() || batch.UserName == currentUserName))
        {
            _logger.LogDebug("The batch '{Token}' does not belong to you", token);
            return IsBatchReadyResult.NotReady;
        }

        return new IsBatchReadyResult(true, batch.Entries.Select(entry => entry.Path).ToHashSet(StringComparer.Ordinal));
    }

    public async Task<bool> IsPathAllowedAsync(string token, string path, CancellationToken ct = default)
    {
        var res = await IsReadyAsync(token, ct);

        if (!res.IsReady)
        {
            _logger.LogDebug("The batch '{Token}' is not ready", token);
            return false;
        }

        if (res.EntryPaths.Contains(path))
        {
            _logger.LogDebug("The batch '{Token}' already contains path '{Path}'", token, path);
            return false;
        }

        return true;
    }

    public async Task<BatchDto> GetBatchInfo(string token, CancellationToken ct = default)
    {
        var batch = await GetRunningAsync(token, ct);

        return new BatchDto
        {
            End = batch.End,
            Start = batch.Start,
            Token = batch.Token,
            UserName = batch.UserName,
            Status = batch.Status,
            Entries = from entry in batch.Entries
                select new BatchEntryDto
                {
                    Hash = entry.Hash,
                    Type = entry.Type,
                    Size = entry.Size,
                    AddedOn = entry.AddedOn,
                    Path = entry.Path
                }
        };
    }

    public async Task<IEnumerable<BatchDto>> ListBatches(string orgSlug, string dsSlug, CancellationToken ct = default)
    {
        var access = await _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.DatasetRead, ct: ct);
        var ds = access.Dataset;

        _logger.LogInformation("Listing batches of '{OrgSlug}/{DsSlug}'", orgSlug, dsSlug);

        // Read here, with the token, not while the response is serialized
        var batches = await (from batch in _context.Batches
                .Include(x => x.Entries)
                .Include(x => x.Dataset)
            where batch.Dataset.Id == ds.Id
            select new BatchDto
            {
                End = batch.End,
                Start = batch.Start,
                Token = batch.Token,
                UserName = batch.UserName,
                Status = batch.Status,
                Entries = from entry in batch.Entries
                    select new BatchEntryDto
                    {
                        Hash = entry.Hash,
                        Type = entry.Type,
                        Size = entry.Size,
                        AddedOn = entry.AddedOn,
                        Path = entry.Path
                    }
            }).ToListAsync(ct);

        return batches;
    }

    /// <summary>
    /// Starts a running batch on <paramref name="dataset"/> for the current user; <paramref name="createdDataset"/> when
    /// the request created the dataset (the rollback of the batch then deletes it). Its last activity is its start: a
    /// batch without one started before the upgrade that records replaced files (<see cref="Entry.Replaced"/>).
    /// </summary>
    public async Task<Batch> StartAsync(Dataset dataset, bool createdDataset = false)
    {
        var start = UtcNow();
        var batch = new Batch
        {
            Dataset = dataset,
            Start = start,
            LastActivity = start,
            Token = _batchTokenGenerator.GenerateToken(),
            UserName = await _authManager.SafeGetCurrentUserName(),
            Status = BatchStatus.Running,
            CreatedDataset = createdDataset
        };

        _logger.LogInformation("Adding new batch for user '{BatchUserName}' with token '{BatchToken}'",
            batch.UserName, batch.Token);

        await _context.Batches.AddAsync(batch);
        await _context.SaveChangesAsync();

        _logger.LogInformation("Batch created, it is now possible to upload files");
        return batch;
    }

    /// <summary>
    /// Ends <paramref name="batch"/> with <paramref name="status"/> now, then loads its entries. Only a batch that is
    /// still running ends: the first close wins (a commit, a rollback of the user, the rollback of an abandoned batch).
    /// </summary>
    /// <exception cref="BadRequestException">The batch ended meanwhile.</exception>
    public async Task CloseAsync(Batch batch, BatchStatus status)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var end = UtcNow();
        var closed = await _context.Batches
            .Where(b => b.Token == batch.Token && b.Status == BatchStatus.Running)
            .ExecuteUpdateAsync(set => set.SetProperty(b => b.Status, status).SetProperty(b => b.End, end));
        if (closed == 0)
            throw new BadRequestException("The batch is no longer running");

        // Written above: the tracked batch takes the stored values (a later save does not write them again)
        var tracked = _context.Entry(batch);
        await tracked.ReloadAsync();
        await tracked.Collection(item => item.Entries).LoadAsync();
    }

    /// <summary>
    /// Records upload activity on the running batch <paramref name="token"/> (a chunk arrived), so that a large file
    /// that is still being sent does not make the batch look abandoned (D-049). Written at most once a minute. A batch
    /// from before the upgrade keeps no last activity (its start and its entries count): that marks it as a batch whose
    /// replaced files are unknown (<see cref="ShareBatchRollback.ReplacedUnknown"/>).
    /// </summary>
    public Task TouchAsync(string token, CancellationToken ct = default)
    {
        var now = UtcNow();
        var stale = now - ActivityResolution;
        return _context.Batches
            .Where(b => b.Token == token && b.Status == BatchStatus.Running && b.LastActivity != null &&
                        b.LastActivity < stale)
            .ExecuteUpdateAsync(set => set.SetProperty(b => b.LastActivity, now), ct);
    }

    /// <summary>How often <see cref="TouchAsync"/> writes: far below the 24 hours of an abandoned batch.</summary>
    internal static readonly TimeSpan ActivityResolution = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Shared tail of the share upload flow: records the entry the add just indexed on the batch
    /// (no second lookup: the add returns the indexed path, type, hash and size). The entry keeps the path as the index
    /// stores it (D-040), so the rollback compares it with the index like with like.
    /// </summary>
    /// <param name="path">The path the upload was sent to (for the error message).</param>
    /// <param name="replaced">The path existed before this upload wrote it: a rollback keeps it (FR-XC-27).</param>
    public async Task<UploadResultDto> AddEntryAsync(Batch batch, string path, EntryDto info, bool replaced = false)
    {
        if (info == null)
            throw new BadRequestException(
                "Underlying object storage is not working correctly: cannot find object after adding it");

        var entry = new Entry
        {
            Type = info.Type,
            // An added file is indexed with its hash (only a folder has none)
            Hash = info.Hash ?? throw new InvalidOperationException($"The entry '{path}' was indexed without a hash"),
            AddedOn = UtcNow(),
            Path = info.Path ?? throw new InvalidOperationException($"The entry '{path}' was indexed without a path"),
            Size = info.Size,
            Replaced = replaced,
            Batch = batch
        };

        await _context.AddAsync(entry);
        // A batch from before the upgrade keeps its marker (see TouchAsync)
        if (batch.LastActivity != null)
            batch.LastActivity = entry.AddedOn;

        _logger.LogInformation("Entry added");

        await _context.SaveChangesAsync();

        _logger.LogInformation("Changes commited");

        return new UploadResultDto
        {
            Hash = entry.Hash,
            Size = entry.Size,
            Path = entry.Path
        };
    }

    // Chunks of a share upload live where the dataset's other uploads do (same volume as the dataset)
    // Batch and entry times are UTC: they were the server's local time, which the API then
    // served as UTC (Kind is lost in the database)
    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;
}
