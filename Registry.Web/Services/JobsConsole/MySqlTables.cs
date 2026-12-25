using System;
using System.Collections.Generic;
using System.Globalization;
using MySqlConnector;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// One table as the server knows it. Rows and sizes are the estimates of the storage engine; the ids are null for a
/// table that does not number its rows.
/// </summary>
/// <param name="NextId">The id the next row gets.</param>
/// <param name="MaxId">The largest id the column holds.</param>
internal sealed record MySqlTableFacts(string Name, long Rows, long DataBytes, long IndexBytes, ulong? NextId,
    ulong? MaxId);

/// <summary>The tables of a MySQL or MariaDB database, from its own catalogue.</summary>
internal static class MySqlTables
{
    /// <summary>
    /// The tables of the database of <paramref name="connectionString"/> whose names start with
    /// <paramref name="prefix"/>, by name. The next ids are the current ones, not those of cached statistics.
    /// </summary>
    public static List<MySqlTableFacts> Read(string connectionString, string prefix)
    {
        using var connection = new MySqlConnection(connectionString);
        connection.Open();

        // MySQL 8 answers AUTO_INCREMENT from statistics it keeps for a day; MariaDB has neither them nor the variable
        if (!connection.ServerVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) &&
            !connection.ServerVersion.StartsWith("5.", StringComparison.Ordinal))
        {
            using var fresh = connection.CreateCommand();
            fresh.CommandText = "SET SESSION information_schema_stats_expiry = 0";
            fresh.ExecuteNonQuery();
        }

        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT t.TABLE_NAME, t.TABLE_ROWS, t.DATA_LENGTH, t.INDEX_LENGTH, t.AUTO_INCREMENT, c.DATA_TYPE, " +
            "c.COLUMN_TYPE FROM information_schema.TABLES t " +
            "LEFT JOIN information_schema.COLUMNS c ON c.TABLE_SCHEMA = t.TABLE_SCHEMA AND " +
            "c.TABLE_NAME = t.TABLE_NAME AND c.EXTRA LIKE '%auto_increment%' " +
            "WHERE t.TABLE_SCHEMA = DATABASE() AND LEFT(t.TABLE_NAME, CHAR_LENGTH(@prefix)) = @prefix " +
            "ORDER BY t.TABLE_NAME";
        command.Parameters.AddWithValue("@prefix", prefix);

        var tables = new List<MySqlTableFacts>();
        using var row = command.ExecuteReader();

        ulong Number(int column) =>
            row.IsDBNull(column) ? 0 : Convert.ToUInt64(row.GetValue(column), CultureInfo.InvariantCulture);

        while (row.Read())
        {
            var numbered = !row.IsDBNull(5);
            tables.Add(new MySqlTableFacts(row.GetString(0), (long)Number(1), (long)Number(2), (long)Number(3),
                numbered ? Math.Max(1, Number(4)) : null,
                numbered
                    ? MaxId(row.GetString(5), row.GetString(6).Contains("unsigned", StringComparison.OrdinalIgnoreCase))
                    : null));
        }

        return tables;
    }

    private static ulong MaxId(string dataType, bool unsigned)
    {
        var bits = dataType.ToLowerInvariant() switch
        {
            "tinyint" => 8,
            "smallint" => 16,
            "mediumint" => 24,
            "int" => 32,
            _ => 64
        };
        return ulong.MaxValue >> (64 - bits + (unsigned ? 0 : 1));
    }
}
