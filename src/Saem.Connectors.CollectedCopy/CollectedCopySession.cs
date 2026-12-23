using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Saem.Contracts;
using Saem.Query;

namespace Saem.Connectors.CollectedCopy;

/// <summary>
/// A session to a collected copy. Every page says up to when the copy has caught up with its source, and the session keeps the
/// oldest it was given per table (<see cref="AsOf"/>): what it read is no more current than that. Keys and values are compared
/// as the text the copy holds — the service compares them as the column's type, so a row it returns for another spelling
/// (<c>007</c> for a key 7) is left out, as in the other sources.
/// </summary>
internal sealed class CollectedCopySession(HttpClient http, string key) : ISourceSession, ICopiedSource
{
    /// <summary>Items asked for per page; the most the service gives.</summary>
    internal const int PageSize = 1000;

    /// <summary>The largest error body read to learn the service's name for a refusal; a larger one is not the service's error.</summary>
    private const int MaxErrorBytes = 64 * 1024;

    /// <summary>The service's name for a read it does not answer as asked.</summary>
    private const string InvalidRead = "invalid-read";

    /// <summary>The service's name, beside <see cref="InvalidRead"/>, for a condition whose value is not one its column holds.</summary>
    private const string ValueDoesNotFit = "value-does-not-fit";

