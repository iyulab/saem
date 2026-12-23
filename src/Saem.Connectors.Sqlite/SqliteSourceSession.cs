using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Saem.Query;

namespace Saem.Connectors.Sqlite;

/// <summary>
/// A session to a SQLite file: one read-only connection in one transaction, so every read sees the same state of the file.
/// Keys and values are compared as the text SQLite casts them to — an integer as its digits, so <c>007</c> names no row of
/// an integer key 7, as in the other sources.
/// </summary>
internal sealed class SqliteSourceSession : ISourceSession, IChangedRows, ISearchedSource
{
    private static readonly string[] TextOrIntegerTypes = ["INT", "CHAR", "CLOB", "TEXT"];

    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction _transaction;
    private readonly Dictionary<(string Table, string Column), bool> _indexable = [];

    private SqliteSourceSession(SqliteConnection connection, SqliteTransaction transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    public static async ValueTask<ISourceSession> OpenAsync(string connectionString, CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (var queryOnly = connection.CreateCommand())
            {
                // Belt to the file's read-only mode: the connection itself refuses any statement that would write.
                queryOnly.CommandText = "PRAGMA query_only = 1";
                await queryOnly.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            // Deferred: an immediate transaction (the default) takes the write lock, which a read-only file cannot give. A deferred one
            // takes a read snapshot at its first read and keeps it, so the session still sees one state of the file.
            var transaction = connection.BeginTransaction(deferred: true);
            return new SqliteSourceSession(connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<SourceRow>> ReadAsync(
        string table, string keyColumn, string key, IReadOnlyList<string> columns, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        await using var command = Command(
            SelectWhere(table, keyColumn, keyColumn, columns, limit: null, await IsIndexableAsync(table, keyColumn, cancellationToken).ConfigureAwait(false)), ("value", key));
        return await ListAsync(command, columns, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<SourceRow>> FindAsync(
        string table, string keyColumn, string column, string value, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        await using var command = Command(
            SelectWhere(table, keyColumn, column, columns, limit, await IsIndexableAsync(table, column, cancellationToken).ConfigureAwait(false)), ("value", value));
        return await ListAsync(command, columns, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<SourceRow>> SearchAsync(
        string table,
        string keyColumn,
        string column,
        string words,
        IReadOnlyList<string> columns,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);

        await using var command = Command(SelectSearched(table, keyColumn, column, columns, limit), ("words", words));
        return await ListAsync(command, columns, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<SourceRow> ScanAsync(
        string table, string keyColumn, IReadOnlyList<string> columns, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        await using var command = Command(SelectAll(table, keyColumn, columns));
        await foreach (var row in RowsAsync(command, columns, cancellationToken).ConfigureAwait(false))
        {
            yield return row;
        }
    }

    /// <inheritdoc />
    public async ValueTask<string?> LatestChangeAsync(string table, string column, CancellationToken cancellationToken = default)
    {
        await using var command = Command(SelectLatest(table, column));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<SourceRow> ScanChangedAsync(
        string table, string keyColumn, IReadOnlyList<string> columns, string column, string since,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(since);

        // The text is compared with the column as SQLite compares them: a column of numeric affinity reads it as the number
        // the latest change spelled, a text column as text — the order max() gave it.
        await using var command = Command(SelectChanged(table, keyColumn, columns, column), ("since", since));
        await foreach (var row in RowsAsync(command, columns, cancellationToken).ConfigureAwait(false))
        {
            yield return row;
        }
    }

    /// <summary>
    /// Whether the column may be compared as itself before it is compared as text (see <see cref="SelectWhere"/>): it is declared with
    /// text or integer affinity, so a value and the text it casts to are equal. An integer in an undeclared column, or in a
    /// view's expression, equals no text, and whether a real's text reads back as the same number is up to the SQLite version, so for
    /// those the text comparison stands alone. Asked once per column in a session.
    /// </summary>
    private async ValueTask<bool> IsIndexableAsync(string table, string column, CancellationToken cancellationToken)
    {
        if (_indexable.TryGetValue((table, column), out var known))
        {
            return known;
        }

        await using var command = Command(
            "SELECT type FROM pragma_table_info(@table) WHERE name = @column COLLATE NOCASE", ("table", table), ("column", column));
        var type = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return _indexable[(table, column)] = HasTextOrIntegerAffinity(type);
    }

    /// <summary>SQLite's own rule for a declared type's affinity, for the two that matter here.</summary>
    internal static bool HasTextOrIntegerAffinity(string? type) =>
        type is not null && TextOrIntegerTypes.Any(t => type.Contains(t, StringComparison.OrdinalIgnoreCase));

    private SqliteCommand Command(string sql, params (string Name, string Value)[] parameters)
    {
        var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue("@" + name, value);
        }

        return command;
    }

    private static async ValueTask<IReadOnlyList<SourceRow>> ListAsync(SqliteCommand command, IReadOnlyList<string> columns, CancellationToken cancellationToken)
    {
        var rows = new List<SourceRow>();
        await foreach (var row in RowsAsync(command, columns, cancellationToken).ConfigureAwait(false))
        {
            rows.Add(row);
        }

        return rows;
    }

    private static async IAsyncEnumerable<SourceRow> RowsAsync(
        SqliteCommand command, IReadOnlyList<string> columns, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false))
            {
                // A row with no key is one no lookup can name; a scan reads past it, as the other sources never return it.
                continue;
            }

            var values = new Dictionary<string, JsonElement>(columns.Count, StringComparer.Ordinal);
            for (var i = 0; i < columns.Count; i++)
            {
                values[columns[i]] = await reader.IsDBNullAsync(i + 1, cancellationToken).ConfigureAwait(false)
                    ? JsonSerializer.SerializeToElement<object?>(null)
                    : JsonSerializer.SerializeToElement(reader.GetValue(i + 1));
            }

            yield return new SourceRow(reader.GetString(0), values);
        }
    }

    private static string Columns(string keyColumn, IReadOnlyList<string> columns) =>
        $"CAST({Identifier(keyColumn)} AS TEXT){(columns.Count == 0 ? "" : ", " + string.Join(", ", columns.Select(Identifier)))}";

    /// <summary>
    /// <c>SELECT CAST(key AS TEXT), columns… FROM table WHERE [column = @value AND] CAST(column AS TEXT) = @value ORDER BY 1 [LIMIT n]</c>.
    /// The names come from the ontology and are quoted as identifiers all the same. A cast around the column alone is read as a
    /// function of every row, so the table is scanned for each key; where the column allows it (<paramref name="indexable"/>) it is
    /// compared as itself first, and the source's index decides which rows are looked at. The text comparison keeps the spelling exact.
    /// </summary>
    internal static string SelectWhere(string table, string keyColumn, string column, IReadOnlyList<string> columns, int? limit, bool indexable) =>
        $"SELECT {Columns(keyColumn, columns)} FROM {Identifier(table)} WHERE "
        + (indexable ? $"{Identifier(column)} = @value AND " : "")
        + $"CAST({Identifier(column)} AS TEXT) = @value ORDER BY 1"
        + (limit is { } n ? " LIMIT " + n.ToString(CultureInfo.InvariantCulture) : "");

    /// <summary>
    /// <c>SELECT CAST(key AS TEXT), columns… FROM table WHERE instr(lower(CAST(column AS TEXT)), lower(@words)) &gt; 0 ORDER BY 1 LIMIT n</c> —
    /// the rows whose field has the words in it. SQLite's own <c>lower</c> knows the letters of ASCII; others are compared as written.
    /// </summary>
    internal static string SelectSearched(string table, string keyColumn, string column, IReadOnlyList<string> columns, int limit) =>
        $"SELECT {Columns(keyColumn, columns)} FROM {Identifier(table)} WHERE instr(lower(CAST({Identifier(column)} AS TEXT)), lower(@words)) > 0 ORDER BY 1 LIMIT "
        + limit.ToString(CultureInfo.InvariantCulture);

    /// <summary><c>SELECT CAST(key AS TEXT), columns… FROM table ORDER BY 1</c> — every row, in key order as text.</summary>
    internal static string SelectAll(string table, string keyColumn, IReadOnlyList<string> columns) =>
        $"SELECT {Columns(keyColumn, columns)} FROM {Identifier(table)} ORDER BY 1";

    /// <summary><c>SELECT CAST(max(column) AS TEXT) FROM table</c> — the latest change, as the source spells it.</summary>
    internal static string SelectLatest(string table, string column) =>
        $"SELECT CAST(max({Identifier(column)}) AS TEXT) FROM {Identifier(table)}";

    /// <summary><c>SELECT CAST(key AS TEXT), columns… FROM table WHERE column &gt;= @since ORDER BY 1</c>.</summary>
    internal static string SelectChanged(string table, string keyColumn, IReadOnlyList<string> columns, string column) =>
        $"SELECT {Columns(keyColumn, columns)} FROM {Identifier(table)} WHERE {Identifier(column)} >= @since ORDER BY 1";

    internal static string Identifier(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _transaction.RollbackAsync().ConfigureAwait(false);
        }
        finally
        {
            await _transaction.DisposeAsync().ConfigureAwait(false);
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
