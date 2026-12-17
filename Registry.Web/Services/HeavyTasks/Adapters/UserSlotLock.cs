using System;
using Hangfire;
using Microsoft.Extensions.Configuration;
using Registry.Web.Exceptions;
using Registry.Web.Utilities;

namespace Registry.Web.Services.HeavyTasks.Adapters;

/// <summary>
/// The lock of the slots of one user: while it is held no other submit, retry or release of that user counts the slots,
/// on any host. It is the distributed lock of <see cref="DatasetBuildCoordinator"/> under its own key prefix, the user id
/// taking the place of the organization (a MySQL session lock on top of the storage lock with MySQL storage, the storage
/// lock alone otherwise).
/// </summary>
public class UserSlotLock
{
    /// <summary>The key prefix of the lock, apart from the locks of the datasets.</summary>
    public const string KeyPrefix = "user-slots";

    /// <summary>Seconds advertised in <c>Retry-After</c> when the lock stays busy.</summary>
    public const int RetryAfterSeconds = 2;

    /// <summary>The detail of the refusal when the lock stays busy.</summary>
    public const string BusyMessage = "The tasks of this user are being started. Try again in a moment.";

    // The second part of the key: one lock per user, whichever dataset the tasks are in
    private const string Resource = "slots";

    private readonly JobStorage _storage;
    private readonly string? _mysqlConnectionString;

    /// <param name="storage">The job storage that holds the lock.</param>
    /// <param name="configuration">The configuration that names the MySQL job database, when there is one.</param>
    public UserSlotLock(JobStorage storage, IConfiguration? configuration = null)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _mysqlConnectionString = HangfireMySql.ConnectionString(storage, configuration);
    }

    /// <summary>Takes the lock of <paramref name="userId"/>, waiting a few seconds for another holder to end.</summary>
    /// <returns>The lease; disposing it releases the lock.</returns>
    /// <exception cref="TransientException">Another holder kept the lock past the wait.</exception>
    public virtual IDisposable Acquire(string userId)
    {
        try
        {
            return DatasetBuildCoordinator.Acquire(userId, Resource, _storage, null, _mysqlConnectionString, KeyPrefix);
        }
        catch (PendingBuildCoordinatorContentionException ex)
        {
            throw new TransientException(BusyMessage, ex, RetryAfterSeconds);
        }
    }
}
