using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Saem.Contracts;
using Saem.Query;

namespace Saem.Connectors.MorphDb;

/// <summary>
/// One person's session to a MorphDB source: every request presents their token, and only reads are
/// sent. MorphDB's row-level security, evaluated as that person, decides which rows come back — a row
/// they may not see is not returned, exactly as a row that does not exist.
/// </summary>
internal sealed class MorphDbSourceSession : ISourceSession, IChangedRows, ISearchedSource
{
    /// <summary>Rows asked for per page; the largest the service serves.</summary>
    internal const int PageSize = 1000;

    private readonly HttpClient _http;
    private readonly Guid _projectId;
    private readonly string _token;

    public MorphDbSourceSession(HttpClient http, Guid projectId, string token)
    {
        _http = http;
        _projectId = projectId;
        _token = token;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<SourceRow>> ReadAsync(
        string table,
        KeyParts keyColumns,
        KeyParts key,
        IReadOnlyList<string> columns,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentNullException.ThrowIfNull(keyColumns);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(columns);

        var rows = new List<SourceRow>();
        await foreach (var row in PagesAsync(table, keyColumns, columns, page => ReadByKey(table, keyColumns, key, columns, page), cancellationToken, compared: keyColumns).ConfigureAwait(false))
        {
            rows.Add(row);
        }

        return rows;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<SourceRow>> FindAsync(
        string table, KeyParts keyColumns, KeyParts compared, KeyParts value, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default) =>
        WhereAsync(table, keyColumns, compared, "eq", value, columns, limit, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<SourceRow>> SearchAsync(
        string table, KeyParts keyColumns, string column, string words, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default) =>
        WhereAsync(table, keyColumns, column, "contains", words, columns, limit, cancellationToken);

    private async ValueTask<IReadOnlyList<SourceRow>> WhereAsync(
        string table, KeyParts keyColumns, KeyParts compared, string comparison, KeyParts value, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentNullException.ThrowIfNull(keyColumns);
        ArgumentNullException.ThrowIfNull(compared);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);

        var rows = new List<SourceRow>();
        if (limit == 0)
        {
            return rows;
        }

        var pageSize = Math.Min(limit, PageSize);
        await foreach (var row in PagesAsync(table, keyColumns, columns, page => ReadWhere(table, keyColumns, compared, value, columns, page, pageSize, comparison), cancellationToken, compared: compared).ConfigureAwait(false))
        {
            rows.Add(row);
            if (rows.Count == limit)
            {
                break;
            }
        }

        return rows;
    }

    /// <inheritdoc />
    public IAsyncEnumerable<SourceRow> ScanAsync(
        string table,
        KeyParts keyColumns,
        IReadOnlyList<string> columns,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentNullException.ThrowIfNull(keyColumns);
        ArgumentNullException.ThrowIfNull(columns);

        return PagesAsync(table, keyColumns, columns, page => ReadAll(table, keyColumns, columns, page), cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<string?> LatestChangeAsync(string table, string column, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(column);

        // The first row of the latest-first order is the latest; the pages after it are never asked.
        await foreach (var row in PagesAsync(table, column, [column], page => ReadLatest(table, column, page), cancellationToken).ConfigureAwait(false))
        {
            return row.Key.Text;
        }

        return null;
    }

    /// <inheritdoc />
    public IAsyncEnumerable<SourceRow> ScanChangedAsync(
        string table,
        KeyParts keyColumns,
        IReadOnlyList<string> columns,
        string column,
        string since,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentNullException.ThrowIfNull(keyColumns);
        ArgumentException.ThrowIfNullOrWhiteSpace(column);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(since);

        return PagesAsync(table, keyColumns, columns, page => ReadChanged(table, keyColumns, columns, column, since, page), cancellationToken);
    }

    private async IAsyncEnumerable<SourceRow> PagesAsync(
        string table,
        KeyParts keyColumns,
        IReadOnlyList<string> columns,
        Func<int, string> pageUri,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        KeyParts? compared = null)
    {
        for (var page = 1; ; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, pageUri(page));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            request.Headers.Add("X-Project-Id", _projectId.ToString());

            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (compared is not null && await RefusedValueOfAsync(response, compared, cancellationToken).ConfigureAwait(false) is { } refused)
                {
                    throw new UncomparableValueException(refused);
                }

                throw new MorphDbSourceException(
                    $"The source answered {(int)response.StatusCode} reading '{table}'.", response.StatusCode);
            }

            using var body = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            foreach (var record in body.RootElement.GetProperty("data").EnumerateArray())
            {
                var data = record.GetProperty("data");
                var values = new Dictionary<string, JsonElement>(columns.Count, StringComparer.Ordinal);
                foreach (var column in columns)
                {
                    values[column] = data.TryGetProperty(column, out var value)
                        ? value.Clone()
                        : JsonSerializer.SerializeToElement<object?>(null);
                }

                yield return new SourceRow(new KeyParts(keyColumns.Select(k => AsText(data.GetProperty(k)))), values);
            }

            // The end of a table is something the page says. A page that does not say it (a proxy's page, a service of another version)
            // has not shown the table was read whole — a pass that retires every edge it did not see would take it for an emptied one.
            if (!body.RootElement.GetProperty("pagination").TryGetProperty("hasNext", out var hasNext) || hasNext.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new MorphDbSourceException(
                    $"The source's page of '{table}' does not say whether another follows ('hasNext'), so it cannot be told whether the table was read whole.", response.StatusCode);
            }

            if (!hasNext.GetBoolean())
            {
                yield break;
            }
        }
    }

    /// <summary>
    /// Whether the service refused the request because of the value <paramref name="column"/> was compared with: a 400 whose
    /// <c>code</c> is <c>VALIDATION_ERROR</c> and whose <c>details</c> name that column. The service's own words are not read —
    /// they quote the value — and any other refusal (another status, another code, another column, a body that is not the
    /// service's error) is not this one.
    /// </summary>
    private static async ValueTask<string?> RefusedValueOfAsync(HttpResponseMessage response, KeyParts columns, CancellationToken cancellationToken)
    {
        if (response.StatusCode != System.Net.HttpStatusCode.BadRequest || response.Content.Headers.ContentLength is > MaxErrorBytes)
        {
            return null;
        }

        try
        {
            using var error = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
            return error.RootElement.ValueKind == JsonValueKind.Object
                && error.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String && code.GetString() == "VALIDATION_ERROR"
                && error.RootElement.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object
                    ? columns.FirstOrDefault(column => details.TryGetProperty(column, out _))
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The largest error body read to learn why a find was refused; a larger one is not the service's error.</summary>
    private const int MaxErrorBytes = 64 * 1024;

    /// <summary>
    /// A filter's value as the service reads it as written. The service trims the value and takes one pair of quotes off a quoted one
    /// (it has no escape inside), so a bare value loses the spaces around it and one that begins and ends in a quote loses those; wrapped
    /// in one more pair, it is exactly the text between the outer quotes.
    /// </summary>
    private static string Quoted(string value) => "\"" + value + "\"";

    /// <summary>One condition for each compared column, each a <c>filter</c> of its own: the service takes them all together.</summary>
    private static string Filters(KeyParts compared, string comparison, KeyParts value) =>
        string.Join('&', compared.Select((column, i) => "filter=" + Uri.EscapeDataString($"{column}:{comparison}:{Quoted(value[i])}")));

    private static string InKeyOrder(KeyParts keyColumns) => Uri.EscapeDataString(string.Join(',', keyColumns.Select(k => k + ":asc")));

    /// <summary>
    /// <c>api/data/{table}?filter={key}:eq:{value}&amp;select={key},{columns…}&amp;page=…&amp;pageSize=…</c> —
    /// relative to the source's base address. Every part is escaped; the filter separates on its first
    /// two colons only, so a key that contains one is compared whole.
    /// </summary>
    internal static string ReadByKey(string table, KeyParts keyColumns, KeyParts key, IReadOnlyList<string> columns, int page)
    {
        var select = string.Join(',', keyColumns.Concat(columns).Distinct(StringComparer.Ordinal));
        return string.Create(CultureInfo.InvariantCulture,
            $"api/data/{Uri.EscapeDataString(table)}?{Filters(keyColumns, "eq", key)}" +
            $"&select={Uri.EscapeDataString(select)}&page={page}&pageSize={PageSize}");
    }

    /// <summary>
    /// <c>api/data/{table}?filter={column}:eq:{value}&amp;select={key},{columns…}&amp;orderBy={key}:asc&amp;page=…&amp;pageSize=…</c>
    /// — the rows a field's value names, in key order, a page at a time; or, with <c>contains</c> for <c>eq</c>, the rows whose field has
    /// the words in it (the service looks letter case aside, and reads nothing in them as a pattern).
    /// </summary>
    internal static string ReadWhere(string table, KeyParts keyColumns, KeyParts compared, KeyParts value, IReadOnlyList<string> columns, int page, int pageSize, string comparison = "eq")
    {
        var select = string.Join(',', keyColumns.Concat(columns).Distinct(StringComparer.Ordinal));
        return string.Create(CultureInfo.InvariantCulture,
            $"api/data/{Uri.EscapeDataString(table)}?{Filters(compared, comparison, value)}" +
            $"&select={Uri.EscapeDataString(select)}&orderBy={InKeyOrder(keyColumns)}&page={page}&pageSize={pageSize}");
    }

    /// <summary>
    /// <c>api/data/{table}?select={key},{columns…}&amp;orderBy={key}:asc&amp;page=…&amp;pageSize=…</c> — every row,
    /// in key order; the service ends every page's order with <c>_id</c>, so consecutive pages neither
    /// repeat nor skip a row.
    /// </summary>
    internal static string ReadAll(string table, KeyParts keyColumns, IReadOnlyList<string> columns, int page)
    {
        var select = string.Join(',', keyColumns.Concat(columns).Distinct(StringComparer.Ordinal));
        return string.Create(CultureInfo.InvariantCulture,
            $"api/data/{Uri.EscapeDataString(table)}?select={Uri.EscapeDataString(select)}" +
            $"&orderBy={InKeyOrder(keyColumns)}&page={page}&pageSize={PageSize}");
    }

    /// <summary>
    /// <c>api/data/{table}?filter={column}:isnotnull&amp;select={column}&amp;orderBy={column}:desc&amp;page=…&amp;pageSize=1</c> —
    /// the latest value of the column, one row a page; a row that leaves it empty is not a change.
    /// </summary>
    internal static string ReadLatest(string table, string column, int page) =>
        string.Create(CultureInfo.InvariantCulture,
            $"api/data/{Uri.EscapeDataString(table)}?filter={Uri.EscapeDataString($"{column}:isnotnull")}" +
            $"&select={Uri.EscapeDataString(column)}&orderBy={Uri.EscapeDataString($"{column}:desc")}&page={page}&pageSize=1");

    /// <summary>
    /// <c>api/data/{table}?filter={column}:gte:{since}&amp;select={key},{columns…}&amp;orderBy={key}:asc&amp;page=…&amp;pageSize=…</c> —
    /// the rows changed at or after a latest change, in key order.
    /// </summary>
    internal static string ReadChanged(string table, KeyParts keyColumns, IReadOnlyList<string> columns, string column, string since, int page)
    {
        var select = string.Join(',', keyColumns.Concat(columns).Distinct(StringComparer.Ordinal));
        return string.Create(CultureInfo.InvariantCulture,
            $"api/data/{Uri.EscapeDataString(table)}?filter={Uri.EscapeDataString($"{column}:gte:{since}")}" +
            $"&select={Uri.EscapeDataString(select)}&orderBy={InKeyOrder(keyColumns)}&page={page}&pageSize={PageSize}");
    }

    private static string AsText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        _ => value.GetRawText(),
    };

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
