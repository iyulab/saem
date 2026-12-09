using Microsoft.Data.Sqlite;
using Saem.Query;

namespace Saem.Connectors.Sqlite;

/// <summary>
/// One SQLite source: a database file, read and never written. SQLite has no logins and no row rules, so a session sees
/// every row of every table — which is why a deployment attaches one only by declaring the group that may see it whole.
/// </summary>
public sealed class SqliteSource
{
    private readonly string _connectionString;

    /// <summary>The database at <paramref name="path"/>, which must already exist.</summary>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty.</exception>
    public SqliteSource(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        // Read-only at the file: no statement can write, and a missing file is an error rather than a new empty database.
        // Not pooled, so no connection outlives the session that opened it.
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString();
    }

    /// <summary>Opens sessions to the file. Each reads in one transaction, so it sees one state of the file throughout.</summary>
    public SourceOpener Open() => cancellationToken => SqliteSourceSession.OpenAsync(_connectionString, cancellationToken);
}
