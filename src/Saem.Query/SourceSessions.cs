using System.Text.Json;

namespace Saem.Query;

/// <summary>
/// Opens sessions to the source systems as one person — the one a lookup is run for. An instance is
/// made per lookup with that person's credentials already bound; the walk never sees a credential,
/// and cannot read as anyone else.
/// </summary>
public interface ISourceSessions
{
    /// <summary>Opens a session to <paramref name="system"/> as the person.</summary>
    ValueTask<ISourceSession> OpenAsync(string system, CancellationToken cancellationToken = default);
}

/// <summary>
/// A session to one source system as one person. The source enforces what the person may see: a row
/// they may not see is simply not returned, exactly as a row that does not exist.
/// </summary>
public interface ISourceSession : IAsyncDisposable
{
    /// <summary>
    /// Reads the row of <paramref name="table"/> whose <paramref name="keyColumn"/> equals
    /// <paramref name="key"/>, with the named columns. Returns no row when there is none the person
    /// may see.
    /// </summary>
    ValueTask<IReadOnlyList<SourceRow>> ReadAsync(
        string table,
        string keyColumn,
        string key,
        IReadOnlyList<string> columns,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the rows of <paramref name="table"/> whose <paramref name="column"/> holds <paramref name="value"/>
    /// (compared as text, as the key is), each keyed by <paramref name="keyColumn"/> and with the named columns,
    /// in key order — at most <paramref name="limit"/>. The source's rules decide which rows the person sees,
    /// exactly as for <see cref="ReadAsync"/>. How an entity is found by a field it is not keyed by.
    /// </summary>
    /// <exception cref="UncomparableValueException">
    /// The source can tell that it refused the read because <paramref name="value"/> is not a value <paramref name="column"/> holds.
    /// A source that cannot tell fails the read as it fails any other.
    /// </exception>
    ValueTask<IReadOnlyList<SourceRow>> FindAsync(
        string table,
        string keyColumn,
        string column,
        string value,
        IReadOnlyList<string> columns,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads every row of <paramref name="table"/> the person may see, with the named columns, ordered by
    /// <paramref name="keyColumn"/> (as the source orders it, so two passes meet the rows in the same order) — a pass over a whole table, as the
    /// materialization of a group's edges makes, rather than one row a walk asked for. Rows arrive as
    /// the source sends them; the source's rules decide which, exactly as for <see cref="ReadAsync"/>.
    /// </summary>
    IAsyncEnumerable<SourceRow> ScanAsync(
        string table,
        string keyColumn,
        IReadOnlyList<string> columns,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A session that can narrow a pass over a table to the rows changed since the last one, by a column the source sets
/// when a row changes (an entity type's <c>changedAt</c>). The value it is compared by is the source's own, spelled as
/// the source spells it, and compared by the source — never by saem's clock, so a source whose clock differs from
/// saem's is read the same. A session that is not one is read whole every pass.
/// </summary>
public interface IChangedRows
{
    /// <summary>
    /// The latest value of <paramref name="column"/> among the rows of <paramref name="table"/> the session may see, as
    /// the source spells it in text; null when it sees no row, or none with a value.
    /// </summary>
    ValueTask<string?> LatestChangeAsync(string table, string column, CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="ISourceSession.ScanAsync"/>, the rows whose <paramref name="column"/> is at or after
    /// <paramref name="since"/> — a value <see cref="LatestChangeAsync"/> gave. At, not after: a row changed at that very
    /// value by a later write is read again rather than missed. A row whose column is empty is never among them.
    /// </summary>
    IAsyncEnumerable<SourceRow> ScanChangedAsync(
        string table,
        string keyColumn,
        IReadOnlyList<string> columns,
        string column,
        string since,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Which source tables are projections of documents kept elsewhere — a form's records, projected by the
/// service that keeps the forms — and whether each is behind its documents. Asked once per table per lookup;
/// the answer is about the table, not about any person's rows.
/// </summary>
public interface IProjectionStates
{
    /// <summary>
    /// How far <paramref name="table"/> of <paramref name="system"/> is behind its documents; null when it is no
    /// projection, its projection is current, or its state could not be learned.
    /// </summary>
    ValueTask<Contracts.SourceProjection?> StateOfAsync(string system, string table, CancellationToken cancellationToken = default);
}

/// <summary>A deployment that knows of no projected table.</summary>
public sealed class NoProjectionStates : IProjectionStates
{
    /// <summary>The one instance.</summary>
    public static NoProjectionStates Instance { get; } = new();

    private NoProjectionStates()
    {
    }

    /// <inheritdoc />
    public ValueTask<Contracts.SourceProjection?> StateOfAsync(string system, string table, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<Contracts.SourceProjection?>(null);
}

/// <summary>A row as the source returned it: its key, and the asked columns' values.</summary>
/// <param name="Key">The row's key, as text.</param>
/// <param name="Values">The asked columns, by column name; <see cref="JsonValueKind.Null"/> for an empty one.</param>
public sealed record SourceRow(string Key, IReadOnlyDictionary<string, JsonElement> Values);

/// <summary>
/// A source refused to compare a column with the value a find gave it: the value is not one the column's type holds —
/// text where the column holds a number, say. The source did not fail and no row was looked at; the value is what to
/// correct. It carries the column and nothing of the value.
/// </summary>
public sealed class UncomparableValueException : Exception
{
    public UncomparableValueException()
    {
    }

    public UncomparableValueException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a find that compared <paramref name="column"/>.</summary>
    public UncomparableValueException(string column)
        : base($"The source cannot compare '{column}' with the value given: it is not a value of the column's type.")
    {
        Column = column;
    }

    /// <summary>The column the find compared.</summary>
    public string? Column { get; }
}
