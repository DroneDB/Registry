using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace Registry.Web.Test.Support;

/// <summary>
/// A dataset index file for the tests that archive a whole dataset: a SQLite database with an <c>entries</c> table of
/// paths, which the archive copies as a database (a text file in its place is not an index).
/// </summary>
public static class TestIndexFiles
{
    /// <summary>Writes the index at <paramref name="path"/> with <paramref name="entries"/> (replaced if it exists).</summary>
    public static void Write(string path, params IEnumerable<string> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
            File.Delete(path);

        using var connection = Open(path);
        using var create = connection.CreateCommand();
        create.CommandText = "CREATE TABLE entries (path TEXT PRIMARY KEY NOT NULL)";
        create.ExecuteNonQuery();

        foreach (var entry in entries)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO entries (path) VALUES ($path)";
            insert.Parameters.AddWithValue("$path", entry);
            insert.ExecuteNonQuery();
        }
    }

    /// <summary>The paths of the <c>entries</c> table of the index at <paramref name="path"/>, sorted.</summary>
    public static List<string> Entries(string path)
    {
        using var connection = Open(path);
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT path FROM entries ORDER BY path";
        using var reader = select.ExecuteReader();
        var paths = new List<string>();
        while (reader.Read())
            paths.Add(reader.GetString(0));
        return paths;
    }

    /// <summary>A connection to the database at <paramref name="path"/>, not pooled: disposing it closes the file.</summary>
    public static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }
}
