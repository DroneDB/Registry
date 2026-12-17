using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Registry.Web.Data;

/// <summary>
/// The settings of every SQLite connection of the Registry, applied when the connection opens (they belong to the
/// connection, not to the database file):
/// <list type="bullet">
/// <item><c>busy_timeout</c>: a write that finds the database locked by another writer (SQLite has one at a time) waits
/// in SQLite for the lock, and goes on as soon as it is free, for up to the connection's default timeout
/// (<c>Default Timeout</c> of the connection string, 30 s unless set). Without it SQLite refuses the statement at once and
/// the driver tries it again on its own schedule, so parallel requests that each write a little (the receipts of
/// uploads) queued behind one another for far longer than their writes took.</item>
/// <item><c>synchronous=NORMAL</c>, only in WAL mode (the mode EF Core creates the database in): a commit is written to the
/// log without waiting for the disk to flush it; the log is flushed at each checkpoint. A power loss can lose the last
/// commits but never corrupts the database. In any other journal mode the default (FULL) stays, as NORMAL could corrupt
/// the database there.</item>
/// </list>
/// </summary>
public sealed class SqliteConnectionSettings : DbConnectionInterceptor
{
    /// <summary>The one instance (it holds no state).</summary>
    public static readonly SqliteConnectionSettings Instance = new();

    private SqliteConnectionSettings()
    {
    }

    /// <inheritdoc />
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) =>
        Apply(connection);

    /// <inheritdoc />
    public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        // SQLite runs in the process: the async methods of the driver run synchronously as well
        Apply(connection);
        return Task.CompletedTask;
    }

    private static void Apply(DbConnection connection)
    {
        if (connection is not SqliteConnection sqlite)
            return;

        using var command = sqlite.CreateCommand();
        command.CommandText = $"PRAGMA busy_timeout = {sqlite.DefaultTimeout * 1000};";
        command.ExecuteNonQuery();

        command.CommandText = "PRAGMA journal_mode;";
        if (!string.Equals(command.ExecuteScalar() as string, "wal", StringComparison.OrdinalIgnoreCase))
            return;

        command.CommandText = "PRAGMA synchronous = NORMAL;";
        command.ExecuteNonQuery();
    }
}
