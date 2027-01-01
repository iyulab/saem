using System.Text.Json;
using Saem.Contracts;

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

    /// <summary>
    /// The group <paramref name="system"/> is declared visible to whole, where it cannot tell people apart and this person, one of
    /// that group, reads it through a login that is not theirs; null where it is read as the person, and where the person is
    /// outside the group and is shown nothing.
    /// </summary>
    string? VisibleTo(string system) => null;

    /// <summary>
    /// Whether <paramref name="system"/> is read only as whoever asks: no account of a group reads it, so no group's partition holds
    /// what it says, and a step back into it is asked of the system itself.
    /// </summary>
    bool OnlyAsPerson(string system) => false;
}

/// <summary>
/// A session to one source system as one person. The source enforces what the person may see: a row
/// they may not see is simply not returned, exactly as a row that does not exist.
/// </summary>
public interface ISourceSession : IAsyncDisposable
{
    /// <summary>
    /// Reads the row of <paramref name="table"/> whose <paramref name="keyColumns"/> hold
    /// <paramref name="key"/> — each column the part of the key in its place — with the named columns. Returns no row when there is
    /// none the person may see.
    /// </summary>
    /// <exception cref="UncomparableValueException">
    /// The source can tell that it refused the read because <paramref name="key"/> is not a value <paramref name="keyColumns"/> hold.
    /// A source that cannot tell fails the read as it fails any other.
    /// </exception>
    ValueTask<IReadOnlyList<SourceRow>> ReadAsync(
        string table,
        KeyParts keyColumns,
        KeyParts key,
        IReadOnlyList<string> columns,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the rows of <paramref name="table"/> whose <paramref name="compared"/> columns hold <paramref name="value"/>
    /// (compared as text, as the key is), each keyed by <paramref name="keyColumns"/> and with the named columns,
    /// in key order — at most <paramref name="limit"/>. The source's rules decide which rows the person sees,
    /// exactly as for <see cref="ReadAsync"/>. How an entity is found by a field it is not keyed by.
    /// </summary>
    /// <exception cref="UncomparableValueException">
    /// The source can tell that it refused the read because <paramref name="value"/> is not a value <paramref name="compared"/> hold.
    /// A source that cannot tell fails the read as it fails any other.
    /// </exception>
    ValueTask<IReadOnlyList<SourceRow>> FindAsync(
        string table,
        KeyParts keyColumns,
        KeyParts compared,
        KeyParts value,
        IReadOnlyList<string> columns,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads every row of <paramref name="table"/> the person may see, with the named columns, ordered by
    /// <paramref name="keyColumns"/> (as the source orders them, so two passes meet the rows in the same order) — a pass over a whole table, as the
    /// materialization of a group's edges makes, rather than one row a walk asked for. Rows arrive as
    /// the source sends them; the source's rules decide which, exactly as for <see cref="ReadAsync"/>.
    /// </summary>
    IAsyncEnumerable<SourceRow> ScanAsync(
        string table,
        KeyParts keyColumns,
        IReadOnlyList<string> columns,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A session whose source can look for words inside a column — how an entity is found by what a person calls it, which is
/// seldom the whole of its name. A source that only compares whole values does not implement it.
/// </summary>
public interface ISearchedSource
{
    /// <summary>
    /// Reads the rows of <paramref name="table"/> whose <paramref name="column"/> has <paramref name="words"/> in it, as they are
    /// written and letter case aside, as <see cref="ISourceSession.FindAsync"/> reads the ones that hold a value. Nothing in
    /// <paramref name="words"/> is a pattern.
    /// </summary>
    ValueTask<IReadOnlyList<SourceRow>> SearchAsync(
        string table,
        KeyParts keyColumns,
        string column,
        string words,
        IReadOnlyList<string> columns,
        int limit,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A session whose source can say that a column holds integers and nothing else. Such a column spells each number one way, so
/// comparing it with a number's plain spelling finds every row that holds the number; a text column may hold <c>0007</c> for 7.
/// </summary>
public interface IIntegerColumns
{
    /// <summary>Whether every value of <paramref name="column"/> is an integer by the column's type; false when the source does not say so.</summary>
    ValueTask<bool> HoldsIntegersAsync(string table, string column, CancellationToken cancellationToken = default);
}

/// <summary>A session whose source says which tables it holds and what their columns are, so that a first draft of the declarations can be made from it.</summary>
public interface ISelfDescribingSource
{
    /// <summary>The tables the source shows this login, by name; null when it does not list them.</summary>
    ValueTask<IReadOnlyList<string>?> ListTablesAsync(CancellationToken cancellationToken = default);

    /// <summary>What the source says of <paramref name="table"/>.</summary>
    ValueTask<DescribedTable> DescribeTableAsync(string table, CancellationToken cancellationToken = default);
}

/// <summary>A table as its source describes it.</summary>
/// <param name="Name">The source's own name for it.</param>
/// <param name="Key">The columns that key its rows, in order; empty when the source declares none.</param>
/// <param name="Columns">Its columns, by name.</param>
public sealed record DescribedTable(string Name, IReadOnlyList<string> Key, IReadOnlyList<DescribedColumn> Columns);

/// <summary>A column as its source describes it.</summary>
/// <param name="Name">The source's own name for it.</param>
/// <param name="Holds">What it holds, as far as a declaration tells values apart.</param>
public sealed record DescribedColumn(string Name, ColumnHolds Holds);

/// <summary>What a column holds, as far as a declaration tells values apart.</summary>
public enum ColumnHolds
{
    /// <summary>A value read and compared as its text: words, one of a list of names, true or false, an id.</summary>
    Text,

    /// <summary>A number, whole or not.</summary>
    Number,

    /// <summary>A date, or a point in time.</summary>
    Date,

    /// <summary>Nothing a field gives: a structure, a list, a picture.</summary>
    Other,
}

/// <summary>A lookup starts from what an entity is called, in a source that cannot look for words. Nothing was read.</summary>
public sealed class UnsearchedSourceException : InvalidOperationException
{
    /// <summary>Creates the exception for <paramref name="type"/>, which stands on <paramref name="system"/>.</summary>
    public UnsearchedSourceException(string type, string system)
        : base($"A '{type}' cannot be started from by what it is called: its source system '{system}' only compares whole values. Start by its key, or by a field's exact value (where). Nothing was read.")
    {
    }
}

/// <summary>
/// A session that can say whether its source applies row-level security to a table — whether what the person may read
/// is narrowed by the source's own rules there. A source with no such rules to speak of does not implement it.
/// </summary>
public interface IRowSecurity
{
    /// <summary>
    /// Whether the source's row-level security is on for <paramref name="table"/>; false when every login that may read the table
    /// reads all of it; null when the source cannot say (the table is not there, or is not one a policy can be set on).
    /// </summary>
    ValueTask<bool?> IsEnabledAsync(string table, CancellationToken cancellationToken = default);
}

/// <summary>
/// A session that reads a copy collected from another system rather than the system itself. A row it returns is what the source
/// held when the copy last caught up with it, and a row it does not return may have come since — so the answer says as of when.
/// </summary>
public interface ICopiedSource
{
    /// <summary>
    /// The time up to which the copy of <paramref name="table"/> had caught up with its source, as of what this session has read of
    /// it — the oldest, where reads were given different ones; null when the session has read nothing of it.
    /// </summary>
    DateTimeOffset? AsOf(string table);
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
        KeyParts keyColumns,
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
    /// What is known of <paramref name="table"/> of <paramref name="system"/> as a projection: how far it is behind its
    /// documents, and which values it could not put in their columns. <see cref="TableProjection.None"/> when it is no
    /// projection, or nothing could be learned.
    /// </summary>
    ValueTask<TableProjection> StateOfAsync(string system, string table, CancellationToken cancellationToken = default);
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
    public ValueTask<TableProjection> StateOfAsync(string system, string table, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(TableProjection.None);
}

/// <summary>
/// What is known of one table as a projection of documents: how far behind them it is, and the values it could not put
/// in their columns. The second is asked for only by a lookup that read an empty column (<see cref="SkippedFieldsAsync"/>),
/// and at most once: it names documents by id, whoever's they are, so it is matched against the records a person read and
/// never passed on.
/// </summary>
public sealed class TableProjection
{
    private readonly Func<CancellationToken, ValueTask<SkippedFields>>? _ask;
    private SkippedFields? _skipped;

    /// <summary>A table that is no projection, or of which nothing could be learned.</summary>
    public static TableProjection None { get; } = new(null, SkippedFields.None);

    /// <summary>A projection whose skipped values are already known.</summary>
    /// <param name="behind">How far the table is behind its documents; null when it is current and complete.</param>
    /// <param name="skipped">The values it could not put in their columns.</param>
    public TableProjection(SourceProjection? behind, SkippedFields skipped)
    {
        ArgumentNullException.ThrowIfNull(skipped);
        Behind = behind;
        _skipped = skipped;
    }

    /// <summary>A projection whose skipped values are asked for when a lookup needs them.</summary>
    /// <param name="behind">How far the table is behind its documents.</param>
    /// <param name="ask">Asks which values the projection could not put in their columns; one that cannot be answered gives none.</param>
    public TableProjection(SourceProjection? behind, Func<CancellationToken, ValueTask<SkippedFields>> ask)
    {
        ArgumentNullException.ThrowIfNull(ask);
        Behind = behind;
        _ask = ask;
    }

    /// <summary>How far the table is behind its documents; null when it is no projection, or current and complete.</summary>
    public SourceProjection? Behind { get; }

    /// <summary>The values the projection could not put in their columns — asked for the first time this is called, and kept.</summary>
    public async ValueTask<SkippedFields> SkippedFieldsAsync(CancellationToken cancellationToken = default) =>
        _skipped ??= await _ask!(cancellationToken).ConfigureAwait(false);
}

/// <summary>
/// The values a projection could not put in their columns: each a document and the column left empty for it. A document
/// is named by its id, compared as the id it spells — however either side writes a UUID.
/// </summary>
public sealed class SkippedFields
{
    private readonly HashSet<(string Document, string Column)> _skipped;

    /// <summary>No value skipped, or none known.</summary>
    public static SkippedFields None { get; } = new([]);

    /// <summary>Creates the set from each skipped value's document id and column.</summary>
    public SkippedFields(IEnumerable<(string Document, string Column)> skipped)
    {
        ArgumentNullException.ThrowIfNull(skipped);
        _skipped = [.. skipped.Select(s => (Spelled(s.Document), s.Column))];
    }

    /// <summary>How many values were skipped.</summary>
    public int Count => _skipped.Count;

    /// <summary>Whether the projection left <paramref name="column"/> empty for <paramref name="document"/> though the document holds a value.</summary>
    public bool Holds(string document, string column)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(column);
        return _skipped.Count > 0 && _skipped.Contains((Spelled(document), column));
    }

    private static string Spelled(string document) => Guid.TryParse(document, out var id) ? id.ToString("D") : document;
}

/// <summary>A row as the source returned it: its key, and the asked columns' values.</summary>
/// <param name="Key">The row's key: each key column's value as text.</param>
/// <param name="Values">The asked columns, by column name; <see cref="JsonValueKind.Null"/> for an empty one.</param>
public sealed record SourceRow(KeyParts Key, IReadOnlyDictionary<string, JsonElement> Values)
{
    /// <summary>What <paramref name="column"/> holds, as text; null when it holds nothing.</summary>
    public string? Text(string column)
    {
        var value = Values[column];
        return value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => value.GetString(),
            _ => value.GetRawText(),
        };
    }

    /// <summary>What <paramref name="columns"/> hold together — the key of the entity they name; null when any of them holds nothing.</summary>
    public KeyParts? Held(KeyParts columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var held = columns.Select(Text).ToList();
        return held.Contains(null) ? null : new KeyParts(held!);
    }

    /// <summary>The source record this row is: what its <paramref name="record"/> columns hold or, where none are declared, its key — several joined with <c>/</c>.</summary>
    public string Cited(IReadOnlyList<string>? record) => string.Join('/', record is null ? Key : record.Select(column => Text(column) ?? ""));
}

/// <summary>
/// A source refused to compare a column with the value a find or a read by key gave it: the value is not one the column's
/// type holds — text where the column holds a number, say. The source did not fail and no row was looked at; the value is
/// what to correct. It carries the column and nothing of the value.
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

    /// <summary>
    /// Creates the exception for the read of the entity a lookup starts from by its key: <paramref name="column"/> is that
    /// type's key column — one of them, or all where the source does not say which — and the key is the one the caller wrote.
    /// </summary>
    public UncomparableValueException(string column, bool startKey)
        : this(column)
    {
        StartKey = startKey;
    }

    /// <summary>The column the find or the read compared.</summary>
    public string? Column { get; }

    /// <summary>
    /// Whether what could not be compared is the key a lookup starts from — the caller's own, where a key the walk took
    /// from a row is the data's.
    /// </summary>
    public bool StartKey { get; }
}
