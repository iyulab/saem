using Microsoft.Data.Sqlite;

namespace Saem.Connectors.Sqlite.Tests;

/// <summary>A database file made for one test and deleted after it.</summary>
internal sealed class SqliteFile : IDisposable
{
    public SqliteFile(string schemaAndRows)
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "saem-sqlite-" + Guid.NewGuid().ToString("N") + ".db");
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = schemaAndRows;
        command.ExecuteNonQuery();
    }

    public string Path { get; }

    public void Dispose() => File.Delete(Path);
}
