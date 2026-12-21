using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Saem.Contracts;

namespace Saem.Materialization;

/// <summary>
/// Keeps a group's instance edges in that group's own Formbase, over its HTTP surface: one form type,
/// <see cref="FormType"/>, whose declaration has the edge's six text fields and nothing else — there is no
/// field a record's body could be written into, so the store cannot come to hold one.
/// <para>
/// A pass replaces what the store holds with the edges it is given. Each edge is the record keyed by its
/// relation and the entity it leaves (a row leads through a relation to one entity at most): an edge that is
/// already held unchanged is not sent again, a changed one is sent as a correction of its record, and a held
/// edge the pass did not give is retired. The documents stay in the stream, as Formbase keeps every
/// correction — the projection shows the edges of the latest pass.
/// </para>
/// <para>
/// An entity more than one row of a pass is — two rows under one key of the column its type declares as its key —
/// contradicts that declaration: nothing says which row's edge is the entity's. The pass keeps no edge for it (one held
/// before is retired), writes the rest, and says how many such entities there were and which
/// (<see cref="EdgeWrite.Contradictions"/>); a comparison says the same (<see cref="EdgeComparison.Contradictions"/>).
/// </para>
/// <para>
/// A pass also files when it began reading the sources — one record of a second form type,
/// <see cref="PassFormType"/> — once its edges are in: the edges are the sources as read from then on, so a
/// row a source gained after that time may have no edge yet (<see cref="AsOfAsync"/>). Where a row was read from a copy of
/// its source that had caught up to an earlier time only, that earlier time is filed instead.
/// </para>
/// <para>
/// A pass may have read some relations in part — only the rows changed since the last one
/// (<see cref="MergeAsync"/>): of those, the rows it read correct their edges and the rest stand. It files, per
/// relation, the latest change it read from (a third form type, <see cref="WatermarkFormType"/>), which the next
/// such pass reads on from (<see cref="WatermarksAsync"/>).
/// </para>
/// <para>
/// A row a whole read did not find is not, by that alone, a row the source no longer has: a source being emptied and
/// filled again (a rebuild, a nightly reload) answers a read with part of its table. So an edge a relation read whole
/// under the declaration its edges were made under did not give is first marked unseen (a fourth form type,
/// <see cref="UnseenFormType"/>) and stands; the next whole read of that relation retires it if it gives it no more, and
/// takes the mark away if it does. An edge stops at once where the sources say so: a row found that leads nowhere, an
/// entity more than one row is, a relation no longer declared or declared otherwise.
/// </para>
/// <para>
/// The client reaches a Formbase started with the group's project and the secret confined to it, so no other group's
/// secret leads there. That the client was given the right store is checked too: the store names its group
/// (<see cref="GroupMark"/>), and one that names another is neither read nor written.
/// </para>
/// </summary>
/// <param name="group">The group the store is, as people's tokens name it in their <c>groups</c> claim.</param>
/// <param name="http">A client whose <see cref="HttpClient.BaseAddress"/> is the group's Formbase. The caller owns its lifetime.</param>
/// <param name="formbaseNamespace">The Formbase namespace to address, sent as <c>Formbase-Namespace</c>; omitted, the instance's own.</param>
/// <param name="time">The clock a pass's start is taken from; omitted, the system's.</param>
public sealed class FormbaseEdgeStore(string group, HttpClient http, string? formbaseNamespace = null, TimeProvider? time = null)
{
    /// <summary>The group the store is.</summary>
    public string Group { get; } = !string.IsNullOrWhiteSpace(group) ? group : throw new ArgumentException("A group store is some group's: name it.", nameof(group));

    /// <summary>The form type the edges are filed under.</summary>
    public const string FormType = "edges";

    /// <summary>The table the edges project into.</summary>
    public const string TableName = "saem_edges";

    /// <summary>The form type the latest pass is filed under — one record, <see cref="LatestPass"/>.</summary>
    public const string PassFormType = "edge_passes";

    /// <summary>The table the latest pass projects into.</summary>
    public const string PassTableName = "saem_edge_passes";

