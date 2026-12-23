using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Saem.Contracts;
using Saem.Query;

namespace Saem.Connectors.OData;

/// <summary>
/// A session to an application's OData interface. Conditions are written by the type the metadata gives the column, and what comes
/// back is compared once more as text: a service that matches without regard to case, or reads <c>007</c> as 7, does not decide
/// here which entity a key names. Pages follow one another by the last row's place in the order, never by counting rows — the
/// application is in use while it is read, and a count would skip a row when one before it leaves.
/// </summary>
internal sealed class ODataSourceSession(ODataSource.Service service) : ISourceSession, IChangedRows, ISearchedSource, IIntegerColumns
{
    /// <summary>Rows asked for per page. Services limit what may be asked for, and refuse more; this is under the common limits.</summary>
    internal const int PageSize = 500;

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<SourceRow>> ReadAsync(
        string table, KeyParts keyColumns, KeyParts key, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
        WhereAsync(table, keyColumns, keyColumns, key, columns, limit: null, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<SourceRow>> FindAsync(
        string table, KeyParts keyColumns, KeyParts compared, KeyParts value, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        return WhereAsync(table, keyColumns, compared, value, columns, limit, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<SourceRow>> SearchAsync(
        string table, KeyParts keyColumns, string column, string words, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        return WhereAsync(table, keyColumns, column, words, columns, limit, cancellationToken, words: true);
    }

    /// <inheritdoc />
    public async ValueTask<bool> HoldsIntegersAsync(string table, string column, CancellationToken cancellationToken = default) =>
        (await service.SetAsync(table, [column], cancellationToken).ConfigureAwait(false)).Columns[column].Type
            is "Edm.Byte" or "Edm.SByte" or "Edm.Int16" or "Edm.Int32" or "Edm.Int64";

    /// <inheritdoc />
    public IAsyncEnumerable<SourceRow> ScanAsync(string table, KeyParts keyColumns, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
        WholeAsync(table, keyColumns, columns, changed: null, cancellationToken);

    /// <inheritdoc />
    public IAsyncEnumerable<SourceRow> ScanChangedAsync(
        string table, KeyParts keyColumns, IReadOnlyList<string> columns, string column, string since, CancellationToken cancellationToken = default) =>
        WholeAsync(table, keyColumns, columns, (column, since), cancellationToken);

    /// <inheritdoc />
    public async ValueTask<string?> LatestChangeAsync(string table, string column, CancellationToken cancellationToken = default)
    {
        await service.SetAsync(table, [column], cancellationToken).ConfigureAwait(false);
        var (rows, _) = await service.PageAsync(table, Query([column], $"{column} ne null", $"{column} desc", 1), cancellationToken).ConfigureAwait(false);
        return rows.Count == 0 ? null : Text(Column(rows[0], table, column));
    }

    private async ValueTask<IReadOnlyList<SourceRow>> WhereAsync(
        string table, KeyParts keyColumns, KeyParts compared, KeyParts value, IReadOnlyList<string> columns, int? limit, CancellationToken cancellationToken, bool words = false)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(columns);
        IReadOnlyList<string> read = [.. keyColumns, .. compared, .. columns];
        var set = await service.SetAsync(table, read, cancellationToken).ConfigureAwait(false);
        if (words && compared.FirstOrDefault(c => set.Columns[c].Type != "Edm.String") is { } unworded)
        {
            throw new ODataSourceException($"The column '{unworded}' is of the type '{set.Columns[unworded].Type}', and words are looked for in text only.");
        }

        var condition = string.Join(" and ", compared.Select((column, i) => words
            ? $"contains(tolower({column}),{set.Columns[column].Literal(value[i].ToLowerInvariant())})"
            : $"{column} eq {set.Columns[column].Literal(value[i]) ?? throw new UncomparableValueException(column)}"));
        var rows = new List<SourceRow>();
        if (limit == 0)
        {
            return rows;
        }

        await foreach (var row in RowsAsync(table, set, read, keyColumns, condition, Math.Min(limit ?? PageSize, PageSize), untilEmpty: false, cancellationToken).ConfigureAwait(false))
        {
            var held = Held(row, table, compared);
            if ((words ? held?.Text.Contains(value.Text, StringComparison.OrdinalIgnoreCase) == true : held == value) && Held(row, table, keyColumns) is { } rowKey)
            {
                rows.Add(Row(row, table, rowKey, columns));
                if (rows.Count == limit)
                {
                    break;
                }
            }
        }

        return rows;
    }

    private async IAsyncEnumerable<SourceRow> WholeAsync(
        string table, KeyParts keyColumns, IReadOnlyList<string> columns, (string Column, string Since)? changed, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(columns);
        IReadOnlyList<string> read = [.. keyColumns, .. columns, .. changed is { } c ? [c.Column] : Array.Empty<string>()];
        var set = await service.SetAsync(table, read, cancellationToken).ConfigureAwait(false);
        var condition = changed is { } at ? $"{at.Column} ge {set.Columns[at.Column].Literal(at.Since) ?? throw new UncomparableValueException(at.Column)}" : null;

        // A pass retires what it did not see, so its end is a page with nothing in it: a service that gives fewer rows than asked
        // for without saying more follow is then read whole all the same.
        await foreach (var row in RowsAsync(table, set, read, keyColumns, condition, PageSize, untilEmpty: true, cancellationToken).ConfigureAwait(false))
        {
            yield return Row(row, table, Held(row, table, keyColumns)!, columns);
        }
    }

    /// <summary>
    /// The rows that meet <paramref name="condition"/> and have a key, in key order. Rows that share a declared key are told apart by the set's own
    /// key, so a page that ends between two of them does not lose the second.
    /// </summary>
    private async IAsyncEnumerable<JsonElement> RowsAsync(
        string table, ODataSet set, IReadOnlyList<string> read, KeyParts keyColumns, string? condition, int pageSize, bool untilEmpty, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string[] order = [.. keyColumns.Concat(set.Key).Distinct(StringComparer.Ordinal)];
        string[] columns = [.. read.Concat(order).Distinct(StringComparer.Ordinal)];

        // A row without a key is one no lookup can name; the set's own key is never empty, so the condition is left out there.
        var named = string.Join(" and ", keyColumns.Except(set.Key, StringComparer.Ordinal).Select(k => $"{k} ne null"));
        for (string? after = null; ;)
        {
            var filter = string.Join(" and ", new[] { condition, named, after }.Where(c => !string.IsNullOrEmpty(c)));
            var (rows, more) = await service.PageAsync(table, Query(columns, filter, string.Join(',', order), pageSize), cancellationToken).ConfigureAwait(false);
            foreach (var row in rows)
            {
                yield return row;
            }

            if (rows.Count == 0 && more)
            {
                throw new ODataSourceException($"The service's page of '{table}' holds no row and says more follow, so the rest cannot be reached.");
            }

            if (rows.Count == 0 || (!untilEmpty && !more && rows.Count < pageSize))
            {
                yield break;
            }

            var next = After(table, set, order, rows[^1]);
            after = next != after ? next : throw new ODataSourceException($"The service's pages of '{table}' do not go on past the last row.");
        }
    }

    /// <summary>The rows after <paramref name="last"/> in the order of <paramref name="order"/>: a later first column, or the same and a later second, and so on.</summary>
    private static string After(string table, ODataSet set, string[] order, JsonElement last)
    {
        var at = order.Select(column => (Column: column, Value: Text(Column(last, table, column)) is { } text ? set.Columns[column].Literal(text) : null)).ToArray();
        if (at.FirstOrDefault(a => a.Value is null) is { Column: { } unread })
        {
            throw new ODataSourceException($"A row of '{table}' holds a '{unread}' that is not of the type its metadata gives, so the rows after it cannot be asked for.");
        }

        var places = at.Select((a, i) => string.Join(" and ", at.Take(i).Select(b => $"{b.Column} eq {b.Value}").Append($"{a.Column} gt {a.Value}"))).ToArray();
        return places.Length == 1 ? places[0] : $"({string.Join(" or ", places.Select(p => $"({p})"))})";
    }

    private static string Query(IEnumerable<string> columns, string filter, string order, int top) =>
        string.Create(CultureInfo.InvariantCulture,
            $"$select={string.Join(',', columns.Distinct(StringComparer.Ordinal).Select(Uri.EscapeDataString))}{(filter.Length == 0 ? "" : "&$filter=" + Uri.EscapeDataString(filter))}&$orderby={Uri.EscapeDataString(order)}&$top={top}");

    /// <summary>A column of a row. The service gives an empty column as null; one that is not there was not answered, and is not an empty one.</summary>
    private static JsonElement Column(JsonElement row, string table, string column) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(column, out var value)
            ? value
            : throw new ODataSourceException($"A row of '{table}' came without the column '{column}' that was asked for.");

    /// <summary>What <paramref name="columns"/> of the row hold together; null when any of them holds nothing.</summary>
    private static KeyParts? Held(JsonElement row, string table, KeyParts columns)
    {
        var held = columns.Select(c => Text(Column(row, table, c))).ToList();
        return held.Contains(null) ? null : new KeyParts(held!);
    }

    private static SourceRow Row(JsonElement row, string table, KeyParts rowKey, IReadOnlyList<string> columns) =>
        new(rowKey, columns.Distinct(StringComparer.Ordinal).ToDictionary(c => c, c => Column(row, table, c), StringComparer.Ordinal));

    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => value.GetString(),
        _ => value.GetRawText(),
    };

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
