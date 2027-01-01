using System.Globalization;
using Saem.Contracts;
using Saem.Query;

namespace Saem.Materialization.Cli;

/// <summary>One group's pass: its edges and what its identities find, read as its accounts, made what its stores hold.</summary>
internal static class MaterializeRun
{
    /// <param name="identities">The group's identity store; omitted, the pass writes edges only.</param>
    /// <param name="changedOnly">
    /// Read only the rows changed since the last pass, where the store says where each relation was read to; a
    /// relation it says nothing of is read whole. Identities are not matched by such a pass.
    /// </param>
    /// <exception cref="MaterializeUsageException">A relation or an identity stands on a type on a system the sources file does not name.</exception>
    public static async Task<EdgeWrite> RunAsync(
        Ontology.Ontology ontology,
        IReadOnlyDictionary<string, SourceOpener> openers,
        string group,
        EntityIris iris,
        FormbaseEdgeStore store,
        FormbaseIdentityStore? identities,
        TextWriter output,
        CancellationToken cancellationToken,
        bool changedOnly = false)
    {
        // Checked before the pass: a system found missing halfway would leave the store half replaced.
        RequireSystems(ontology, openers, identities is not null && !changedOnly);

        // Where this pass reads to is asked before it reads: a row changed while it reads is read again by the next.
        var materializer = new EdgeMaterializer(ontology, iris);
        var latest = await materializer.LatestChangesAsync(new PersonSessions(openers), cancellationToken).ConfigureAwait(false);
        // A relation is read on from its watermark only when its edges were made under the declaration it has now: the rows a narrowed
        // pass skips keep the edges they were given, which are another declaration's when it has changed.
        var declarations = materializer.Declarations();
        var since = new Dictionary<string, string>(StringComparer.Ordinal);
        if (changedOnly)
        {
            var heldDeclarations = await store.DeclarationsAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (relation, at) in await store.WatermarksAsync(cancellationToken).ConfigureAwait(false))
            {
                if (latest.ContainsKey(relation) && heldDeclarations.TryGetValue(relation, out var held) && held == declarations.GetValueOrDefault(relation))
                {
                    since[relation] = at;
                }
            }
        }

        var write = await store.MergeAsync(materializer.RowsAsync(new PersonSessions(openers), since, cancellationToken), since.Keys.ToHashSet(StringComparer.Ordinal), latest, declarations, cancellationToken).ConfigureAwait(false);
        var part = changedOnly ? $" ({write.ReadInPart} relation(s) read where changed, {write.RowsRead} row(s) read)" : "";
        var contradictory = write.Contradictory > 0 ? $"; {write.Contradictory} contradictory, skipped" : "";
        var unseen = write.Unseen > 0 ? $", {write.Unseen} not found and kept until the next whole pass" : "";
        await output.WriteLineAsync($"group {group}: {write.Written} edge(s) written, {write.Unchanged} unchanged, {write.Retired} retired{unseen}{part}{contradictory}; as of {write.ReadFrom:O}.").ConfigureAwait(false);
        await TellContradictionsAsync(group, write.Contradictory, write.Contradictions, output).ConfigureAwait(false);

        if (changedOnly)
        {
            return write;
        }

        if (identities is not null)
        {
            // Run even with no identity declared: one declared before leaves its records behind otherwise.
            var skipped = new List<LinkageSkip>();
            var scored = new List<ScoredPairs>();
            // Both filled as the clusters are enumerated, which the store does before it weighs what was read.
            var read = new HashSet<string>(StringComparer.Ordinal);
            var leftOut = new HashSet<string>(StringComparer.Ordinal);
            var clusters = await FoundAsync(ontology, openers, iris, identities, skipped, scored, cancellationToken, read, leftOut).ConfigureAwait(false);
            var found = await identities.ReplaceAsync(ontology, clusters, new IdentityReading(read, leftOut, iris), cancellationToken).ConfigureAwait(false);
            await TellLinkedAsync(ontology, group, skipped, scored, output).ConfigureAwait(false);
            var kept = found.Unseen > 0 ? $", {found.Unseen} not found and kept until the next pass" : "";
            await output.WriteLineAsync(
                $"group {group}: {found.Canonical.Written + found.Canonical.Unchanged} identified thing(s) — {found.Issued} new, {found.Merged} merged, " +
                $"{found.Canonical.Retired - found.Merged} gone{kept}; {found.Members.Written} cross-reference(s) and {found.Grounds.Written} ground(s) written.").ConfigureAwait(false);
        }

