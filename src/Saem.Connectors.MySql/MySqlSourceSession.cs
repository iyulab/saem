using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MySqlConnector;
using Saem.Contracts;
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
        KeyParts keyColumns,
        KeyParts key,
        IReadOnlyList<string> columns,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);

        return await ComparedAsync(table, keyColumns, keyColumns, key, columns, limit: null, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<SourceRow>> FindAsync(
        string table,
        KeyParts keyColumns,
        KeyParts compared,
        KeyParts value,
        IReadOnlyList<string> columns,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);

        return await ComparedAsync(table, keyColumns, compared, value, columns, limit, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The rows whose <paramref name="compared"/> columns hold <paramref name="value"/>, each column compared with its own part.</summary>
    private async ValueTask<IReadOnlyList<SourceRow>> ComparedAsync(
        string table, KeyParts keyColumns, KeyParts compared, KeyParts value, IReadOnlyList<string> columns, int? limit, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand(SelectWhere(table, keyColumns, compared, columns, limit), _connection);
        for (var i = 0; i < compared.Count; i++)
        {
            command.Parameters.AddWithValue("@" + Parameter(compared, i), value[i]);
        }

        return await ComparedRowsAsync(command, compared.Text, keyColumns.Count, columns, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<SourceRow>> SearchAsync(
        string table,
        KeyParts keyColumns,
        string column,
        string words,
        IReadOnlyList<string> columns,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);

        await using var command = new MySqlCommand(SelectSearched(table, keyColumns, column, columns, limit), _connection);
        command.Parameters.AddWithValue("@words", words);
        return await ComparedRowsAsync(command, column, keyColumns.Count, columns, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<SourceRow> ScanAsync(
        string table,
        KeyParts keyColumns,
        IReadOnlyList<string> columns,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);

        await using var command = new MySqlCommand(SelectAll(table, keyColumns, columns), _connection);
        await foreach (var row in RowsAsync(command, keyColumns.Count, columns, cancellationToken).ConfigureAwait(false))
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
        KeyParts keyColumns,
        IReadOnlyList<string> columns,
        string column,
        string since,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(since);

        // The text is compared as the column's own type: MySQL converts a string to a temporal or numeric operand.
        await using var command = new MySqlCommand(SelectChanged(table, keyColumns, columns, column), _connection);
        command.Parameters.AddWithValue("@since", since);
        await foreach (var row in RowsAsync(command, keyColumns.Count, columns, cancellationToken).ConfigureAwait(false))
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
        MySqlCommand command, string compared, int keys, IReadOnlyList<string> columns, CancellationToken cancellationToken)
    {
        var rows = new List<SourceRow>();
        try
        {
            await foreach (var row in RowsAsync(command, keys, columns, cancellationToken).ConfigureAwait(false))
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
        MySqlCommand command, int keys, IReadOnlyList<string> columns, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var key = new string[keys];
            var named = true;
            for (var i = 0; i < keys && named; i++)
            {
                named = !await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false);
                key[i] = named ? reader.GetString(i) : "";
            }

            if (!named)
            {
                // A row that leaves a key column empty is one no lookup can name; a scan reads past it.
                continue;
            }

            var values = new Dictionary<string, JsonElement>(columns.Count, StringComparer.Ordinal);
            for (var i = 0; i < columns.Count; i++)
            {
                values[columns[i]] = await reader.IsDBNullAsync(keys + i, cancellationToken).ConfigureAwait(false)
                    ? JsonSerializer.SerializeToElement<object?>(null)
                    : JsonSerializer.SerializeToElement(reader.GetValue(keys + i));
            }

            yield return new SourceRow(new KeyParts(key), values);
        }
    }

    /// <summary>
    /// <c>SELECT CAST(key AS CHAR), columns… FROM table WHERE column = @value AND CAST(column AS CHAR) = @value</c>, with
    /// <c>ORDER BY 1 LIMIT n</c> where a limit is given — the pair of comparisons for each compared column. The names come
    /// from the ontology, not from a caller, and are quoted as identifiers all the same. The column is compared as itself
    /// first, so the source's index on it decides which rows are looked at — a cast around the column alone is read as a
    /// function of every row, and the table is scanned for each value. It is then compared as text, because a lookup
    /// carries values as text whatever the column's type: that keeps the spelling exact (a number column does not answer to
    /// <c>007</c> or <c>7.0</c>, which MySQL would read as the number).
    /// </summary>
    internal static string SelectWhere(string table, KeyParts keyColumns, KeyParts compared, IReadOnlyList<string> columns, int? limit) =>
        $"SELECT {Selected(keyColumns, columns)} FROM {QualifiedTable(table)} WHERE "
        + string.Join(" AND ", compared.Select((column, i) => $"{Identifier(column)} = @{Parameter(compared, i)} AND CAST({Identifier(column)} AS CHAR) = @{Parameter(compared, i)}"))
        + (limit is { } n ? $" {InKeyOrder(keyColumns)} LIMIT {n.ToString(CultureInfo.InvariantCulture)}" : "");

    /// <summary>
    /// <c>SELECT CAST(key AS CHAR), columns… FROM table WHERE INSTR(LOWER(CAST(column AS CHAR)), LOWER(@words)) &gt; 0 ORDER BY 1 LIMIT n</c> —
    /// the rows whose field has the words in it. A position, not a pattern: <c>%</c> and <c>_</c> are what they are.
    /// </summary>
    internal static string SelectSearched(string table, KeyParts keyColumns, string column, IReadOnlyList<string> columns, int limit) =>
        $"SELECT {Selected(keyColumns, columns)} FROM {QualifiedTable(table)} " +
        $"WHERE INSTR(LOWER(CAST({Identifier(column)} AS CHAR)), LOWER(@words)) > 0 {InKeyOrder(keyColumns)} LIMIT {limit.ToString(CultureInfo.InvariantCulture)}";

    /// <summary><c>SELECT CAST(key AS CHAR), columns… FROM table ORDER BY 1</c> — every row, in key order as text.</summary>
    internal static string SelectAll(string table, KeyParts keyColumns, IReadOnlyList<string> columns) =>
        $"SELECT {Selected(keyColumns, columns)} FROM {QualifiedTable(table)} {InKeyOrder(keyColumns)}";

    /// <summary>The key columns as text, then the asked columns as they are.</summary>
    private static string Selected(KeyParts keyColumns, IReadOnlyList<string> columns) =>
        string.Join(", ", keyColumns.Select(k => $"CAST({Identifier(k)} AS CHAR)").Concat(columns.Select(Identifier)));

    private static string InKeyOrder(KeyParts keyColumns) => "ORDER BY " + string.Join(", ", keyColumns.Select((_, i) => (i + 1).ToString(CultureInfo.InvariantCulture)));

    /// <summary>The parameter a compared column's value is sent as: <c>value</c>, or <c>value1</c>, <c>value2</c>… for several.</summary>
    private static string Parameter(KeyParts compared, int i) => compared.Count == 1 ? "value" : "value" + (i + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary><c>SELECT CAST(max(column) AS CHAR) FROM table</c> — the latest change the session sees, as the source spells it.</summary>
    internal static string SelectLatest(string table, string column) =>
        $"SELECT CAST(max({Identifier(column)}) AS CHAR) FROM {QualifiedTable(table)}";

    /// <summary><c>SELECT CAST(key AS CHAR), columns… FROM table WHERE column &gt;= @since ORDER BY 1</c> — the rows changed at or after a latest change.</summary>
    internal static string SelectChanged(string table, KeyParts keyColumns, IReadOnlyList<string> columns, string column) =>
        $"SELECT {Selected(keyColumns, columns)} FROM {QualifiedTable(table)} WHERE {Identifier(column)} >= @since {InKeyOrder(keyColumns)}";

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
