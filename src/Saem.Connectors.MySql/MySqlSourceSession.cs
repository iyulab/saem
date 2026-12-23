using System.Runtime.CompilerServices;
using System.Text.Json;
using MySqlConnector;
using Saem.Query;

namespace Saem.Connectors.MySql;

/// <summary>
/// One person's session to a MySQL source: one connection, in one read-only transaction that is
/// rolled back when the session ends. A write cannot happen here even if a grant would allow it — the
/// transaction refuses it at the source.
/// </summary>
internal sealed class MySqlSourceSession : ISourceSession, IChangedRows, ISearchedSource, IIntegerColumns
{
    private readonly MySqlConnection _connection;

    private MySqlSourceSession(MySqlConnection connection) => _connection = connection;

    public static async Task<ISourceSession> OpenAsync(string connectionString, CancellationToken cancellationToken)
    {
        var connection = new MySqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (var readOnly = new MySqlCommand("START TRANSACTION READ ONLY", connection))
            {
                await readOnly.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            return new MySqlSourceSession(connection);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<SourceRow>> ReadAsync(
        string table,
        string keyColumn,
        string key,
        IReadOnlyList<string> columns,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);

        await using var command = new MySqlCommand(SelectByKey(table, keyColumn, columns), _connection);
        command.Parameters.AddWithValue("@key", key);
        return await ComparedRowsAsync(command, keyColumn, columns, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<SourceRow>> FindAsync(
        string table,
        string keyColumn,
        string column,
        string value,
        IReadOnlyList<string> columns,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);

        await using var command = new MySqlCommand(SelectWhere(table, keyColumn, column, columns, limit), _connection);
        command.Parameters.AddWithValue("@value", value);
        return await ComparedRowsAsync(command, column, columns, cancellationToken).ConfigureAwait(false);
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

        await using var command = new MySqlCommand(SelectSearched(table, keyColumn, column, columns, limit), _connection);
        command.Parameters.AddWithValue("@words", words);
        return await ComparedRowsAsync(command, column, columns, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<SourceRow> ScanAsync(
        string table,
        string keyColumn,
        IReadOnlyList<string> columns,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);

        await using var command = new MySqlCommand(SelectAll(table, keyColumn, columns), _connection);
        await foreach (var row in RowsAsync(command, columns, cancellationToken).ConfigureAwait(false))
        {
            yield return row;
        }
    }

    /// <inheritdoc />
    public async ValueTask<string?> LatestChangeAsync(string table, string column, CancellationToken cancellationToken = default)
    {
        await using var command = new MySqlCommand(SelectLatest(table, column), _connection);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<SourceRow> ScanChangedAsync(
        string table,
        string keyColumn,
        IReadOnlyList<string> columns,
        string column,
        string since,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(since);

        // The text is compared as the column's own type: MySQL converts a string to a temporal or numeric operand.
        await using var command = new MySqlCommand(SelectChanged(table, keyColumn, columns, column), _connection);
        command.Parameters.AddWithValue("@since", since);
        await foreach (var row in RowsAsync(command, columns, cancellationToken).ConfigureAwait(false))
        {
            yield return row;
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> HoldsIntegersAsync(string table, string column, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        var dot = table.IndexOf('.', StringComparison.Ordinal);
        await using var command = new MySqlCommand(
            "SELECT data_type FROM information_schema.columns WHERE table_schema = COALESCE(@schema, DATABASE()) AND table_name = @table AND column_name = @column "
            + "AND column_type NOT LIKE '%zerofill%'", _connection);
        command.Parameters.AddWithValue("@schema", dot < 0 ? null : table[..dot]);
        command.Parameters.AddWithValue("@table", table[(dot + 1)..]);
        command.Parameters.AddWithValue("@column", column);
        return (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))?.ToString()?.ToLowerInvariant()
            is "tinyint" or "smallint" or "mediumint" or "int" or "bigint";
    }

    /// <summary>
    /// The rows of a read that compares <paramref name="compared"/> with a value it was given. A <c>date</c>, <c>datetime</c> or
    /// <c>timestamp</c> column refuses text it cannot read as one with <c>ER_WRONG_VALUE</c> before it looks at a row; the
    /// source did not fail, and the value is what to correct. A numeric, <c>time</c> or <c>year</c> column takes the same text
    /// and names no row.
    /// </summary>
    private static async Task<IReadOnlyList<SourceRow>> ComparedRowsAsync(
        MySqlCommand command, string compared, IReadOnlyList<string> columns, CancellationToken cancellationToken)
    {
        var rows = new List<SourceRow>();
        try
        {
            await foreach (var row in RowsAsync(command, columns, cancellationToken).ConfigureAwait(false))
            {
                rows.Add(row);
            }
        }
        catch (MySqlException e) when (e.ErrorCode == MySqlErrorCode.WrongValue)
        {
            // The server's message quotes the value, so it is not carried along.
            throw new UncomparableValueException(compared);
        }

        return rows;
    }

    private static async IAsyncEnumerable<SourceRow> RowsAsync(
        MySqlCommand command, IReadOnlyList<string> columns, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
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

    /// <summary>
    /// <c>SELECT CAST(key AS CHAR), columns… FROM table WHERE key = @key AND CAST(key AS CHAR) = @key</c>. The names come
    /// from the ontology, not from a caller, and are quoted as identifiers all the same. The column is compared as itself
    /// first, so the source's index on it decides which rows are looked at — a cast around the column alone is read as a
    /// function of every row, and the table is scanned for each key. The key is then compared as text, because a lookup
    /// carries keys as text whatever the column's type: that keeps the spelling exact (a number column does not answer to
    /// <c>007</c> or <c>7.0</c>, which MySQL would read as the number).
    /// </summary>
    internal static string SelectByKey(string table, string keyColumn, IReadOnlyList<string> columns)
    {
        var column = Identifier(keyColumn);
        var key = $"CAST({column} AS CHAR)";
        var select = string.Join(", ", columns.Select(Identifier));
        return $"SELECT {key}{(columns.Count == 0 ? "" : ", " + select)} FROM {QualifiedTable(table)} WHERE {column} = @key AND {key} = @key";
    }

    /// <summary>
    /// <c>SELECT CAST(key AS CHAR), columns… FROM table WHERE column = @value AND CAST(column AS CHAR) = @value ORDER BY 1 LIMIT n</c> —
    /// the rows a field's value names, in key order as text; compared as <see cref="SelectByKey"/> does, the column itself first.
    /// </summary>
    internal static string SelectWhere(string table, string keyColumn, string column, IReadOnlyList<string> columns, int limit)
    {
        var select = string.Join(", ", columns.Select(Identifier));
        var field = Identifier(column);
        return $"SELECT CAST({Identifier(keyColumn)} AS CHAR){(columns.Count == 0 ? "" : ", " + select)} FROM {QualifiedTable(table)} " +
            $"WHERE {field} = @value AND CAST({field} AS CHAR) = @value ORDER BY 1 LIMIT {limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// <c>SELECT CAST(key AS CHAR), columns… FROM table WHERE INSTR(LOWER(CAST(column AS CHAR)), LOWER(@words)) &gt; 0 ORDER BY 1 LIMIT n</c> —
    /// the rows whose field has the words in it. A position, not a pattern: <c>%</c> and <c>_</c> are what they are.
    /// </summary>
    internal static string SelectSearched(string table, string keyColumn, string column, IReadOnlyList<string> columns, int limit)
    {
        var select = string.Join(", ", columns.Select(Identifier));
        return $"SELECT CAST({Identifier(keyColumn)} AS CHAR){(columns.Count == 0 ? "" : ", " + select)} FROM {QualifiedTable(table)} " +
            $"WHERE INSTR(LOWER(CAST({Identifier(column)} AS CHAR)), LOWER(@words)) > 0 ORDER BY 1 LIMIT {limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    /// <summary><c>SELECT CAST(key AS CHAR), columns… FROM table ORDER BY 1</c> — every row, in key order as text.</summary>
    internal static string SelectAll(string table, string keyColumn, IReadOnlyList<string> columns)
    {
        var select = string.Join(", ", columns.Select(Identifier));
        return $"SELECT CAST({Identifier(keyColumn)} AS CHAR){(columns.Count == 0 ? "" : ", " + select)} FROM {QualifiedTable(table)} ORDER BY 1";
    }

    /// <summary><c>SELECT CAST(max(column) AS CHAR) FROM table</c> — the latest change the session sees, as the source spells it.</summary>
    internal static string SelectLatest(string table, string column) =>
        $"SELECT CAST(max({Identifier(column)}) AS CHAR) FROM {QualifiedTable(table)}";

    /// <summary><c>SELECT CAST(key AS CHAR), columns… FROM table WHERE column &gt;= @since ORDER BY 1</c> — the rows changed at or after a latest change.</summary>
    internal static string SelectChanged(string table, string keyColumn, IReadOnlyList<string> columns, string column)
    {
        var select = string.Join(", ", columns.Select(Identifier));
        return $"SELECT CAST({Identifier(keyColumn)} AS CHAR){(columns.Count == 0 ? "" : ", " + select)} FROM {QualifiedTable(table)} WHERE {Identifier(column)} >= @since ORDER BY 1";
    }

    /// <summary>A table name, optionally <c>database.table</c>, each part quoted.</summary>
    internal static string QualifiedTable(string table)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        var dot = table.IndexOf('.', StringComparison.Ordinal);
        return dot < 0 ? Identifier(table) : $"{Identifier(table[..dot])}.{Identifier(table[(dot + 1)..])}";
    }

    internal static string Identifier(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return "`" + name.Replace("`", "``", StringComparison.Ordinal) + "`";
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await using var rollback = new MySqlCommand("ROLLBACK", _connection);
            await rollback.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        finally
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
