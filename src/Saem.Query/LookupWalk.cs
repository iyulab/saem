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

    /// <summary>Walks from <paramref name="call"/>'s start to the end of its path.</summary>
    public async Task<LookupAnswer> RunAsync(LookupCall call)
    {
        var at = plan.Start;
        string key;
        if (call.Start.Where is { } where)
        {
            // Named by a field's value: one visible match is walked from; several are offered to choose from.
            var found = await FindAsync(at, where, maxCandidatesPerStep + 1).ConfigureAwait(false);
            if (found.Count == 0)
            {
                return Refuse(0, null, at.System, await StateAsync(at).ConfigureAwait(false), AsOf(at));
            }

            if (found.Count > maxCandidatesPerStep)
            {
                throw TooBroadException.AtStart(at.Name, where.Field, maxCandidatesPerStep);
            }

            // Rows that share a key are not entities to choose between: by key, each would be read as the other.
            if (found.Select(row => at.Normalize(row.Key)).Distinct(StringComparer.Ordinal).Count() < found.Count)
            {
                throw new AmbiguousKeyException(at.Name, at.Key);
            }

            if (found.Count > 1)
            {
                var readAt = time.GetUtcNow();
                foreach (var row in found)
                {
                    trace?.Add(at.Name, row.Key, ReadStatus.Read);
                }

                var projection = await StateAsync(at).ConfigureAwait(false);
                return new Candidates([.. found.Select(row => new Candidate(
                    new EntityKey(at.Name, row.Key), new SourceRecord(at.System, at.Table, RecordOf(at, row)) { ReadAt = readAt, AsOf = AsOf(at), Projection = projection }))]);
            }

            key = at.Normalize(found[0].Key);
            trace?.Add(at.Name, key, ReadStatus.Read);
        }
        else
        {
            key = at.Normalize(call.Start.Key!);
        }

        return await StepsAsync(at, key).ConfigureAwait(false);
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
    private sealed record Branch(string Key, IReadOnlyList<Hop> Hops, SourceRow? Row);

    /// <summary>
    /// Walks the plan's steps from <paramref name="key"/>. At every step all branches stand on the same type, so a
    /// step is taken for all of them at once: forwards, each branch reads its row and follows the field to one next
    /// entity; backwards, each branch asks the partitions which entities lead to it and reads each of those as the
    /// person — a branch becomes as many as survive. Where no branch survives, the walk is refused at that hop.
    /// </summary>
    private async Task<LookupAnswer> StepsAsync(
        EntityTypeDeclaration at,
        string key)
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
                var reached = ontology.EntityTypes[step.Reaches];
                var (walked, ledNowhere) = await ThroughPartitionsAsync(step, at, reached, frontier, hop + 1, Needed(plan, hop + 1)).ConfigureAwait(false);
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
                    return With(Refuse(hop + 1, step.Name, reached.System, _reports.Count > 0 ? await StateAsync(reached).ConfigureAwait(false) : null, AsOf(reached)));
                }

                frontier = walked;
                at = reached;
                continue;
            }

            // Forwards, or the end: each branch's row, with the fields this step needs.
            var fields = Needed(plan, hop);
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
                return With(Refuse(hop, hop == 0 ? null : plan.Steps[hop - 1].Name, at.System, await StateAsync(at).ConfigureAwait(false), AsOf(at)));
            }

            if (step is null)
            {
                var projection = await ProjectionAsync(at).ConfigureAwait(false);

                var skipped = survivors.Any(s => plan.Read.Any(field => IsEmpty(s.Row.Values[at.Fields[field]])))
                    ? await SkippedAsync(at).ConfigureAwait(false)
                    : SkippedFields.None;
                var claims = new List<Claim>();
                var unread = new List<UnreadField>();
                foreach (var (branch, row) in survivors)
                {
                    Answer(at, row, time.GetUtcNow(), AsOf(at), projection.Behind, skipped, plan.Read, branch.Hops, claims, unread);
                }

                return With(new Answered(OneClaimPerFact(claims), OneEntryPerField(unread)));
            }

            var to = ontology.EntityTypes[step.Reaches];
            var followedBy = step.Relation!.Via;
            var column = at.Fields[followedBy];
            var leftOut = survivors.Any(s => IsEmpty(s.Row.Values[column])) ? await SkippedAsync(at).ConfigureAwait(false) : SkippedFields.None;
            var next = new List<Branch>();
            foreach (var (branch, row) in survivors)
            {
                // A field that holds nothing names no next entity, and the person read it holding nothing: that is said, apart from a
                // next entity a source did not show — which is asked for below, and which the answer cannot tell apart from none.
                if (Text(row.Values[column]) is not { } via)
                {
                    var end = new StoppedWalk(hop + 1, step.Name, new EntityKey(at.Name, row.Key), followedBy, Read(at, row))
                    {
                        Unread = LeftOut(at, row, column, leftOut) ? UnreadReason.SkippedAtProjection : null,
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
                    next.Add(new Branch(nextKey, [.. branch.Hops, followed], null));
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

    /// <summary>The fields a branch's row must hold at <paramref name="hop"/>: the asked ones at the end, the relation's field before a forward step, none before a step through the partitions.</summary>
    private static IReadOnlyList<string> Needed(LookupPlan plan, int hop) =>
        hop >= plan.Steps.Count ? plan.Read
        : plan.Steps[hop] is { Relation: { } relation, Backwards: false } ? [relation.Via]
        : [];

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
                    ? await relations.SameAsAsync(partition, identity, leaves.Name, branch.Key, limit, cancellationToken).ConfigureAwait(false)
                    : await relations.LeadingToAsync(partition, step.Relation!, branch.Key, limit, cancellationToken).ConfigureAwait(false);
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

        var next = new List<Branch>();
        var columns = step.Relation is { } walked ? needed.Append(walked.Via).Distinct(StringComparer.Ordinal).ToList() : needed;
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
            foreach (var key in edges.Keys)
            {
                var row = await ReadAsync(atHop, from, key, columns).ConfigureAwait(false);
                // Walked backwards, the field still names the branch's entity — as that entity's type spells keys.
                if (row is null || step.Relation is { } relation
                    && (Text(row.Values[from.Fields[relation.Via]]) is not { } leadsTo || leaves.Normalize(leadsTo) != branch.Key))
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
                next.Add(new Branch(from.Normalize(row.Key), [.. branch.Hops, back], row));
            }

            _reports[partition] = report with { Blocked = report.Blocked || blocked, Incomplete = report.Incomplete || edges.Incomplete };
        }

        return (next, false);
    }

    /// <summary>The rows of <paramref name="type"/> whose field holds the value, with the record columns — at most <paramref name="limit"/>.</summary>
    private async Task<IReadOnlyList<SourceRow>> FindAsync(
        EntityTypeDeclaration type,
        FieldMatch where,
        int limit)
    {
        trace?.Wait(type.System, 0);
        var session = await SessionAsync(type.System).ConfigureAwait(false);
        var rows = await session.FindAsync(type.Table, type.Key, type.Fields[where.Field], where.Value, [.. type.Record ?? []], limit, cancellationToken).ConfigureAwait(false);
        trace?.Came();
        return rows;
    }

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
        string key,
        IReadOnlyList<string> fields,
        bool startKey = false)
    {
        trace?.Wait(type.System, atHop);
        var session = await SessionAsync(type.System).ConfigureAwait(false);

        // The record columns are read beside the asked ones: the answer cites the record a row is.
        var columns = fields.Select(f => type.Fields[f]).Concat(type.Record ?? []).Distinct(StringComparer.Ordinal).ToList();
        IReadOnlyList<SourceRow> rows;
        trace?.Ask(type.Name, key);
        try
        {
            rows = await session.ReadAsync(type.Table, type.Key, key, columns, cancellationToken).ConfigureAwait(false);
        }
        catch (UncomparableValueException e) when (startKey && e.Column == type.Key)
        {
            // The entity the walk starts from, asked for by a key its key column cannot hold: no record was asked for — there
            // is no record such a key could name — so the trace gets none, and the caller is told which member to correct.
            trace?.Withdraw();
            throw new UncomparableValueException(type.Key, startKey: true);
        }
        catch
        {
            // A read that did not come back — the source failed, or the lookup was stopped while it was out — is still a record asked for.
            trace?.Add(type.Name, key, ReadStatus.Failed);
            throw;
        }

        trace?.Came();
        switch (rows.Count)
        {
            case 0:
                trace?.Add(type.Name, key, ReadStatus.NotVisible);
                return null;
            case 1:
                trace?.Add(type.Name, key, ReadStatus.Read);
                return rows[0];
            default:
                // No row is named as read: which of them the key names, nothing says.
                trace?.Add(type.Name, key, ReadStatus.Failed);
                throw new AmbiguousKeyException(type.Name, type.Key);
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
    /// <param name="readAt">When the row came back from its source — taken as each read returns, so a walk that
    /// crosses systems says when each one was read.</param>
    /// <param name="asOf">Up to when what was read is current, where it is a copy of the source; null for the source itself.</param>
    private static void Answer(
        EntityTypeDeclaration type, SourceRow row, DateTimeOffset readAt, DateTimeOffset? asOf, SourceProjection? projection, SkippedFields skipped,
        IReadOnlyList<string> read, IReadOnlyList<Hop> hops, List<Claim> claims, List<UnreadField> unread)
    {
        var entity = new EntityKey(type.Name, row.Key);
        var source = new SourceRecord(type.System, type.Table, RecordOf(type, row)) { ReadAt = readAt, AsOf = asOf, Projection = projection };
        foreach (var field in read)
        {
            var column = type.Fields[field];
            var value = row.Values[column];
            if (LeftOut(type, row, column, skipped))
            {
                unread.Add(new UnreadField(entity, field, UnreadReason.SkippedAtProjection, [source]));
                continue;
            }

            claims.Add(new Claim(entity, field, value, [source], [[.. hops]])
            {
                FieldKind = type.Kinds?.TryGetValue(field, out var kind) == true ? kind : null,
            });
        }
    }

    /// <summary>
    /// What the projection left out of <paramref name="type"/>'s columns — asked for only when a row could be one of those: a column that
    /// is empty, on a type whose rows cite the document they were projected from.
    /// </summary>
    private async ValueTask<SkippedFields> SkippedAsync(EntityTypeDeclaration type) =>
        type.Record is null
            ? SkippedFields.None
            : await (await ProjectionAsync(type).ConfigureAwait(false)).SkippedFieldsAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Whether <paramref name="column"/> is empty because the projection could not put the document's value there.</summary>
    private static bool LeftOut(EntityTypeDeclaration type, SourceRow row, string column, SkippedFields skipped) =>
        IsEmpty(row.Values[column]) && skipped.Count > 0 && type.Record is { } cited && cited.Any(c => Text(row.Values[c]) is { } document && skipped.Holds(document, column));

    private static bool IsEmpty(JsonElement value) => value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;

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
                [.. first.Sources, .. field.Sources.Where(s => !first.Sources.Any(f => (f.System, f.Table, f.Record) == (s.System, s.Table, s.Record)))]);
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
            merged[index] = new Claim(first.Entity, first.Field, first.Value, sources, paths) { FieldKind = first.FieldKind };
        }

        return merged;
    }

    /// <summary>The record <paramref name="row"/> is, as read from its source just now.</summary>
    private SourceRecord Read(EntityTypeDeclaration type, SourceRow row) =>
        new(type.System, type.Table, RecordOf(type, row)) { ReadAt = time.GetUtcNow(), AsOf = AsOf(type) };

    /// <summary>Up to when what was read of <paramref name="type"/>'s table is current, where its session reads a copy; null for a source read itself.</summary>
    private DateTimeOffset? AsOf(EntityTypeDeclaration type) =>
        _open.TryGetValue(type.System, out var session) && session is ICopiedSource copy ? copy.AsOf(type.Table) : null;

    private static string RecordOf(EntityTypeDeclaration type, SourceRow row) =>
        type.Record is null ? row.Key : string.Join('/', type.Record.Select(column => Text(row.Values[column]) ?? ""));

    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => value.GetString(),
        _ => value.GetRawText(),
    };

    private static Refused Refuse(int atHop, string? relation, string system, SourceProjection? projection = null, DateTimeOffset? asOf = null) =>
        new(new Refusal(RefusalReason.NoVisibleResult, atHop, relation, system) { Projection = projection, AsOf = asOf });
}
