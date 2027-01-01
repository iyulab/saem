using System.Globalization;
using System.Text.Json;
using Saem.Contracts;
using Saem.Ontology;

namespace Saem.Query;

/// <summary>
/// One lookup being walked (<see cref="LookupWalker"/>): the sessions it has opened as the person, what it has learned of the
/// tables it read, and what the partitions it asked and the ways that ended have to say on the answer. Made per lookup; its
/// sessions close with it.
/// </summary>
internal sealed class LookupWalk(
    Ontology.Ontology ontology,
    LookupPlan plan,
    ISourceSessions sessions,
    IMaterializedRelations relations,
    IProjectionStates projections,
    TimeProvider time,
    int maxCandidatesPerStep,
    ReadTrace? trace,
    CancellationToken cancellationToken) : IAsyncDisposable
{
    private readonly Dictionary<string, ISourceSession> _open = new(StringComparer.Ordinal);
    private readonly Dictionary<(string System, string Table), TableProjection> _states = [];
    private readonly Dictionary<string, PartitionRead> _reports = new(StringComparer.Ordinal);
    private readonly List<StoppedWalk> _stopped = [];
    private readonly Dictionary<(string Through, string Field, KeyParts Key), SourceRow?> _unitRecords = [];

    /// <summary>Walks from <paramref name="call"/>'s start to the end of its path.</summary>
    public async Task<LookupAnswer> RunAsync(LookupCall call)
    {
        var at = plan.Start;
        if (call.Start.Key is { } named)
        {
            return await StepsAsync(at, at.Normalize(named)).ConfigureAwait(false);
        }

        // Named by a field's value or by what it is called: one visible match is walked from; several are offered to choose from.
        var shown = (at.Called ?? []).Concat(plan.Read[0]).Distinct(StringComparer.Ordinal).ToList();
        var fetched = WithUnits(at, shown);
        var found = call.Start.Where is { } where
            ? await FindAsync(0, at, where.Field, where.Value, fetched, maxCandidatesPerStep + 1).ConfigureAwait(false)
            : await SearchAsync(at, call.Start.Called!, fetched).ConfigureAwait(false);
        if (found.Count == 0)
        {
            return Refuse(0, null, at, await StateAsync(at).ConfigureAwait(false), call.Start.Called is null ? null : at.Called);
        }

        if (found.Count > maxCandidatesPerStep)
        {
            throw call.Start.Where is { } broad ? TooBroadException.AtStart(at.Name, broad.Field, maxCandidatesPerStep) : TooBroadException.ByName(at.Name, maxCandidatesPerStep);
        }

        foreach (var row in found)
        {
            trace?.Add(at.Name, at.Normalize(row.Key).Text, ReadStatus.Read);
        }

        if (found.Count > 1)
        {
            return new Candidates(await OfferedAsync(at, found, shown).ConfigureAwait(false));
        }

        var startedAt = call.Start.Called is null ? null : (await OfferedAsync(at, found, at.Called!).ConfigureAwait(false))[0];
        return await StepsAsync(at, at.Normalize(found[0].Key)).ConfigureAwait(false) with { StartedAt = startedAt };
    }

    /// <summary>The entities <paramref name="rows"/> are, each with what its record holds in the fields that tell it from the others.</summary>
    private async Task<IReadOnlyList<Candidate>> OfferedAsync(EntityTypeDeclaration type, IReadOnlyList<SourceRow> rows, IReadOnlyList<string> fields)
    {
        var projection = await StateAsync(type).ConfigureAwait(false);
        var skipped = rows.Any(row => fields.Any(f => IsEmpty(row.Values[type.Fields[f]]))) ? await SkippedAsync(type).ConfigureAwait(false) : SkippedFields.None;
        var offered = new List<Candidate>();
        foreach (var row in rows)
        {
            var source = Read(type, row) with { Projection = projection };
            var told = new List<CandidateField>();
            foreach (var field in fields)
            {
                var value = row.Values[type.Fields[field]];
                told.Add(new CandidateField(field, value)
                {
                    FieldLabel = LabelOf(type, field),
                    FieldKind = KindOf(type, field),
                    Meaning = MeaningOf(type, field, value),
                    Unit = await UnitAsync(0, type, row, field, source).ConfigureAwait(false),
                    Unread = LeftOut(type, row, type.Fields[field], skipped) ? UnreadReason.SkippedAtProjection : null,
                });
            }

            offered.Add(new Candidate(new EntityKey(type.Name, row.Key), source) { Fields = told.Count == 0 ? null : told });
        }

        return offered;
    }

    public async ValueTask DisposeAsync()
    {
        // Clean-up after the answer is known (or the walk has failed for its own reason): a session that cannot be closed — its
        // connection already gone — has nothing left to report, must not replace the answer or the walk's own error, and must not
        // keep the sessions after it from being closed.
        foreach (var session in _open.Values)
        {
#pragma warning disable CA1031 // A failed close is not the lookup's result.
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
#pragma warning restore CA1031
        }
    }

    /// <summary>One way a walk has come so far: the entity it stands on, the hops that reached it, and its row when already read.</summary>
    private sealed record Branch(KeyParts Key, IReadOnlyList<Hop> Hops, SourceRow? Row)
    {
        /// <summary>The rows it came through that hold a field the lookup reads, each with how many steps led to it.</summary>
        public IReadOnlyList<(int Hop, SourceRow Row)> Through { get; init; } = [];
    }

    /// <summary><paramref name="through"/> and the row the way stands on after <paramref name="hop"/> steps, when the lookup reads a field there.</summary>
    private IReadOnlyList<(int Hop, SourceRow Row)> Kept(IReadOnlyList<(int Hop, SourceRow Row)> through, int hop, SourceRow row) =>
        plan.Read[hop].Count == 0 ? through : [.. through, (hop, row)];

    /// <summary>
    /// Before a step that asks others who names an entity — backwards, or across an identity — the entity's own row is not needed; it is
    /// read, as the person, when the lookup reads a field of it. A way whose entity the person is not shown ends there.
    /// </summary>
    private async Task<IReadOnlyList<Branch>> PassedAsync(int hop, EntityTypeDeclaration at, IReadOnlyList<Branch> frontier)
    {
        if (plan.Read[hop].Count == 0)
        {
            return frontier;
        }

        var passed = new List<Branch>();
        foreach (var branch in frontier)
        {
            if ((branch.Row ?? await ReadAsync(hop, at, branch.Key, Needed(hop), startKey: branch.Hops.Count == 0).ConfigureAwait(false)) is { } row)
            {
                passed.Add(branch with { Row = row, Through = Kept(branch.Through, hop, row) });
            }
        }

        return passed;
    }

    /// <summary>
    /// Walks the plan's steps from <paramref name="key"/>. At every step all branches stand on the same type, so a
    /// step is taken for all of them at once: forwards, each branch reads its row and follows the field to one next
    /// entity; backwards, each branch asks the partitions which entities lead to it and reads each of those as the
    /// person — a branch becomes as many as survive. Where no branch survives, the walk is refused at that hop.
    /// </summary>
    private async Task<LookupAnswer> StepsAsync(
        EntityTypeDeclaration at,
        KeyParts key)
    {
        LookupAnswer With(LookupAnswer answer) => answer with
        {
            Partitions = _reports.Count > 0 ? [.. _reports.Values.OrderBy(r => r.Name, StringComparer.Ordinal)] : null,
            Stopped = _stopped.Count > 0 ? _stopped : null,
        };

        IReadOnlyList<Branch> frontier = [new Branch(key, [], null)];
        for (var hop = 0; ; hop++)
        {
            var step = hop < plan.Steps.Count ? plan.Steps[hop] : null;
            if (step is { Backwards: true } or { Identity: not null })
            {
                frontier = await PassedAsync(hop, at, frontier).ConfigureAwait(false);
                if (frontier.Count == 0)
                {
                    return With(Refuse(hop, hop == 0 ? null : plan.Steps[hop - 1].Name, at, await StateAsync(at).ConfigureAwait(false)));
                }
            }

            if (step is { Backwards: true } && (relations.Partitions.Count == 0 || sessions.OnlyAsPerson(ontology.EntityTypes[step.Reaches].System)) && await FindsEveryRowAsync(step.Relation!, at, hop + 1).ConfigureAwait(false))
            {
                var from = ontology.EntityTypes[step.Reaches];
                frontier = await LeadingHereAsync(step, at, from, frontier, hop + 1, Needed(hop + 1)).ConfigureAwait(false);
                if (frontier.Count == 0)
                {
                    return With(Refuse(hop + 1, step.Name, from, await StateAsync(from).ConfigureAwait(false)));
                }

                at = from;
                continue;
            }

            if (step is { Backwards: true } or { Identity: not null })
            {
                var reached = ontology.EntityTypes[step.Reaches];
                var (walked, ledNowhere) = await ThroughPartitionsAsync(step, at, reached, frontier, hop + 1, Needed(hop + 1)).ConfigureAwait(false);
                if (walked is null)
                {
                    return With(new Refused(new Refusal(RefusalReason.NoMaterializedPartition, hop + 1, step.Name, reached.System)));
                }

                if (ledNowhere)
                {
                    // No partition held an edge for this step: the copies were asked, no source was, so it is not the
                    // source's silence — and a copy that was never refreshed looks exactly like one with nothing to say.
                    return With(new Refused(new Refusal(RefusalReason.NoMaterializedEdge, hop + 1, step.Name, reached.System)));
                }

                if (walked.Count == 0)
                {
                    // The group knew of something the reads did not show (blocked): not said to be absent, whoever sees the system whole.
                    return With(Refuse(hop + 1, step.Name, reached, _reports.Count > 0 ? await StateAsync(reached).ConfigureAwait(false) : null, led: true));
                }

                frontier = walked;
                at = reached;
                continue;
            }

            // Forwards, or the end: each branch's row, with the fields this step needs.
            var fields = Needed(hop);
            var survivors = new List<(Branch Branch, SourceRow Row)>();
            foreach (var branch in frontier)
            {
                if ((branch.Row ?? await ReadAsync(hop, at, branch.Key, fields, startKey: branch.Hops.Count == 0).ConfigureAwait(false)) is { } row)
                {
                    survivors.Add((branch, row));
                }
            }

            if (survivors.Count == 0)
            {
                return With(Refuse(hop, hop == 0 ? null : plan.Steps[hop - 1].Name, at, await StateAsync(at).ConfigureAwait(false)));
            }

            if (step is null)
            {
                // Each way from its start: what is read of the entities it came through, then of the one it ends at.
                var claims = new List<Claim>();
                var unread = new List<UnreadField>();
                foreach (var (branch, row) in survivors)
                {
                    foreach (var (stood, passed) in Kept(branch.Through, hop, row))
                    {
                        await AnswerAsync(stood, passed, [.. branch.Hops.Take(stood)], claims, unread).ConfigureAwait(false);
                    }
                }

                return With(new Answered(OneClaimPerFact(claims), OneEntryPerField(unread)));
            }

            var to = ontology.EntityTypes[step.Reaches];
            var followedBy = step.Relation!.Via;
            var followedColumns = at.ColumnsOf(followedBy);
            var leftOut = survivors.Any(s => s.Row.Held(followedColumns) is null) ? await SkippedAsync(at).ConfigureAwait(false) : SkippedFields.None;
            var next = new List<Branch>();
            foreach (var (branch, row) in survivors)
            {
                // A field that holds nothing names no next entity, and the person read it holding nothing: that is said, apart from a
                // next entity a source did not show — which is asked for below, and which the answer cannot tell apart from none.
                // Of several fields that name it together one that holds nothing is enough, and the first is the one said.
                if (row.Held(followedColumns) is not { } via)
                {
                    var empty = followedBy.First(field => IsEmpty(row.Values[at.Fields[field]]));
                    var end = new StoppedWalk(hop + 1, step.Name, new EntityKey(at.Name, row.Key), empty, Read(at, row))
                    {
                        FieldLabel = LabelOf(at, empty),
                        Unread = LeftOut(at, row, at.Fields[empty], leftOut) ? UnreadReason.SkippedAtProjection : null,
                    };
                    if (!_stopped.Any(s => (s.AtHop, s.Entity) == (end.AtHop, end.Entity)))
                    {
                        _stopped.Add(end);
                    }
                }
                else
                {
                    // The field holds the next entity's key as the next type spells keys.
                    var nextKey = to.Normalize(via);
                    var followed = new Hop(step.Name, new EntityKey(at.Name, row.Key), new EntityKey(to.Name, nextKey)) { Source = Read(at, row) };
                    next.Add(new Branch(nextKey, [.. branch.Hops, followed], null) { Through = Kept(branch.Through, hop, row) });
                }
            }

            if (next.Count == 0)
            {
                return With(new Refused(new Refusal(RefusalReason.NothingToFollow, hop + 1, step.Name, at.System)));
            }

            frontier = next;
            at = to;
        }
    }

    /// <summary>The fields a branch's row must hold at <paramref name="hop"/>: the ones asked there, and the relation's field before a forward step.</summary>
    private IReadOnlyList<string> Needed(int hop)
    {
        var asked = WithUnits(StoodOn(hop), plan.Read[hop]);
        return hop < plan.Steps.Count && plan.Steps[hop] is { Relation: { } relation, Backwards: false } ? [.. asked.Concat(relation.Via).Distinct(StringComparer.Ordinal)] : asked;
    }

    /// <summary>The type the walk stands on after <paramref name="hop"/> steps.</summary>
    private EntityTypeDeclaration StoodOn(int hop) => hop == 0 ? plan.Start : ontology.EntityTypes[plan.Steps[hop - 1].Reaches];

    /// <summary>
    /// Whether comparing the relation's field with a key of <paramref name="to"/> finds every row that names it. A number key may be
    /// spelled several ways and a source compares text as written, so a row that spells it otherwise would be missed in silence —
    /// unless the source says the field's column holds integers, which are spelled one way. Of a key of several columns this is so
    /// for each whose kind is a number.
    /// </summary>
    private async Task<bool> FindsEveryRowAsync(RelationDeclaration relation, EntityTypeDeclaration to, int atHop)
    {
        var from = ontology.EntityTypes[relation.From];
        var numbers = relation.Via.Where((_, part) => to.KindOfKey(part) == KeyKind.Number).Select(field => from.Fields[field]).ToList();
        if (numbers.Count == 0)
        {
            return true;
        }

        trace?.Wait(from.System, atHop);
        var typed = await SessionAsync(from.System).ConfigureAwait(false) as IIntegerColumns;
        var holds = typed is not null;
        foreach (var column in numbers)
        {
            holds = holds && await typed!.HoldsIntegersAsync(from.Table, column, cancellationToken).ConfigureAwait(false);
        }

        trace?.Came();
        return holds;
    }

    /// <summary>
    /// A step walked backwards for a person no partition was built for, or into a system no partition holds: the source of <paramref name="from"/> is asked, as the person,
    /// for the rows whose field names each branch's entity — the read a start named by that field's value makes. What it shows is
    /// what the person may see, now, and no group knows of more.
    /// </summary>
    private async Task<IReadOnlyList<Branch>> LeadingHereAsync(
        LookupStep step, EntityTypeDeclaration leaves, EntityTypeDeclaration from, IReadOnlyList<Branch> frontier, int atHop, IReadOnlyList<string> needed)
    {
        var next = new List<Branch>();
        var order = step.Relation!.Order;
        var columns = order is null ? needed : [.. needed.Append(order).Distinct(StringComparer.Ordinal)];
        foreach (var branch in frontier)
        {
            var rows = await FindAsync(atHop, from, step.Relation.Via, branch.Key, columns, maxCandidatesPerStep - next.Count + 1).ConfigureAwait(false);
            if (next.Count + rows.Count > maxCandidatesPerStep)
            {
                throw new TooBroadException(atHop, step.Name, maxCandidatesPerStep);
            }

            foreach (var row in InOrder(rows, row => row, order is null ? null : from.Fields[order]))
            {
                var key = from.Normalize(row.Key);
                trace?.Add(from.Name, key.Text, ReadStatus.Read);
                next.Add(new Branch(key, [.. branch.Hops, new Hop(step.Name, new EntityKey(leaves.Name, branch.Key), new EntityKey(from.Name, row.Key)) { Source = Read(from, row) }], row) { Through = branch.Through });
            }
        }

        return next;
    }

    /// <summary>
    /// A step taken through the partitions, for every branch. Walked backwards: in each partition, the entities whose
    /// relation leads to the branch's entity, each read as the person with the relation's field and what the next step
    /// needs — kept when the source shows the row and the field still names that entity. Across an identity: the entities
    /// of the other type the partition holds to be the same thing, each read as the person with what the next step needs —
    /// kept when the source shows the row, and only from an entity the person sees (which is read first when no row stands
    /// for it yet). An edge or a member built before the source changed, or one naming a row this person may not see,
    /// adds nothing; its partition is then reported blocked, which says that much and no more. Branches are null when the
    /// person is in no partition; <c>LedNowhere</c> says that every partition was asked and none held an edge for the step
    /// — a copy that was never refreshed and one with nothing to say look alike, and neither is the source's silence.
    /// </summary>
    private async Task<(IReadOnlyList<Branch>? Branches, bool LedNowhere)> ThroughPartitionsAsync(
        LookupStep step,
        EntityTypeDeclaration leaves,
        EntityTypeDeclaration from,
        IReadOnlyList<Branch> frontier,
        int atHop,
        IReadOnlyList<string> needed)
    {
        if (relations.Partitions.Count == 0)
        {
            return (null, false);
        }

        // Across an identity the entity crossed from is read as the person too: an identity is the group's own
        // knowledge, in no row, so nothing but this read says the person may see what it is crossed from. It comes
        // before the candidates are counted, so what a person does not see is neither answered nor reported too broad.
        // A branch that already stands on a row read as the person (any step after the first) is not read again.
        if (step.Identity is not null)
        {
            var seen = new List<Branch>();
            foreach (var branch in frontier)
            {
                if (branch.Row is not null || await ReadAsync(atHop - 1, leaves, branch.Key, [], startKey: branch.Hops.Count == 0).ConfigureAwait(false) is not null)
                {
                    seen.Add(branch);
                }
            }

            frontier = seen;
            if (frontier.Count == 0)
            {
                return ([], false);
            }
        }

        // Every candidate of the step is counted before any is read: a step too broad anywhere reads none.
        var leading = new List<(string Partition, Branch Branch, PartitionEdges Edges)>();
        var candidates = 0;
        foreach (var partition in relations.Partitions)
        {
            foreach (var branch in frontier)
            {
                var limit = maxCandidatesPerStep - candidates;
                var edges = step.Identity is { } identity
                    ? await relations.SameAsAsync(partition, identity, leaves.Name, branch.Key.Text, limit, cancellationToken).ConfigureAwait(false)
                    : await relations.LeadingToAsync(partition, step.Relation!, branch.Key.Text, limit, cancellationToken).ConfigureAwait(false);
                candidates += edges.Keys.Count;
                if (candidates > maxCandidatesPerStep)
                {
                    throw new TooBroadException(atHop, step.Name, maxCandidatesPerStep);
                }

                leading.Add((partition, branch, edges));
            }
        }

        if (leading.All(l => l.Edges.Keys.Count == 0 && !l.Edges.Incomplete))
        {
            // Said with the groups that were asked and as of when (no time: never refreshed) — the state of a copy is known, so it is told.
            foreach (var partition in leading.Select(l => l.Partition).Distinct(StringComparer.Ordinal))
            {
                _reports.TryAdd(partition, new PartitionRead(partition, await relations.AsOfAsync(partition, cancellationToken).ConfigureAwait(false), Blocked: false, Incomplete: false));
            }

            return ([], true);
        }

        var next = new List<(Branch Leaves, Branch Reached)>();
        var order = step.Relation?.Order;
        var columns = step.Relation is { } walked ? [.. needed.Concat(walked.Via).Concat(order is null ? [] : [order]).Distinct(StringComparer.Ordinal)] : needed;
        foreach (var (partition, branch, edges) in leading)
        {
            if (edges.Keys.Count == 0 && !edges.Incomplete)
            {
                // Led nowhere and holds everything it was given: nothing to say of it.
                continue;
            }

            // Asked only of a partition that has something to report, once.
            var report = _reports.TryGetValue(partition, out var known)
                ? known
                : new PartitionRead(partition, await relations.AsOfAsync(partition, cancellationToken).ConfigureAwait(false), Blocked: false, Incomplete: false);
            var blocked = false;
            foreach (var held in edges.Keys)
            {
                // A key the type is no longer named by — built before its declaration changed — names nothing to read.
                var row = KeyParts.Read(held, from.Key.Count) is { } key ? await ReadAsync(atHop, from, key, columns).ConfigureAwait(false) : null;
                // Walked backwards, the field still names the branch's entity — as that entity's type spells keys.
                if (row is null || step.Relation is { } relation
                    && (row.Held(from.ColumnsOf(relation.Via)) is not { } leadsTo || leaves.Normalize(leadsTo) != branch.Key))
                {
                    blocked = true;
                    continue;
                }

                var back = new Hop(step.Name, new EntityKey(leaves.Name, branch.Key), new EntityKey(from.Name, row.Key))
                {
                    Partition = partition,
                    PartitionAsOf = report.AsOf,
                    Identity = step.Identity?.Decision,
                    Source = Read(from, row),
                };
                next.Add((branch, new Branch(from.Normalize(row.Key), [.. branch.Hops, back], row) { Through = branch.Through }));
            }

            _reports[partition] = report with { Blocked = report.Blocked || blocked, Incomplete = report.Incomplete || edges.Incomplete };
        }

        // Parts in order are the parts of one whole in order, whichever partition led to each.
        return order is null
            ? ([.. next.Select(n => n.Reached)], false)
            : ([.. frontier.SelectMany(whole => InOrder(next.Where(n => ReferenceEquals(n.Leaves, whole)), n => n.Reached.Row!, from.Fields[order])).Select(n => n.Reached)], false);
    }

    /// <summary>
    /// <paramref name="parts"/> by what each one's row holds in <paramref name="column"/>: as numbers when every one is a number —
    /// a source may keep them as text, where 10 stands before 9 — else as text; one that holds nothing comes last. As given when no
    /// column orders them.
    /// </summary>
    private static IEnumerable<T> InOrder<T>(IEnumerable<T> parts, Func<T, SourceRow> rowOf, string? column)
    {
        if (column is null)
        {
            return parts;
        }

        var held = parts.Select(part => (Part: part, Row: rowOf(part), Value: rowOf(part).Text(column))).ToList();
        static decimal? Number(string? value) => decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;
        var numbers = held.TrueForAll(h => h.Value is null || Number(h.Value) is not null);
        return held
            .OrderBy(h => h.Value is null)
            .ThenBy(h => numbers ? Number(h.Value) ?? 0 : 0)
            .ThenBy(h => numbers ? null : h.Value, StringComparer.Ordinal)
            .ThenBy(h => h.Row.Key.Text, StringComparer.Ordinal)
            .Select(h => h.Part);
    }

    /// <summary>The rows of <paramref name="type"/> whose fields hold the value, with the record columns and <paramref name="fields"/> — at most <paramref name="limit"/>.</summary>
    private Task<IReadOnlyList<SourceRow>> FindAsync(int atHop, EntityTypeDeclaration type, KeyParts compared, KeyParts value, IReadOnlyList<string> fields, int limit) =>
        EntitiesAsync(atHop, type, session => session.FindAsync(type.Table, type.Key, type.ColumnsOf(compared), value, Columns(type, fields), limit, cancellationToken));

    /// <summary>
    /// The rows of <paramref name="type"/> that have the words in a field it is called by, each once whichever of them it is —
    /// more than the limit of candidates when there are.
    /// </summary>
    private async Task<IReadOnlyList<SourceRow>> SearchAsync(EntityTypeDeclaration type, string words, IReadOnlyList<string> fields)
    {
        var found = new Dictionary<KeyParts, SourceRow>();
        foreach (var field in type.Called!)
        {
            var rows = await EntitiesAsync(0, type, session => session is ISearchedSource searched
                ? searched.SearchAsync(type.Table, type.Key, type.Fields[field], words, Columns(type, fields), maxCandidatesPerStep + 1, cancellationToken)
                : throw new UnsearchedSourceException(type.Name, type.System)).ConfigureAwait(false);
            foreach (var row in rows)
            {
                found.TryAdd(type.Normalize(row.Key), row);
            }

            if (found.Count > maxCandidatesPerStep)
            {
                break;
            }
        }

        return [.. found.OrderBy(f => f.Key.Text, StringComparer.Ordinal).Select(f => f.Value)];
    }

    /// <summary>Rows read as entities of <paramref name="type"/>: rows that share a key are none — by key, each would be read as the other.</summary>
    private async Task<IReadOnlyList<SourceRow>> EntitiesAsync(int atHop, EntityTypeDeclaration type, Func<ISourceSession, ValueTask<IReadOnlyList<SourceRow>>> read)
    {
        trace?.Wait(type.System, atHop);
        var rows = await read(await SessionAsync(type.System).ConfigureAwait(false)).ConfigureAwait(false);
        trace?.Came();
        return rows.Select(row => type.Normalize(row.Key)).Distinct().Count() == rows.Count
            ? rows
            : throw new AmbiguousKeyException(type.Name, type.Key.ToString());
    }

    /// <summary>The columns of <paramref name="fields"/> and, beside them, the record's: the answer cites the record a row is.</summary>
    private static List<string> Columns(EntityTypeDeclaration type, IReadOnlyList<string> fields) =>
        [.. fields.Select(f => type.Fields[f]).Concat(type.Record ?? []).Distinct(StringComparer.Ordinal)];

    private async Task<ISourceSession> SessionAsync(string system)
    {
        if (!_open.TryGetValue(system, out var session))
        {
            session = await sessions.OpenAsync(system, cancellationToken).ConfigureAwait(false);
            _open.Add(system, session);
        }

        return session;
    }

    private async Task<SourceRow?> ReadAsync(
        int atHop,
        EntityTypeDeclaration type,
        KeyParts key,
        IReadOnlyList<string> fields,
        bool startKey = false)
    {
        trace?.Wait(type.System, atHop);
        var session = await SessionAsync(type.System).ConfigureAwait(false);

        var columns = Columns(type, fields);
        IReadOnlyList<SourceRow> rows;
        trace?.Ask(type.Name, key.Text);
        try
        {
            rows = await session.ReadAsync(type.Table, type.Key, key, columns, cancellationToken).ConfigureAwait(false);
        }
        catch (UncomparableValueException e) when (startKey && (e.Column == type.Key.Text || type.Key.Contains(e.Column)))
        {
            // The entity the walk starts from, asked for by a key its key column cannot hold: no record was asked for — there
            // is no record such a key could name — so the trace gets none, and the caller is told which member to correct.
            trace?.Withdraw();
            throw new UncomparableValueException(e.Column!, startKey: true);
        }
        catch
        {
            // A read that did not come back — the source failed, or the lookup was stopped while it was out — is still a record asked for.
            trace?.Add(type.Name, key.Text, ReadStatus.Failed);
            throw;
        }

        trace?.Came();
        switch (rows.Count)
        {
            case 0:
                trace?.Add(type.Name, key.Text, ReadStatus.NotVisible);
                return null;
            case 1:
                trace?.Add(type.Name, key.Text, ReadStatus.Read);
                return rows[0];
            default:
                // No row is named as read: which of them the key names, nothing says.
                trace?.Add(type.Name, key.Text, ReadStatus.Failed);
                throw new AmbiguousKeyException(type.Name, type.Key.ToString());
        }
    }

    /// <summary>What is known of <paramref name="type"/>'s table as a projection — asked once per table per lookup.</summary>
    private async ValueTask<TableProjection> ProjectionAsync(EntityTypeDeclaration type)
    {
        if (!_states.TryGetValue((type.System, type.Table), out var state))
        {
            state = await projections.StateOfAsync(type.System, type.Table, cancellationToken).ConfigureAwait(false);
            _states.Add((type.System, type.Table), state);
        }

        return state;
    }

    /// <summary>How far <paramref name="type"/>'s table is behind its documents.</summary>
    private async ValueTask<SourceProjection?> StateAsync(EntityTypeDeclaration type) =>
        (await ProjectionAsync(type).ConfigureAwait(false)).Behind;

    /// <summary>
    /// What one row says of the asked fields: a claim for each — except a field whose column is empty because the projection could
    /// not put the document's value there (the row cites that document, and the projection lists the column as left out for it),
    /// which is no fact about the field and is said as read and not stated.
    /// </summary>
    private async Task AnswerAsync(
        int atHop, SourceRow row, IReadOnlyList<Hop> hops, List<Claim> claims, List<UnreadField> unread)
    {
        var type = StoodOn(atHop);
        var entity = new EntityKey(type.Name, row.Key);
        var source = Read(type, row) with { Projection = await StateAsync(type).ConfigureAwait(false) };
        var skipped = plan.Read[atHop].Any(field => IsEmpty(row.Values[type.Fields[field]])) ? await SkippedAsync(type).ConfigureAwait(false) : SkippedFields.None;
        foreach (var field in plan.Read[atHop])
        {
            var column = type.Fields[field];
            var value = row.Values[column];
            if (LeftOut(type, row, column, skipped))
            {
                unread.Add(new UnreadField(entity, field, UnreadReason.SkippedAtProjection, [source]) { FieldLabel = LabelOf(type, field) });
                continue;
            }

            claims.Add(new Claim(entity, field, value, [source], [[.. hops]])
            {
                FieldLabel = LabelOf(type, field),
                FieldKind = KindOf(type, field),
                Meaning = MeaningOf(type, field, value),
                Unit = await UnitAsync(atHop, type, row, field, source).ConfigureAwait(false),
            });
        }
    }

    /// <summary><paramref name="fields"/> and the fields of the same row their units are read by: the one that says the unit, or the one that leads to who does.</summary>
    private IReadOnlyList<string> WithUnits(EntityTypeDeclaration type, IReadOnlyList<string> fields) =>
        type.Units is not { } units
            ? fields
            : [.. fields.Concat(fields.Select(units.GetValueOrDefault).SelectMany(unit => unit?.Through is { } through ? ontology.Relations[through].Via : unit?.Field is { } said ? [said] : (IEnumerable<string>)[])).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// What <paramref name="field"/> of <paramref name="row"/> is counted in, read where the ontology says it is said — from another
    /// record as the person, once a lookup; null when the field declares no unit or holds nothing to count.
    /// </summary>
    private async Task<ValueUnit?> UnitAsync(int atHop, EntityTypeDeclaration type, SourceRow row, string field, SourceRecord source)
    {
        if (type.Units?.GetValueOrDefault(field) is not { } unit || IsEmpty(row.Values[type.Fields[field]]))
        {
            return null;
        }

        if (unit.Is is { } always)
        {
            return new ValueUnit(always);
        }

        if (unit.Through is not { } through)
        {
            return new ValueUnit(Said(row, type.Fields[unit.Field!])) { Source = source };
        }

        var relation = ontology.Relations[through];
        if (row.Held(type.ColumnsOf(relation.Via)) is not { } via || via.Any(string.IsNullOrEmpty))
        {
            // The record names none to ask: it is what was read for the unit.
            return new ValueUnit(null) { Source = source };
        }

        var says = ontology.EntityTypes[relation.To];
        var key = says.Normalize(via);
        if (!_unitRecords.TryGetValue((through, unit.Field!, key), out var record))
        {
            record = await ReadAsync(atHop, says, key, [unit.Field!]).ConfigureAwait(false);
            _unitRecords.Add((through, unit.Field!, key), record);
        }

        return record is null ? new ValueUnit(null) : new ValueUnit(Said(record, says.Fields[unit.Field!])) { Source = Read(says, record) };
    }

    /// <summary>What a column says, or null when it says nothing — blank text says no unit.</summary>
    private static string? Said(SourceRow row, string column) => row.Text(column) is { } said && !string.IsNullOrWhiteSpace(said) ? said : null;

    private static string? MeaningOf(EntityTypeDeclaration type, string field, JsonElement value) =>
        type.Codes?.GetValueOrDefault(field) is { } codes && Text(value) is { } code ? codes.GetValueOrDefault(code) : null;

    /// <summary>
    /// What the projection left out of <paramref name="type"/>'s columns — asked for only when a row could be one of those: a column that
    /// is empty, on a type whose rows cite the document they were projected from.
    /// </summary>
    private async ValueTask<SkippedFields> SkippedAsync(EntityTypeDeclaration type) =>
        type.Record is null
            ? SkippedFields.None
            : await (await ProjectionAsync(type).ConfigureAwait(false)).SkippedFieldsAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Whether <paramref name="column"/> is empty because the projection could not put the document's value there.</summary>
    internal static bool LeftOut(EntityTypeDeclaration type, SourceRow row, string column, SkippedFields skipped) =>
        IsEmpty(row.Values[column]) && skipped.Count > 0 && type.Record is { } cited && cited.Any(c => row.Text(c) is { } document && skipped.Holds(document, column));

    private static string? LabelOf(EntityTypeDeclaration type, string field) => type.FieldLabels?.GetValueOrDefault(field);

    private static FieldKind? KindOf(EntityTypeDeclaration type, string field) =>
        type.Kinds?.TryGetValue(field, out var kind) == true ? kind : null;

    internal static bool IsEmpty(JsonElement value) => value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;

    /// <summary>A field not stated of an entity reached by several ways is said once, with each record it is to be read from.</summary>
    private static List<UnreadField> OneEntryPerField(List<UnreadField> unread)
    {
        var merged = new List<UnreadField>();
        var at = new Dictionary<(EntityKey, string), int>();
        foreach (var field in unread)
        {
            if (!at.TryGetValue((field.Entity, field.Field), out var index))
            {
                at.Add((field.Entity, field.Field), merged.Count);
                merged.Add(field);
                continue;
            }

            var first = merged[index];
            merged[index] = new UnreadField(first.Entity, first.Field, first.Reason,
                [.. first.Sources, .. field.Sources.Where(s => !first.Sources.Any(f => (f.System, f.Table, f.Record) == (s.System, s.Table, s.Record)))])
            { FieldLabel = first.FieldLabel };
        }

        return merged;
    }

    /// <summary>
    /// A fact reached by several ways is one claim: the same field of the same entity with the same value, with each way
    /// the walk reached the entity and each record the value was read from — a way or a record said twice is said once.
    /// </summary>
    private static List<Claim> OneClaimPerFact(IEnumerable<Claim> claims)
    {
        var merged = new List<Claim>();
        var at = new Dictionary<(EntityKey, string, string), int>();
        foreach (var claim in claims)
        {
            var identity = (claim.Entity, claim.Field, claim.Value.GetRawText());
            if (!at.TryGetValue(identity, out var index))
            {
                at.Add(identity, merged.Count);
                merged.Add(claim);
                continue;
            }

            var first = merged[index];
            var sources = first.Sources.Concat(claim.Sources.Where(s => !first.Sources.Any(f => (f.System, f.Table, f.Record) == (s.System, s.Table, s.Record)))).ToList();
            var paths = first.Paths.Concat(claim.Paths.Where(p => !first.Paths.Any(f => f.SequenceEqual(p)))).ToList();
            merged[index] = new Claim(first.Entity, first.Field, first.Value, sources, paths) { FieldLabel = first.FieldLabel, FieldKind = first.FieldKind, Meaning = first.Meaning, Unit = first.Unit };
        }

        return merged;
    }

    /// <summary>The record <paramref name="row"/> is, as read from its source just now.</summary>
    private SourceRecord Read(EntityTypeDeclaration type, SourceRow row) =>
        new(type.System, type.Table, row.Cited(type.Record)) { ReadAt = time.GetUtcNow(), AsOf = AsOf(type), VisibleTo = sessions.VisibleTo(type.System) };

    /// <summary>Up to when what was read of <paramref name="type"/>'s table is current, where its session reads a copy; null for a source read itself.</summary>
    private DateTimeOffset? AsOf(EntityTypeDeclaration type) =>
        _open.TryGetValue(type.System, out var session) && session is ICopiedSource copy ? copy.AsOf(type.Table) : null;

    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => value.GetString(),
        _ => value.GetRawText(),
    };

    private Refused Refuse(int atHop, string? relation, EntityTypeDeclaration at, SourceProjection? projection, IReadOnlyList<string>? soughtIn = null, bool led = false) =>
        new(new Refusal(RefusalReason.NoVisibleResult, atHop, relation, at.System)
        {
            Projection = projection,
            AsOf = AsOf(at),
            SoughtIn = soughtIn,
            VisibleTo = projection is null && !led ? sessions.VisibleTo(at.System) : null,
        });
}