    private readonly Dictionary<string, DateTimeOffset> _asOf = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public DateTimeOffset? AsOf(string table) => _asOf.TryGetValue(table, out var at) ? at : null;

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
    public async IAsyncEnumerable<SourceRow> ScanAsync(
        string table, KeyParts keyColumns, IReadOnlyList<string> columns, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keyColumns);
        ArgumentNullException.ThrowIfNull(columns);
        await foreach (var content in ContentsAsync(table, condition: null, PageSize, cancellationToken).ConfigureAwait(false))
        {
            // A row with no key is one no lookup can name; a scan reads past it, as the other sources do.
            if (Held(content, table, keyColumns) is { } rowKey)
            {
                yield return Row(content, table, rowKey, columns);
            }
        }
    }

    private async ValueTask<IReadOnlyList<SourceRow>> WhereAsync(
        string table, KeyParts keyColumns, KeyParts compared, KeyParts value, IReadOnlyList<string> columns, int? limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keyColumns);
        ArgumentNullException.ThrowIfNull(compared);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(columns);

        var rows = new List<SourceRow>();
        if (limit == 0)
        {
            return rows;
        }

        await foreach (var content in ContentsAsync(table, (compared, value), Math.Min(limit ?? PageSize, PageSize), cancellationToken).ConfigureAwait(false))
        {
            if (Held(content, table, compared) == value && Held(content, table, keyColumns) is { } rowKey)
            {
                rows.Add(Row(content, table, rowKey, columns));
                if (rows.Count == limit)
                {
                    break;
                }
            }
        }

        return rows;
    }

    /// <summary>The content of every item the read gives, page by page.</summary>
    private async IAsyncEnumerable<JsonElement> ContentsAsync(
        string table, (KeyParts Columns, KeyParts Value)? condition, int pageSize, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        for (string? after = null; ;)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Items(table, condition, pageSize, after));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var (code, fault) = await ReasonAsync(response, cancellationToken).ConfigureAwait(false);

                // The one refusal the asker can mend: the value given is not one the compared column holds. The copy says so
                // by name; a service that gives no such name (an older one) is failed as before.
                if (condition is { } asked && response.StatusCode == HttpStatusCode.BadRequest && code == InvalidRead && fault == ValueDoesNotFit)
                {
                    throw new UncomparableValueException(asked.Columns.Text);
                }

                throw new CollectedCopyException(
                    $"The copy answered {(int)response.StatusCode}{(code is null ? "" : fault is null ? $" ({code})" : $" ({code}: {fault})")} reading '{table}'{(condition is { } c ? $" by '{c.Columns}'" : "")}.",
                    response.StatusCode, code, fault);
            }

            using var body = await PageAsync(response, table, cancellationToken).ConfigureAwait(false);
            var page = body.RootElement;

            // What a copy says is only as current as this; a page that leaves it out could not be told from the source's own word.
            if (!page.TryGetProperty("currentAsOf", out var at) || at.ValueKind != JsonValueKind.String || !at.TryGetDateTimeOffset(out var asOf))
            {
                throw Unreadable(table, "does not say up to when the copy is current ('currentAsOf')", response);
            }

            _asOf[table] = _asOf.TryGetValue(table, out var known) && known < asOf ? known : asOf;

            if (!page.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                throw Unreadable(table, "holds no items", response);
            }

            foreach (var item in items.EnumerateArray())
            {
                yield return item.ValueKind == JsonValueKind.Object && item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object
                    ? content.Clone()
                    : throw Unreadable(table, "holds an item without its content", response);
            }

            // The end is something the page says. One that does not say it has not shown the table was read whole, and a pass that
            // retires every edge it did not see would take it for an emptied one.
            if (!page.TryGetProperty("more", out var more) || more.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw Unreadable(table, "does not say whether another follows ('more')", response);
            }

            if (!more.GetBoolean())
            {
                yield break;
            }

            var next = page.TryGetProperty("next", out var cursor) && cursor.ValueKind == JsonValueKind.String ? cursor.GetString() : null;
            after = next is { Length: > 0 } && next != after ? next : throw Unreadable(table, "says another follows and not from where ('next')", response);
        }
    }

    /// <summary><c>datasets/{table}/items?{column}=eq.{value}&amp;limit=…&amp;after=…</c>, relative to the source's base address, every part escaped.</summary>
    internal static string Items(string table, (KeyParts Columns, KeyParts Value)? condition, int pageSize, string? after) =>
        string.Create(CultureInfo.InvariantCulture,
            $"datasets/{Uri.EscapeDataString(table)}/items?{(condition is { } c ? string.Concat(c.Columns.Select((column, i) => $"{Uri.EscapeDataString(column)}=eq.{Uri.EscapeDataString(c.Value[i])}&")) : "")}limit={pageSize}{(after is null ? "" : $"&after={Uri.EscapeDataString(after)}")}");

    private static async ValueTask<JsonDocument> PageAsync(HttpResponseMessage response, string table, CancellationToken cancellationToken)
    {
        JsonDocument body;
        try
        {
            body = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw Unreadable(table, "is not JSON", response);
        }

        if (body.RootElement.ValueKind == JsonValueKind.Object)
        {
            return body;
        }

        body.Dispose();
        throw Unreadable(table, "is not an object", response);
    }

    private static CollectedCopyException Unreadable(string table, string what, HttpResponseMessage response) =>
        new($"The copy's page of '{table}' {what}, so it cannot be answered from.", response.StatusCode);

    /// <summary>
    /// The refusal's <c>code</c> and, where the service says who can mend the read, its <c>fault</c> — their names, and none of
    /// its words, which may quote the request.
    /// </summary>
    private static async ValueTask<(string? Code, string? Fault)> ReasonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is null or > MaxErrorBytes)
        {
            return default;
        }

        try
        {
            using var error = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
            return error.RootElement.ValueKind == JsonValueKind.Object ? (Name(error.RootElement, "code"), Name(error.RootElement, "fault")) : default;
        }
        catch (JsonException)
        {
            return default;
        }
    }

    /// <summary>A member that is a name — short, of letters, digits and hyphens — or nothing: anything else could be the request's own words.</summary>
    private static string? Name(JsonElement error, string member) =>
        error.TryGetProperty(member, out var value) && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 and <= 64 } name && name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-')
            ? name
            : null;

    /// <summary>
    /// A column of an item. The copy holds an empty column as null; one that is not there was never copied, and stating it as empty
    /// would be a fact nobody collected.
    /// </summary>
    private static JsonElement Column(JsonElement content, string table, string column) =>
        content.TryGetProperty(column, out var value)
            ? value
            : throw new CollectedCopyException($"The copy of '{table}' holds no column '{column}'.");

    /// <summary>What <paramref name="columns"/> of the item hold together; null when any of them holds nothing.</summary>
    private static KeyParts? Held(JsonElement content, string table, KeyParts columns)
    {
        var held = columns.Select(c => Text(Column(content, table, c))).ToList();
        return held.Contains(null) ? null : new KeyParts(held!);
    }

    private static SourceRow Row(JsonElement content, string table, KeyParts rowKey, IReadOnlyList<string> columns) =>
        new(rowKey, columns.Distinct(StringComparer.Ordinal).ToDictionary(c => c, c => Column(content, table, c), StringComparer.Ordinal));

    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => value.GetString(),
        _ => value.GetRawText(),
    };

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