    /// <summary>The form type each relation's latest change is filed under, one record per relation.</summary>
    public const string WatermarkFormType = "edge_watermarks";

    /// <summary>The table the latest changes project into.</summary>
    public const string WatermarkTableName = "saem_edge_watermarks";

    /// <summary>The form type each relation's declaration digest is filed under (<see cref="EdgeMaterializer.Declarations"/>), one record per relation.</summary>
    public const string DeclarationFormType = "edge_declarations";

    /// <summary>The table the declaration digests project into.</summary>
    public const string DeclarationTableName = "saem_edge_declarations";

    /// <summary>
    /// The form type an edge a whole read did not give is marked under, keyed as the edge is, until the next whole read
    /// of its relation retires the edge or finds it again.
    /// </summary>
    public const string UnseenFormType = "edge_unseen";

    /// <summary>The table the unseen marks project into.</summary>
    public const string UnseenTableName = "saem_edge_unseen";

    private const string LatestPass = "latest";

    private static readonly string[] UnseenFields = ["relation", "unseen_since"];

    private static readonly string[] DeclarationFields = ["relation", "declaration"];

    private static readonly string[] WatermarkFields = ["relation", "latest_change"];

    private static readonly IReadOnlySet<string> NoneInPart = new HashSet<string>();

    private static readonly IReadOnlyDictionary<string, string> NoWatermarks = new Dictionary<string, string>();

    private static readonly string[] Fields = ["from_iri", "relation", "to_iri", "source_system", "source_table", "source_record"];

    private static readonly string[] PassFields = ["read_from"];

    /// <summary>How many of the entities more than one row is a pass or a comparison names; all of them are counted.</summary>
    public const int ContradictionsCited = 20;

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    private readonly FormbaseForms _forms = new(http, formbaseNamespace, message => new EdgeStoreException(message));

    private readonly GroupMark _mark = new(group, new FormbaseForms(http, formbaseNamespace, message => new EdgeStoreException(message)), message => new EdgeStoreException(message));

    /// <summary>Makes the store hold exactly <paramref name="edges"/>, and projects them.</summary>
    public Task<EdgeWrite> ReplaceAsync(IAsyncEnumerable<MaterializedEdge> edges, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(edges);
        return MergeAsync(RowsOf(edges, cancellationToken), NoneInPart, NoWatermarks, NoWatermarks, cancellationToken);
    }