        return write;
    }

    /// <summary>
    /// The group's stores compared with what a pass would give now, read as its accounts — nothing written:
    /// its edges, then what its identities find. Whether both agree; a store that disagrees is rebuilt
    /// by running the pass. The entities more than one row is are counted and named as a pass names them: a pass keeps
    /// no edge for them, so a store may agree and still have them to report.
    /// </summary>
    /// <param name="identities">The group's identity store; omitted, the edges only are compared.</param>
    /// <exception cref="MaterializeUsageException">A relation or an identity stands on a type on a system the sources file does not name.</exception>
    public static async Task<Verification> VerifyAsync(
        Ontology.Ontology ontology,
        IReadOnlyDictionary<string, SourceOpener> openers,
        string group,
        EntityIris iris,
        FormbaseEdgeStore store,
        FormbaseIdentityStore? identities,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        RequireSystems(ontology, openers, identities is not null);
        // Every row, as a whole pass reads them: a row that leads nowhere is still a row an entity is, and two of one entity contradict.
        var rows = new EdgeMaterializer(ontology, iris).RowsAsync(new PersonSessions(openers), new Dictionary<string, string>(), cancellationToken);
        var comparison = await store.CompareAsync(rows, cancellationToken).ConfigureAwait(false);
        var contradictory = comparison.Contradictory > 0 ? $", {comparison.Contradictory} contradictory" : "";
        await output.WriteLineAsync(
            $"group {group}: {comparison.Matching} edge(s) as the sources give them, {comparison.Missing} missing, {comparison.Differing} different, " +
            $"{comparison.Extra} no longer given{(comparison.ExtraUnseen > 0 ? $" ({comparison.ExtraUnseen} missed by a pass already)" : "")}, " +
            $"{comparison.SkippedDocuments} document(s) skipped by the projection{contradictory} — " +
            (comparison.Agrees ? "the store agrees with the sources."
                : comparison.Extra > comparison.ExtraUnseen ? "run the pass to rebuild it; an edge no longer given goes on the second pass that does not find it."
                : "run the pass to rebuild it."), cancellationToken).ConfigureAwait(false);
        await TellContradictionsAsync(group, comparison.Contradictory, comparison.Contradictions, output).ConfigureAwait(false);
        if (identities is null)
        {
            return new Verification(comparison.Agrees, comparison.Contradictory);
        }

        var skipped = new List<LinkageSkip>();
        var scored = new List<ScoredPairs>();
        var clusters = await FoundAsync(ontology, openers, iris, identities, skipped, scored, cancellationToken).ConfigureAwait(false);
        var found = await identities.CompareAsync(ontology, clusters, cancellationToken).ConfigureAwait(false);
        await TellLinkedAsync(ontology, group, skipped, scored, output).ConfigureAwait(false);
        await output.WriteLineAsync(
            $"group {group}: {found.Matching} identified thing(s) as the sources give them, {found.Missing} missing, {found.Differing} different, " +
            $"{found.Extra} no longer found{(found.ExtraUnseen > 0 ? $" ({found.ExtraUnseen} missed by a pass already)" : "")}; {found.GroundsMissing} ground(s) missing, {found.GroundsExtra} no longer found, " +
            $"{found.SkippedDocuments} document(s) skipped by the projections — " +
            (found.Agrees ? "the identities agree with the sources." : "run the pass to rebuild them."), cancellationToken).ConfigureAwait(false);
        return new Verification(comparison.Agrees && found.Agrees, comparison.Contradictory);
    }

    /// <summary>
    /// Names the entities more than one row is, up to the bound the store cites, and counts the rest. An entity is named by its
    /// IRI, which spells its key: these lines are the operator's, as the rest of a run's output is.
    /// </summary>
    private static async Task TellContradictionsAsync(string group, int count, IReadOnlyList<EdgeContradiction> cited, TextWriter output)
    {
        foreach (var entity in cited)
        {
            await output.WriteLineAsync($"group {group}: more than one row is {entity.From}, which '{entity.Relation}' leaves; no edge is kept for it.").ConfigureAwait(false);
        }

        if (count > cited.Count)
        {
            await output.WriteLineAsync($"group {group}: … and {count - cited.Count} more such entities.").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// What every identity finds: the field-matched ones by equal values, then the ones by a linkage rule scored with the
    /// fits the store keeps — one with no fit, or a fit of another rule, is left out and told to <paramref name="skipped"/>.
    /// </summary>
    private static async Task<IAsyncEnumerable<IdentityCluster>> FoundAsync(
        Ontology.Ontology ontology,
        IReadOnlyDictionary<string, SourceOpener> openers,
        EntityIris iris,
        FormbaseIdentityStore identities,
        List<LinkageSkip> skipped,
        List<ScoredPairs> scored,
        CancellationToken cancellationToken,
        HashSet<string>? read = null,
        HashSet<string>? leftOut = null)
    {
        var fits = ontology.Identities.Values.Any(i => i.Linkage is not null)
            ? await identities.FitsAsync(cancellationToken).ConfigureAwait(false)
            : new Dictionary<string, LinkageFit>();
        Action<string>? tell = read is null ? null : iri => read.Add(iri);
        return new IdentityMatcher(ontology, iris).MatchAsync(new PersonSessions(openers), tell, cancellationToken)
            .Concat(new IdentityLinker(ontology, iris).ScoreAsync(new PersonSessions(openers), fits, skip =>
            {
                skipped.Add(skip);
                leftOut?.Add(skip.Identity);
            }, tell, scored.Add, cancellationToken));
    }

    private static async Task TellLinkedAsync(Ontology.Ontology ontology, string group, List<LinkageSkip> skipped, List<ScoredPairs> scored, TextWriter output)
    {
        foreach (var skip in skipped)
        {
            await output.WriteLineAsync($"group {group}: identity '{skip.Identity}' left out — {skip.Reason}.").ConfigureAwait(false);
        }

        foreach (var told in scored)
        {
            var between = told.Undecided == 0 ? "none left undecided"
                : ontology.Identities[told.Identity].Decision == IdentityDecision.Automatic
                    ? $"{told.Undecided} left undecided — between its rule's thresholds, joined to nothing"
                    : $"{told.Undecided} between its rule's thresholds";
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"group {group}: identity '{told.Identity}' scored {told.Scored} pair(s), {between}.")).ConfigureAwait(false);
        }
    }

    private static void RequireSystems(Ontology.Ontology ontology, IReadOnlyDictionary<string, SourceOpener> openers, bool identities)
    {
        var read = ontology.Relations.Values.Select(r => r.From);
        if (identities)
        {
            read = read.Concat(ontology.Identities.Values.SelectMany(i => new[] { i.First, i.Second }));
        }

        var missing = read
            .Select(type => ontology.EntityTypes[type].System)
            .Distinct(StringComparer.Ordinal)
            .Where(system => !openers.ContainsKey(system))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (missing.Count > 0)
        {
            throw new MaterializeUsageException($"The relations and identities stand on types on {string.Join(", ", missing.Select(s => $"'{s}'"))}, which the sources file does not name, or says are read only as the person asking.");
        }
    }
}

/// <summary>What a comparison of a group's stores with the sources found.</summary>
/// <param name="Agrees">Whether the stores hold what a pass would make them hold now.</param>
/// <param name="Contradictory">How many entities more than one row is — a pass keeps no edge for them.</param>
internal sealed record Verification(bool Agrees, int Contradictory);
