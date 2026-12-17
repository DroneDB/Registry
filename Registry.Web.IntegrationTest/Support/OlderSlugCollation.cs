using System;
using System.Linq;
using System.Threading.Tasks;

namespace Registry.Web.Test.Support;

/// <summary>
/// The slugs of a database made years before on an older server: <c>Organizations.Slug</c> and every column with a foreign
/// key to it compare with a collation that no server gives a new utf8mb4 column by default, so a migration that adds a table
/// with a foreign key to a slug must take the collation of the slug, not the default (production was made on MariaDB 10 with
/// <c>utf8mb4_general_ci</c> slugs and runs a server that gives new columns <c>utf8mb4_uca1400_ai_ci</c>).
/// </summary>
internal static class OlderSlugCollation
{
    /// <summary>The collation the slug columns are given: one that no server gives a new column by default.</summary>
    public const string Collation = "utf8mb4_unicode_ci";

    /// <summary>
    /// <c>Organizations.Slug</c> and every column with a foreign key to it get <see cref="Collation"/>, as the columns of a
    /// database made on an older server have the default of that server. The server changes no column a foreign key uses, so
    /// the keys go first and come back the same (name, columns, delete rule) after the change.
    /// </summary>
    public static async Task ApplyAsync(MariaDbServer.TestDatabase database)
    {
        const string definition = "varchar(128) CHARACTER SET utf8mb4 COLLATE " + Collation + " NOT NULL";
        var keys = await MariaDbServer.ScalarAsync(database.ConnectionString,
            "SELECT GROUP_CONCAT(CONCAT_WS('|', k.CONSTRAINT_NAME, k.TABLE_NAME, k.COLUMN_NAME, r.DELETE_RULE) SEPARATOR ',') " +
            "FROM information_schema.KEY_COLUMN_USAGE k JOIN information_schema.REFERENTIAL_CONSTRAINTS r " +
            "ON r.CONSTRAINT_SCHEMA = k.TABLE_SCHEMA AND r.CONSTRAINT_NAME = k.CONSTRAINT_NAME " +
            "WHERE k.TABLE_SCHEMA = DATABASE() AND k.REFERENCED_TABLE_NAME = 'Organizations' AND k.REFERENCED_COLUMN_NAME = 'Slug'") as string;
        if (string.IsNullOrEmpty(keys))
            throw new InvalidOperationException("No column has a foreign key to Organizations.Slug.");
        var foreignKeys = keys.Split(',').Select(k => k.Split('|')).ToArray();

        var statements = foreignKeys.Select(k => $"ALTER TABLE `{k[1]}` DROP FOREIGN KEY `{k[0]}`;")
            .Append($"ALTER TABLE `Organizations` MODIFY `Slug` {definition};")
            .Concat(foreignKeys.Select(k => $"ALTER TABLE `{k[1]}` MODIFY `{k[2]}` {definition};"))
            .Concat(foreignKeys.Select(k =>
                $"ALTER TABLE `{k[1]}` ADD CONSTRAINT `{k[0]}` FOREIGN KEY (`{k[2]}`) REFERENCES `Organizations` (`Slug`) ON DELETE {k[3]};"));
        await MariaDbServer.ExecuteAsync(database.ConnectionString, string.Join(Environment.NewLine, statements));
    }

    /// <summary>The collation of a column of the database, or null when there is no such column.</summary>
    public static async Task<string?> OfAsync(MariaDbServer.TestDatabase database, string table, string column) =>
        await MariaDbServer.ScalarAsync(database.ConnectionString,
            $"SELECT COLLATION_NAME FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{table}' AND COLUMN_NAME = '{column}'") as string;
}
