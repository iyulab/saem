using System.Text.Json;
using Saem.Contracts;
using Saem.Ontology;

namespace Saem.Query;

/// <summary>
/// Runs a lookup: plans it in the ontology's terms, then reads the start entity, follows each
/// relation by the value of its field to the next entity — possibly in another system — and reads
/// the asked fields of the entity the walk ends at, and of those it came through. Every read goes through a session opened as the
/// person the lookup is for. The answer is built from what the reads returned and nothing else;
/// where a read returns nothing, the lookup is refused at that hop. A field whose column is empty because
/// a projection could not put the document's value there is not stated as empty: the answer says it was
/// read and is not stated (<see cref="Answered.Unread"/>). A session that reads a copy of its source (<see cref="ICopiedSource"/>)
/// says up to when the copy is current, and so does every source record and refusal that comes of it. Where the field a
/// relation is followed by is empty, that way of the walk ends and the answer says so, with the record that was read
/// (<see cref="LookupAnswer.Stopped"/>).
/// <para>
/// A step that walks a relation backwards — anywhere in the path — asks the person's materialized partitions which entities
/// lead to the one reached, then reads each of those as the person — keeping only the ones the source
/// shows them and still says lead there. The edges find the candidates; the answer is still only what
/// the person's own reads returned. Each partition read is reported on the answer: whether it led to entities
/// the person's reads did not show (blocked), and whether it was built in full.
/// </para>
/// <para>
/// A step that crosses an identity is taken the same way: the partitions say which entities of the other type their
/// identity holds to be the same thing as the one reached, and each is read as the person. The hop says who held them
/// one — the identity's rule or a person — and nothing of the grounds.
/// </para>
/// <para>
/// A step whose candidates exceed <see cref="MaxCandidatesPerStep"/> is not read at all (<see cref="TooBroadException"/>):
/// each candidate is a read as the person, so the limit bounds what one step costs.
/// </para>
/// </summary>
public sealed class LookupWalker
{
    /// <summary>The default limit on one step's candidates.</summary>
    public const int DefaultMaxCandidatesPerStep = 50;

    private readonly IOntologyCatalog _catalog;
    private readonly TimeProvider _time;
    private readonly IProjectionStates _projections;

    /// <summary>Creates a walker over the ontology <paramref name="catalog"/> holds.</summary>
    /// <param name="catalog">The ontology.</param>
    /// <param name="time">The clock a source record's read time is taken from; omitted, the system's.</param>
    /// <param name="maxCandidatesPerStep">The most candidates one step may read; omitted, <see cref="DefaultMaxCandidatesPerStep"/>.</param>
    /// <param name="projections">
    /// Which tables are projections of documents kept elsewhere, how far behind each is — said on the
    /// sources read from them, and on a refusal at them — and which values each could not put in its columns; omitted, no table is.
    /// </param>
    public LookupWalker(IOntologyCatalog catalog, TimeProvider? time = null, int maxCandidatesPerStep = DefaultMaxCandidatesPerStep, IProjectionStates? projections = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCandidatesPerStep, 1);
        _catalog = catalog;
        _time = time ?? TimeProvider.System;
        _projections = projections ?? NoProjectionStates.Instance;
        MaxCandidatesPerStep = maxCandidatesPerStep;
    }

    /// <summary>The most candidates one step may read before it is refused as too broad.</summary>
    public int MaxCandidatesPerStep { get; }

    /// <summary>Runs <paramref name="call"/> for the person <paramref name="sessions"/> reads as, who reads no materialized partition.</summary>
    /// <exception cref="UnknownTermException">The lookup is not in the ontology's terms; no source was read.</exception>
    /// <exception cref="AmbiguousKeyException">A source returned more than one row for a declared key.</exception>
    public Task<LookupAnswer> RunAsync(LookupCall call, ISourceSessions sessions, CancellationToken cancellationToken = default) =>
        RunAsync(call, sessions, NoMaterializedRelations.Instance, cancellationToken);

    /// <summary>
    /// Runs <paramref name="call"/> for the person <paramref name="sessions"/> reads as, walking a relation
    /// backwards through <paramref name="relations"/> — the partitions of that person's groups.
    /// </summary>
    /// <exception cref="UnknownTermException">The lookup is not in the ontology's terms; no source was read.</exception>
    /// <exception cref="TooBroadException">A step has more candidates than <see cref="MaxCandidatesPerStep"/>; none of them was read.</exception>
    /// <exception cref="AmbiguousKeyException">A source returned more than one row for a declared key.</exception>
    public Task<LookupAnswer> RunAsync(LookupCall call, ISourceSessions sessions, IMaterializedRelations relations, CancellationToken cancellationToken = default) =>
        RunAsync(call, sessions, relations, trace: null, cancellationToken);

    /// <summary>
    /// As <see cref="RunAsync(LookupCall, ISourceSessions, IMaterializedRelations, CancellationToken)"/>, noting in <paramref name="trace"/> each
    /// record the walk asks a source for as it does — so what was reached is known however the walk ends, including by an exception.
    /// </summary>
    /// <exception cref="UnknownTermException">The lookup is not in the ontology's terms; no source was read.</exception>
    /// <exception cref="TooBroadException">A step has more candidates than <see cref="MaxCandidatesPerStep"/>; none of them was read.</exception>
    /// <exception cref="AmbiguousKeyException">A source returned more than one row for a declared key.</exception>
    public async Task<LookupAnswer> RunAsync(LookupCall call, ISourceSessions sessions, IMaterializedRelations relations, ReadTrace? trace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(relations);

        var ontology = await _catalog.GetAsync(cancellationToken).ConfigureAwait(false);
        var plan = ontology.Plan(call);
        var walk = new LookupWalk(ontology, plan, sessions, relations, _projections, _time, MaxCandidatesPerStep, trace, cancellationToken);
        await using var _ = walk.ConfigureAwait(false);
        var answer = await walk.RunAsync(call).ConfigureAwait(false);
        return answer with { CatalogVersion = ontology.Version };
    }
}
