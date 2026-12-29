using System.Runtime.CompilerServices;
using System.Text.Json;
using Saem.Contracts;
using Saem.Ontology;

namespace Saem.Query;

/// <summary>
/// Reads a listing: every record of one entity type the person can see, as the source sends them. The one source the type stands on is
/// read through a session opened as that person, so its rules decide which records come, exactly as for a lookup; nothing is
/// added up and nothing is followed. A listing is whole or it throws — it never ends early without saying so.
/// </summary>
public sealed class RecordsReader
{
    /// <summary>The most records one listing may hold, unless the deployment says otherwise.</summary>
    public const int DefaultMaxRecords = 100_000;

    private readonly IOntologyCatalog _catalog;
    private readonly TimeProvider _time;
    private readonly IProjectionStates _projections;

    /// <summary>Creates a reader over the ontology <paramref name="catalog"/> holds.</summary>
    /// <param name="catalog">The ontology.</param>
    /// <param name="time">The clock the read time is taken from; omitted, the system's.</param>
    /// <param name="maxRecords">The most records one listing may hold.</param>
    /// <param name="projections">Which tables are projections of documents kept elsewhere; omitted, no table is.</param>
    public RecordsReader(IOntologyCatalog catalog, TimeProvider? time = null, int maxRecords = DefaultMaxRecords, IProjectionStates? projections = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecords, 1);
        ArgumentOutOfRangeException.ThrowIfEqual(maxRecords, int.MaxValue);
        _catalog = catalog;
        _time = time ?? TimeProvider.System;
        _projections = projections ?? NoProjectionStates.Instance;
        MaxRecords = maxRecords;
    }

    /// <summary>The most records one listing may hold; a type with more is not listed in part.</summary>
    public int MaxRecords { get; }

    /// <summary>
    /// Reads <paramref name="call"/> for the person <paramref name="sessions"/> reads as: a <see cref="RecordsStart"/>, the records in
    /// the source's key order, and a <see cref="RecordsEnd"/>.
    /// </summary>
    /// <exception cref="UnknownTermException">The type or a field is not declared, or the condition compares a field in a way its kind does not allow; no source was read.</exception>
    /// <exception cref="TooManyRecordsException">The type has more records than <see cref="MaxRecords"/>.</exception>
    /// <exception cref="AmbiguousKeyException">The source returned more than one row for a declared key.</exception>
    /// <exception cref="UncomparableValueException">The value asked for is not one the field's column can hold.</exception>
    public async IAsyncEnumerable<RecordsLine> ReadAsync(RecordsCall call, ISourceSessions sessions, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(sessions);

        var ontology = await _catalog.GetAsync(cancellationToken).ConfigureAwait(false);
        var type = Declared(ontology, call);
        var test = call.Where is { IsMatch: false } condition ? new ConditionTest(condition, type) : null;
        var projection = await _projections.StateOfAsync(type.System, type.Table, cancellationToken).ConfigureAwait(false);
        yield return new RecordsStart(type.Name, type.System, type.Table, _time.GetUtcNow())
        {
            CatalogVersion = ontology.Version,
            VisibleTo = sessions.VisibleTo(type.System),
            Projection = projection.Behind,
        };

        var fields = call.Read.Distinct(StringComparer.Ordinal).Select(f => (Field: f, Column: type.Fields[f])).ToList();
        IReadOnlyList<string> compared = test is null ? [] : [.. Fields(call.Where).Select(f => type.Fields[f]).Distinct(StringComparer.Ordinal)];
        IReadOnlyList<string> columns = [.. fields.Select(f => f.Column).Concat(compared).Concat(type.Record ?? []).Distinct(StringComparer.Ordinal)];
        var session = await sessions.OpenAsync(type.System, cancellationToken).ConfigureAwait(false);
        await using var _ = session.ConfigureAwait(false);

        // A value alone is compared by the source, as a lookup's start is; else the table is passed over once, or the part of it a condition may
        // be met in. What a projection left out looks empty to the source, so its table is not fenced.
        var rows = call.Where is { IsMatch: true } where
            ? (await session.FindAsync(type.Table, type.Key, type.Fields[where.Field!], where.Value!, columns, MaxRecords + 1, cancellationToken).ConfigureAwait(false)).ToAsyncEnumerable()
            : session is INarrowedSource narrowed && type.Record is null && test?.Bounds() is { } within
                ? narrowed.ScanWithinAsync(type.Table, type.Key, columns, within, cancellationToken)
                : session.ScanAsync(type.Table, type.Key, columns, cancellationToken);

        var keys = new HashSet<KeyParts>();
        SkippedFields? skipped = null;
        await foreach (var row in rows.ConfigureAwait(false))
        {
            IReadOnlyList<string> undecided = [];
            if (test is not null)
            {
                if (type.Record is not null && compared.Any(c => LookupWalk.IsEmpty(row.Values[c])))
                {
                    skipped ??= await projection.SkippedFieldsAsync(cancellationToken).ConfigureAwait(false);
                }

                var left = skipped;
                if (test.Meets(f => left is not null && LookupWalk.LeftOut(type, row, type.Fields[f], left) ? null : row.Values[type.Fields[f]], out undecided) is false)
                {
                    continue;
                }
            }

            if (keys.Count == MaxRecords)
            {
                throw new TooManyRecordsException(type.Name, MaxRecords);
            }

            // Two rows of one key are no entity's: listed, they would be counted as two of a thing there is one of.
            if (!keys.Add(type.Normalize(row.Key)))
            {
                throw new AmbiguousKeyException(type.Name, type.Key.ToString());
            }

            var values = new Dictionary<string, JsonElement>(fields.Count, StringComparer.Ordinal);
            List<string>? unread = null;
            foreach (var (field, column) in fields)
            {
                var value = row.Values[column];
                if (type.Record is not null && LookupWalk.IsEmpty(value))
                {
                    skipped ??= await projection.SkippedFieldsAsync(cancellationToken).ConfigureAwait(false);
                    if (LookupWalk.LeftOut(type, row, column, skipped))
                    {
                        (unread ??= []).Add(field);
                        continue;
                    }
                }

                values.Add(field, value);
            }

            yield return new ListedRecord(row.Key, values) { Record = type.Record is null ? null : row.Cited(type.Record), Unread = unread, Undecided = undecided.Count == 0 ? null : undecided };
        }

        yield return new RecordsEnd(keys.Count) { AsOf = session is ICopiedSource copy ? copy.AsOf(type.Table) : null };
    }

    private static IEnumerable<string> Fields(RecordsCondition? condition) => condition?.Every().Select(c => c.Field).OfType<string>() ?? [];

    private static EntityTypeDeclaration Declared(Ontology.Ontology ontology, RecordsCall call)
    {
        if (!ontology.EntityTypes.TryGetValue(call.Type, out var type))
        {
            throw new UnknownTermException([$"'{call.Type}' is not a declared entity type."]);
        }

        var asked = call.Read.Concat(Fields(call.Where));
        var unknown = asked.Where(f => !type.Fields.ContainsKey(f)).Distinct(StringComparer.Ordinal).Select(f => $"'{f}' is not a field of '{type.Name}'.").ToList();
        return unknown.Count == 0 ? type : throw new UnknownTermException(unknown);
    }
}

/// <summary>An entity type has more records than one listing may hold. A part is not given as if it were the whole.</summary>
public sealed class TooManyRecordsException : Exception
{
    /// <summary>Creates the exception for <paramref name="type"/>, of which one listing may hold <paramref name="limit"/>.</summary>
    public TooManyRecordsException(string type, int limit)
        : base($"There are more than {limit} records of '{type}' to list, the most one listing may hold, so it is not whole. Ask for fewer (where), or have the limit raised.")
    {
    }
}
