namespace Registry.Web.Data.MySqlMigrations;

/// <summary>
/// The statements that give a column the character set and collation of <c>Organizations.Slug</c> in the database the
/// migration runs on, so a foreign key to that column can be added. A foreign key needs both columns to compare strings the
/// same way, and a new column gets the default collation of its character set on that server, which is not always the one of
/// a column made years before on an older server (a database made on MariaDB 10 has <c>utf8mb4_general_ci</c> slugs, and
/// MariaDB 11.5 and later give a new utf8mb4 column <c>utf8mb4_uca1400_ai_ci</c>; MySQL 8 likewise gives
/// <c>utf8mb4_0900_ai_ci</c> to a database made on 5.7). With the default the server refuses the table (errno 150,
/// "Foreign key constraint is incorrectly formed") and the host stops at start-up.
/// <para>
/// A migration that adds a table with a column that references an organization creates the table without the foreign key, runs
/// these statements, then adds the key. The tables and columns are the migration's own constants, never user input.
/// </para>
/// </summary>
public static class SlugCollation
{
    /// <summary>
    /// The statements that give <paramref name="column"/> of <paramref name="table"/> (a <c>varchar</c> of
    /// <paramref name="length"/>, not null) the character set and collation of <c>Organizations.Slug</c>. The ALTER is built
    /// from <c>information_schema</c> and run as a prepared statement named <paramref name="statementName"/>, so a script of
    /// the migrations also works in the mysql client. Each statement ends with a semicolon, as a script needs.
    /// </summary>
    /// <param name="table">The table that has the column.</param>
    /// <param name="column">The column that holds an organization slug.</param>
    /// <param name="statementName">The name of the prepared statement and its variable: letters and underscores, unique among the migrations.</param>
    /// <param name="length">The length of the column. Default 128, the length of the slug.</param>
    public static string[] MatchOrganizationSlug(string table, string column, string statementName, int length = 128) =>
    [
        $"SET @{statementName} := (SELECT CONCAT('ALTER TABLE `{table}` MODIFY `{column}` varchar({length}) CHARACTER SET ',\n" +
        "       CHARACTER_SET_NAME, ' COLLATE ', COLLATION_NAME, ' NOT NULL')\n" +
        "  FROM information_schema.COLUMNS\n" +
        "  WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Organizations' AND COLUMN_NAME = 'Slug');",
        $"PREPARE {statementName} FROM @{statementName};",
        $"EXECUTE {statementName};",
        $"DEALLOCATE PREPARE {statementName};"
    ];
}
