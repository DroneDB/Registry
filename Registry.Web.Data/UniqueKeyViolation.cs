using System;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace Registry.Web.Data;

/// <summary>
/// Whether a failed write broke a unique key (a primary key or a unique index) of the database, on every provider of
/// the Registry: MySQL and MariaDB (error 1062, duplicate entry) and SQLite (constraint error, its unique and primary key
/// kinds). The one test of a lost race for a unique value: two requests checked that a slug was free, both saved it, the
/// database refused the second. The caller answers it as the request that found the value taken.
/// </summary>
public static class UniqueKeyViolation
{
    // SQLite's extended result codes of a broken unique index and of a broken primary key
    private const int SqliteConstraint = 19;
    private const int SqliteConstraintUnique = 2067;
    private const int SqliteConstraintPrimaryKey = 1555;

    /// <summary>
    /// Whether <paramref name="exception"/> or one of its inner exceptions is the provider's refusal of a duplicate value
    /// of a unique key (EF Core wraps it in a <c>DbUpdateException</c>).
    /// </summary>
    public static bool Is(Exception? exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is MySqlException { ErrorCode: MySqlErrorCode.DuplicateKeyEntry } ||
                current is SqliteException
                {
                    SqliteErrorCode: SqliteConstraint,
                    SqliteExtendedErrorCode: SqliteConstraintUnique or SqliteConstraintPrimaryKey
                })
                return true;
        }

        return false;
    }
}