    private static async IAsyncEnumerable<EdgeRow> RowsOf(IAsyncEnumerable<MaterializedEdge> edges, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var edge in edges.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return new EdgeRow(edge.Relation, edge.From, edge);
        }
    }

    /// <summary>
    /// Makes the store hold what a pass read (<see cref="EdgeMaterializer.RowsAsync"/>) and projects it. A row that gives an
    /// edge files it (unless held unchanged); a row that gives none retires the edge held for its entity; an entity more than
    /// one row is gets no edge, and one held for it is retired. Of a relation in
    /// <paramref name="readInPart"/> — read only where its rows changed — no other edge is touched. Of a relation read whole
    /// under the declaration its edges were made under (<paramref name="declarations"/> as the store holds them), a held edge no
    /// row gave is marked unseen the first time and retired the next; of any other — declared otherwise since, or no longer —
    /// it is retired at once. <paramref name="latestChanges"/> are filed as where the next pass narrowed to changed rows reads
    /// each relation from; a relation not among them is read whole by it.
    /// </summary>
    public async Task<EdgeWrite> MergeAsync(
        IAsyncEnumerable<EdgeRow> rows,
        IReadOnlySet<string> readInPart,
        IReadOnlyDictionary<string, string> latestChanges,
        IReadOnlyDictionary<string, string> declarations,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(readInPart);
        ArgumentNullException.ThrowIfNull(latestChanges);
        ArgumentNullException.ThrowIfNull(declarations);

        await _mark.OwnAsync(cancellationToken).ConfigureAwait(false);
        await _forms.DeclareAsync(FormType, TableName, Fields, cancellationToken).ConfigureAwait(false);
        var held = await _forms.HeldAsync(FormType, "", Fields, cancellationToken).ConfigureAwait(false);
        await _forms.DeclareAsync(DeclarationFormType, DeclarationTableName, DeclarationFields, cancellationToken).ConfigureAwait(false);
        var heldDeclarations = await _forms.HeldAsync(DeclarationFormType, "", DeclarationFields, cancellationToken).ConfigureAwait(false);
        await _forms.DeclareAsync(UnseenFormType, UnseenTableName, UnseenFields, cancellationToken).ConfigureAwait(false);
        var heldUnseen = await _forms.HeldAsync(UnseenFormType, "", UnseenFields, cancellationToken).ConfigureAwait(false);

        // The edges are read from the sources as they are enumerated, from here on — all of them before any is written: whether an
        // entity is one row or several is known only once every row of its relation has been read.
        var readFrom = _time.GetUtcNow();
        var (given, contradictory, read) = await ReadAsync(Dated(rows, asOf => readFrom = asOf < readFrom ? asOf : readFrom, cancellationToken), cancellationToken).ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int written = 0, unchanged = 0, retired = 0;
        var unseen = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (key, row) in given)
        {
            seen.Add(key);
            if (row.Edge is not { } edge)
            {
                if (held.ContainsKey(key))
                {
                    await _forms.RetireAsync(FormType, key, "Retiring an edge", cancellationToken).ConfigureAwait(false);
                    retired++;
                }

                continue;
            }

            var fields = FieldsOf(edge);
            if (held.TryGetValue(key, out var current) && current.SequenceEqual(fields))
            {
                unchanged++;
                continue;
            }

            await _forms.FileAsync(FormType, key, Fields, fields, "Filing an edge", cancellationToken).ConfigureAwait(false);
            written++;
        }

        // No edge stands for an entity more than one row is: one the store held said what a single row said, which the sources no longer do.
        foreach (var (key, _) in contradictory)
        {
            seen.Add(key);
            if (held.ContainsKey(key))
            {
                await _forms.RetireAsync(FormType, key, "Retiring an edge", cancellationToken).ConfigureAwait(false);
                retired++;
            }
        }

        // A relation read in part said nothing of the rows it did not read: their edges, and their marks, stand.
        foreach (var (key, _) in held.Where(h => !seen.Contains(h.Key) && readInPart.Contains(h.Value[1])))
        {
            if (heldUnseen.TryGetValue(key, out var mark))
            {
                unseen[key] = mark;
            }
        }

        // A relation read whole did not give these. Under the declaration they were made under, the first such read only marks
        // them — the source may have been read while it was being filled again — and the second retires them; under another, or none,
        // the declaration is what changed, and they go now.
        var unseenSince = readFrom.ToString("O", CultureInfo.InvariantCulture);
        foreach (var (key, edge) in held.Where(h => !seen.Contains(h.Key) && !readInPart.Contains(h.Value[1])).OrderBy(h => h.Key, StringComparer.Ordinal))
        {
            var relation = edge[1];
            var sameDeclaration = declarations.TryGetValue(relation, out var declaration)
                && heldDeclarations.TryGetValue(relation, out var heldDeclaration) && heldDeclaration[1] == declaration;
            if (sameDeclaration && !heldUnseen.ContainsKey(key))
            {
                unseen[key] = [relation, unseenSince];
                continue;
            }

            await _forms.RetireAsync(FormType, key, "Retiring an edge", cancellationToken).ConfigureAwait(false);
            retired++;
        }

        await _forms.ProjectAsync(FormType, "Projecting the edges", cancellationToken).ConfigureAwait(false);

        var marking = unseen.Where(u => !heldUnseen.ContainsKey(u.Key)).OrderBy(u => u.Key, StringComparer.Ordinal).ToList();
        var unmarking = heldUnseen.Keys.Where(k => !unseen.ContainsKey(k)).Order(StringComparer.Ordinal).ToList();
        foreach (var (key, mark) in marking)
        {
            await _forms.FileAsync(UnseenFormType, key, UnseenFields, mark, "Marking an edge unseen", cancellationToken).ConfigureAwait(false);
        }

        foreach (var key in unmarking)
        {
            await _forms.RetireAsync(UnseenFormType, key, "Taking an unseen mark away", cancellationToken).ConfigureAwait(false);
        }

        if (marking.Count + unmarking.Count > 0)
        {
            await _forms.ProjectAsync(UnseenFormType, "Projecting the unseen marks", cancellationToken).ConfigureAwait(false);
        }

        await _forms.DeclareAsync(WatermarkFormType, WatermarkTableName, WatermarkFields, cancellationToken).ConfigureAwait(false);
        var heldMarks = await _forms.HeldAsync(WatermarkFormType, "", WatermarkFields, cancellationToken).ConfigureAwait(false);
        foreach (var (relation, latest) in latestChanges.OrderBy(m => m.Key, StringComparer.Ordinal))
        {
            if (!(heldMarks.TryGetValue(relation, out var mark) && mark[1] == latest))
            {
                await _forms.FileAsync(WatermarkFormType, relation, WatermarkFields, [relation, latest], "Filing a latest change", cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var relation in heldMarks.Keys.Where(r => !latestChanges.ContainsKey(r)).Order(StringComparer.Ordinal))
        {
            await _forms.RetireAsync(WatermarkFormType, relation, "Retiring a latest change", cancellationToken).ConfigureAwait(false);
        }

        await _forms.ProjectAsync(WatermarkFormType, "Projecting the latest changes", cancellationToken).ConfigureAwait(false);

        // What the edges were made under, filed beside where each relation was read to: a pass that wrote edges from elsewhere (a
        // replacement, with no declarations) leaves none, so the next narrowed pass reads every relation whole.
        foreach (var (relation, digest) in declarations.OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            if (!(heldDeclarations.TryGetValue(relation, out var heldDigest) && heldDigest[1] == digest))
            {
                await _forms.FileAsync(DeclarationFormType, relation, DeclarationFields, [relation, digest], "Filing a declaration", cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var relation in heldDeclarations.Keys.Where(r => !declarations.ContainsKey(r)).Order(StringComparer.Ordinal))
        {
            await _forms.RetireAsync(DeclarationFormType, relation, "Retiring a declaration", cancellationToken).ConfigureAwait(false);
        }

        await _forms.ProjectAsync(DeclarationFormType, "Projecting the declarations", cancellationToken).ConfigureAwait(false);

        // Filed only once the edges are in: a pass that failed leaves the time of the last one that did not.
        await _forms.DeclareAsync(PassFormType, PassTableName, PassFields, cancellationToken).ConfigureAwait(false);
        await _forms.FileAsync(PassFormType, LatestPass, PassFields, [readFrom.ToString("O", CultureInfo.InvariantCulture)], "Filing the pass", cancellationToken).ConfigureAwait(false);
        await _forms.ProjectAsync(PassFormType, "Projecting the pass", cancellationToken).ConfigureAwait(false);

        return new EdgeWrite(written, unchanged, retired)
        {
            Unseen = marking.Count,
            ReadFrom = readFrom,
            RowsRead = read,
            ReadInPart = readInPart.Count,
            Contradictory = contradictory.Count,
            Contradictions = Cited(contradictory),
        };
    }

    /// <summary>
    /// Where the last pass left each relation's reading: the latest change it read from, by relation, as the source spells
    /// it — none for a relation it read whole without one, nor before a pass filed any.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> WatermarksAsync(CancellationToken cancellationToken = default)
    {
        await _mark.RequireAsync(cancellationToken).ConfigureAwait(false);
        var held = await _forms.HeldAsync(WatermarkFormType, "", WatermarkFields, cancellationToken).ConfigureAwait(false);
        return held.ToDictionary(m => m.Key, m => m.Value[1], StringComparer.Ordinal);
    }

    /// <summary>
    /// The declaration digest each relation's edges were last made under (<see cref="EdgeMaterializer.Declarations"/>), by relation —
    /// none before a pass filed any, which is how a store made before digests were kept reads: every relation is read whole once.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> DeclarationsAsync(CancellationToken cancellationToken = default)
    {
        await _mark.RequireAsync(cancellationToken).ConfigureAwait(false);
        var held = await _forms.HeldAsync(DeclarationFormType, "", DeclarationFields, cancellationToken).ConfigureAwait(false);
        return held.ToDictionary(m => m.Key, m => m.Value[1], StringComparer.Ordinal);
    }

    /// <summary>
    /// Compares what the store holds with <paramref name="edges"/> — the edges a pass would give now — and writes
    /// nothing (<see cref="CompareAsync(IAsyncEnumerable{EdgeRow}, CancellationToken)"/>).
    /// </summary>
    public Task<EdgeComparison> CompareAsync(IAsyncEnumerable<MaterializedEdge> edges, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(edges);
        return CompareAsync(RowsOf(edges, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Compares what the store holds with <paramref name="rows"/> — what a whole pass would read now — and writes
    /// nothing: how many edges it holds as given, how many it lacks, holds otherwise, or holds that are no longer given,
    /// how many documents its projection skipped, and how many entities more than one row is — for which a pass keeps no
    /// edge, so one the store holds for such an entity is one no longer given. A store that agrees holds exactly what a
    /// pass would make it hold. Counts, and the entities more than one row is; no edge is named.
    /// </summary>
    public async Task<EdgeComparison> CompareAsync(IAsyncEnumerable<EdgeRow> rows, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rows);

        await _mark.RequireAsync(cancellationToken).ConfigureAwait(false);
        var skipped = 0;
        var held = await _forms.HeldAsync(FormType, "", Fields, cancellationToken, readOn: count => skipped = count).ConfigureAwait(false);
        var (read, contradictory, _) = await ReadAsync(rows, cancellationToken).ConfigureAwait(false);
        var given = new HashSet<string>(StringComparer.Ordinal);
        int matching = 0, missing = 0, differing = 0;
        foreach (var (key, row) in read)
        {
            if (row.Edge is not { } edge)
            {
                continue;
            }

            given.Add(key);
            if (!held.TryGetValue(key, out var current))
            {
                missing++;
            }
            else if (current.SequenceEqual(FieldsOf(edge)))
            {
                matching++;
            }
            else
            {
                differing++;
            }
        }

        var marked = await _forms.HeldAsync(UnseenFormType, "", UnseenFields, cancellationToken).ConfigureAwait(false);
        var extra = held.Keys.Where(k => !given.Contains(k)).ToList();
        return new EdgeComparison(matching, missing, differing, extra.Count, skipped)
        {
            ExtraUnseen = extra.Count(marked.ContainsKey),
            Contradictory = contradictory.Count,
            Contradictions = Cited(contradictory),
        };
    }

    /// <summary>The rows as they are, telling <paramref name="copied"/> up to when each one read from a copy is current.</summary>
    private static async IAsyncEnumerable<EdgeRow> Dated(
        IAsyncEnumerable<EdgeRow> rows, Action<DateTimeOffset> copied, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var row in rows.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (row.AsOf is { } asOf)
            {
                copied(asOf);
            }

            yield return row;
        }
    }

    /// <summary>
    /// Every row of a pass, read to its end, told apart: the rows that are each one entity of their relation, by the record key
    /// their edge is filed under and in the order read, and the entities more than one row is, in key order. Rows of one entity
    /// need not arrive together — two keys the source orders apart can spell one key as their type spells keys.
    /// </summary>
    private static async Task<(List<(string Key, EdgeRow Row)> Given, List<(string Key, EdgeContradiction Entity)> Contradictory, int Read)> ReadAsync(
        IAsyncEnumerable<EdgeRow> rows, CancellationToken cancellationToken)
    {
        var first = new Dictionary<string, EdgeRow>(StringComparer.Ordinal);
        var order = new List<string>();
        var more = new HashSet<string>(StringComparer.Ordinal);
        var read = 0;
        await foreach (var row in rows.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            read++;
            var key = row.Relation + " " + row.From;
            if (first.TryAdd(key, row))
            {
                order.Add(key);
            }
            else
            {
                more.Add(key);
            }
        }

        return (
            [.. order.Where(key => !more.Contains(key)).Select(key => (key, first[key]))],
            [.. more.Order(StringComparer.Ordinal).Select(key => (key, new EdgeContradiction(first[key].Relation, first[key].From)))],
            read);
    }

    private static IReadOnlyList<EdgeContradiction> Cited(List<(string Key, EdgeContradiction Entity)> contradictory) =>
        contradictory.Count == 0 ? [] : [.. contradictory.Take(ContradictionsCited).Select(c => c.Entity)];

    /// <summary>
    /// When the latest pass began reading the sources — or up to when the oldest copy it read in place of one was
    /// current, when that is earlier: the time the held edges are as of, so an edge a source row gained after it
    /// may be missing. Null before a pass has filed one (a store a pass of an earlier
    /// version wrote has edges and no time).
    /// </summary>
    public async Task<DateTimeOffset?> AsOfAsync(CancellationToken cancellationToken = default)
    {
        await _mark.RequireAsync(cancellationToken).ConfigureAwait(false);
        // Read for a lookup, so a skipped pass record reads as no time rather than failing the lookup.
        var held = await _forms.HeldAsync(PassFormType, "", PassFields, cancellationToken, readOn: _ => { }).ConfigureAwait(false);
        if (!held.TryGetValue(LatestPass, out var fields))
        {
            return null;
        }

        return DateTimeOffset.TryParseExact(fields[0], "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var readFrom)
            ? readFrom
            : throw new EdgeStoreException($"The latest pass names its start as '{fields[0]}', which is not a round-trip time.");
    }

    /// <summary>The edges the store holds now, in key order — all of them, or a failure when the projection skipped documents.</summary>
    public async IAsyncEnumerable<MaterializedEdge> ReadAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await _mark.RequireAsync(cancellationToken).ConfigureAwait(false);
        foreach (var edge in Edges(await _forms.HeldAsync(FormType, "", Fields, cancellationToken).ConfigureAwait(false)))
        {
            yield return edge;
        }
    }

    /// <summary>
    /// The held edges of <paramref name="relation"/> that lead to the entity named <paramref name="to"/> —
    /// the relation walked backwards — in the order of the entities they leave, at most
    /// <paramref name="limit"/> and one more: one more says there are more than the limit, without reading them all.
    /// Asked of the store, so only the matching edges are read.
    /// <para>
    /// A projection that skipped documents is read over the rows that stand, and the read says so
    /// (<see cref="EdgesLeadingTo.Incomplete"/>). An edge is only a candidate a lookup reads again as the person,
    /// so an edge missing from a skipped document can only leave an answer out, as a pass that has not run yet
    /// does; it cannot put a wrong one in. A pass never reads on: what it does not see it cannot retire.
    /// </para>
    /// </summary>
    public async Task<EdgesLeadingTo> LeadingToAsync(string relation, string to, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(relation);
        ArgumentException.ThrowIfNullOrEmpty(to);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        await _mark.RequireAsync(cancellationToken).ConfigureAwait(false);
        var skipped = 0;
        var held = await _forms.HeldAsync(
            FormType,
            $"&filter={Uri.EscapeDataString("relation:" + relation)}&filter={Uri.EscapeDataString("to_iri:" + to)}",
            Fields,
            cancellationToken,
            readOn: count => skipped = count,
            atMost: limit + 1).ConfigureAwait(false);
        return new EdgesLeadingTo([.. Edges(held)], skipped);
    }

    private static IEnumerable<MaterializedEdge> Edges(Dictionary<string, string[]> held) =>
        held.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => new MaterializedEdge(p.Value[0], p.Value[1], p.Value[2], new SourceRecord(p.Value[3], p.Value[4], p.Value[5])));

    private static string KeyOf(MaterializedEdge edge) => edge.Relation + " " + edge.From;

    private static string[] FieldsOf(MaterializedEdge edge) =>
        [edge.From, edge.Relation, edge.To, edge.Source.System, edge.Source.Table, edge.Source.Record];

}

/// <summary>What a pass did to the store.</summary>
/// <param name="Written">Edges sent — new ones, and held ones whose entity now leads elsewhere or is cited from another record.</param>
/// <param name="Unchanged">Edges the store already held as given, not sent again.</param>
/// <param name="Retired">Held edges the pass did not give, taken out.</param>
public sealed record EdgeWrite(int Written, int Unchanged, int Retired)
{
    /// <summary>When the pass began reading the sources — what the edges are as of.</summary>
    public DateTimeOffset? ReadFrom { get; init; }

    /// <summary>
    /// Held edges a relation read whole did not give for the first time, marked and left standing: the next whole read of
    /// the relation retires each one it does not give either.
    /// </summary>
    public int Unseen { get; init; }

    /// <summary>How many rows of the sources the pass read.</summary>
    public int RowsRead { get; init; }

    /// <summary>How many relations the pass read only where their rows changed.</summary>
    public int ReadInPart { get; init; }

    /// <summary>How many entities more than one row of the pass was, for which no edge is kept.</summary>
    public int Contradictory { get; init; }

    /// <summary>Up to <see cref="FormbaseEdgeStore.ContradictionsCited"/> of those entities, in the order of their relation and IRI.</summary>
    public IReadOnlyList<EdgeContradiction> Contradictions { get; init; } = [];
}

/// <summary>
/// An entity more than one row a pass read is: rows that share a key of the column the entity's type declares as its key.
/// Which row's edge is the entity's, nothing says, so the pass keeps none.
/// </summary>
/// <param name="Relation">The relation the rows were read for.</param>
/// <param name="From">The IRI of the entity the rows are.</param>
public sealed record EdgeContradiction(string Relation, string From);

/// <summary>How a store's edges compare with the ones a pass would give now.</summary>
/// <param name="Matching">Edges the store holds as given.</param>
/// <param name="Missing">Given edges the store does not hold.</param>
/// <param name="Differing">Edges the store holds otherwise — leading elsewhere, or cited from another record.</param>
/// <param name="Extra">Edges the store holds that are no longer given.</param>
/// <param name="SkippedDocuments">Documents the store's projection skipped — edges it holds but cannot show.</param>
public sealed record EdgeComparison(int Matching, int Missing, int Differing, int Extra, int SkippedDocuments)
{
    /// <summary>The store holds exactly what a pass would make it hold.</summary>
    public bool Agrees => Missing == 0 && Differing == 0 && Extra == 0 && SkippedDocuments == 0;

    /// <summary>
    /// Of <see cref="Extra"/>, the edges a whole read has already missed once and left standing: the next pass retires them if
    /// it does not find them either.
    /// </summary>
    public int ExtraUnseen { get; init; }

    /// <summary>How many entities more than one row is; a pass keeps no edge for them, so they are in no other count unless the store holds one.</summary>
    public int Contradictory { get; init; }

    /// <summary>Up to <see cref="FormbaseEdgeStore.ContradictionsCited"/> of those entities, in the order of their relation and IRI.</summary>
    public IReadOnlyList<EdgeContradiction> Contradictions { get; init; } = [];
}

/// <summary>The edges a read for a lookup found leading to an entity, and whether the store holds them all.</summary>
/// <param name="Edges">The edges, in the order of the entities they leave.</param>
/// <param name="SkippedDocuments">How many documents the projection skipped; 0 when it holds every edge it was given.</param>
public sealed record EdgesLeadingTo(IReadOnlyList<MaterializedEdge> Edges, int SkippedDocuments)
{
    /// <summary>The projection skipped documents, so edges may be missing.</summary>
    public bool Incomplete => SkippedDocuments > 0;
}

/// <summary>The group's edge store refused a pass, or holds what saem did not write.</summary>
public sealed class EdgeStoreException : Exception
{
    public EdgeStoreException()
    {
    }

    public EdgeStoreException(string message)
        : base(message)
    {
    }

    public EdgeStoreException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
