using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Objects;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Shares;

namespace Registry.Web.Test.Support;

/// <summary>The share API (a facade over the batch, rollback, target and upload services) over test collaborators.</summary>
public static class TestShares
{
    public static ShareManager Manager(IObjectsManager objects, IDatasetsManager datasetsManager,
        IOrganizationsManager organizations, IDatasetResolver datasets, IStorageQuota quota, IAuthManager authManager,
        IDatasetAccessResolver access, IBatchTokenGenerator tokens, INameGenerator names, RegistryContext context,
        IFileSystem fileSystem, TimeProvider time, IEntryCommandService entries,
        ChunkStore? chunks = null, IDdbManager? ddbManager = null)
    {
        ddbManager ??= EmptyDatasets();
        var store = new ShareBatchStore(context, authManager, access, tokens, time,
            TestDatasets.Activity(context), NullLogger<ShareBatchStore>.Instance);
        var rollback = new ShareBatchRollback(context, access, store, datasetsManager, entries, ddbManager,
            NullLogger<ShareBatchRollback>.Instance);
        var ownOrganization = new ShareOwnOrganization(context, organizations, TestAuth.FullService(),
            NullLogger<ShareOwnOrganization>.Instance);
        var targets = new ShareTargets(datasets, ownOrganization,
            new ShareDatasetCreation(context, datasets, datasetsManager, names, NullLogger<ShareDatasetCreation>.Instance),
            rollback, access, NullLogger<ShareTargets>.Instance);
        return new ShareManager(store,
            new ShareBatches(store, rollback, targets, authManager, quota, NullLogger<ShareBatches>.Instance),
            new ShareUploads(store, objects, fileSystem, ddbManager, TestPaths.Policy, NullLogger<ShareUploads>.Instance),
            new ShareChunkedUploads(store, quota, new BatchChunkSessions(chunks ?? new ChunkStore(), ddbManager, authManager),
                objects, TestPaths.Policy, NullLogger<ShareChunkedUploads>.Instance));
    }

    // Every dataset is empty and holds no file: nothing is replaced, a dataset that a batch created holds only its files
    private static IDdbManager EmptyDatasets()
    {
        var ddb = new Mock<IDDB>();
        ddb.Setup(d => d.FindSummaries(It.IsAny<EntryQuery>())).Returns([]);
        var manager = new Mock<IDdbManager>();
        manager.Setup(m => m.Get(It.IsAny<string>(), It.IsAny<Guid>())).Returns(ddb.Object);
        return manager.Object;
    }

    /// <summary>
    /// Uploads a file of known content to a running batch through the path the controllers use: the
    /// upload target, a temporary file on the dataset's volume, then the commit.
    /// </summary>
    public static async Task<UploadResultDto> Upload(this ShareManager shares, IObjectsManager objects, string token,
        string path, byte[] data)
    {
        var (orgSlug, dsSlug) = await shares.GetUploadTarget(token);
        await using var stream = new MemoryStream(data);
        var file = await objects.StreamToTempAsync(orgSlug, dsSlug, stream);
        return await shares.UploadStreamed(token, path, file);
    }
}
