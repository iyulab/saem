using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Eyu.Core.Linkage;
using Eyu.Core.Records;
using Saem.Contracts;
using Saem.Ontology;
using Saem.Query;

namespace Saem.Materialization;

/// <summary>
/// What an identity by a linkage rule was fitted to: how often each compared field agrees on pairs that are one thing
/// and on pairs that are two (Fellegi–Sunter m and u), fitted once over every entity the group's account reads.
/// Kept in the group's store and handed to every pass, so a pass scores the same pair the same way however few rows
/// changed — fitted again each pass, the scores would drift with what happens to be read and the canonical ids with
/// them. The parameters are counts over the group's records, never a value any record holds.
/// </summary>
/// <param name="Identity">The identity, as the ontology names it.</param>
/// <param name="Rule">
/// Which declarations the fit stands for — a hash of the identity and its linkage rule. A pass scores only with a fit
/// whose rule is the one declared now: the parameters are per compared field, so a rule changed since is a fit of
/// something else.
/// </param>
/// <param name="Parameters">The fitted parameters.</param>
/// <param name="Records">How many entities the fit read, of both types.</param>
/// <param name="FittedAt">When the fit ran.</param>
public sealed record LinkageFit(string Identity, string Rule, FieldLinkageParameters Parameters, int Records, DateTimeOffset FittedAt)
{
    /// <summary>How many pairs the fit compared, a pair two blocks reach counted once for each; null on a fit read back from a store, which keeps the parameters only.</summary>
    public long? Pairs { get; init; }

    /// <summary>
    /// The compared fields whose agreement among pairs that are one thing the blocks' pairs could not show — every block names
    /// them, so every scored pair agrees there, or a block leaves them free alone, and one field cannot tell a match that
    /// disagrees from two things: taken as <see cref="IdentityLinker.AssumedAgreement"/>.
    /// Null on a fit read back from a store.
    /// </summary>
    public IReadOnlyList<string>? Assumed { get; init; }
}

/// <summary>Why an identity by a linkage rule was left out of a pass.</summary>
/// <param name="Identity">The identity, as the ontology names it.</param>
/// <param name="Reason">Why, in a sentence that names no entity.</param>
public sealed record LinkageSkip(string Identity, string Reason);

/// <summary>How many pairs one pass scored for an identity by a linkage rule, and how many of them the rule could not decide.</summary>
/// <param name="Identity">The identity, as the ontology names it.</param>
/// <param name="Scored">How many pairs were scored: every pair, or those the rule's blocks reach.</param>
/// <param name="Undecided">How many scored between the thresholds: joined to nothing by an identity the rule settles, a person's to judge otherwise.</param>
public sealed record ScoredPairs(string Identity, int Scored, int Undecided);

/// <summary>
/// Scores the identities that name a linkage rule: reads both types whole with the group's account, the
/// compared columns only, and asks Eyu's Fellegi–Sunter linkage which pairs are one thing — never two rows of one type
/// when the identity joins two, since a type's rows are told apart by their keys. Fitting (<see cref="FitAsync"/>) and
/// scoring (<see cref="ScoreAsync"/>) are separate: a pass scores with the parameters a fit kept, and leaves out an
/// identity with none.
/// <para>
/// What a pass gives depends on who settles the identity. One the rule settles (<c>automatic</c>) is the clusters the
/// pairs scored a match join, each with those pairs as its grounds; a pair between the thresholds joins nothing. One a
/// person settles (<c>confirmed</c>) is every pair scored a match or undecided, each a candidate of its own for that
/// person — no pair is one thing until a person says so (<see cref="IdentityJudgments"/>).
/// </para>
/// <para>
/// Without blocks (<see cref="LinkageDeclaration.Blocks"/>) every pair of the two types is compared, so the cost grows with
/// the product of their sizes. Past <see cref="MaxPairs"/> nothing is compared and the reason says so — with blocks or
/// without, before the first pair rather than by running out of memory.
/// </para>
/// </summary>
public sealed class IdentityLinker(Ontology.Ontology ontology, EntityIris iris)
{
    /// <summary>
    /// How often a true pair is taken to agree on a field the blocks' pairs cannot show it for (<see cref="LinkageFit.Assumed"/>).
    /// </summary>
    public const double AssumedAgreement = 0.9;

    private const int NonMatchSample = 100_000;

    /// <summary>The most pairs one identity's fit or pass compares, twenty million unless set: about what one run holds in memory.</summary>
    public long MaxPairs { get; init; } = 20_000_000;

    /// <summary>Fits <paramref name="identity"/>'s rule to what the sessions read.</summary>
    /// <exception cref="ArgumentException">The identity is not declared, or names no linkage rule.</exception>
    /// <exception cref="InvalidOperationException">
    /// No pair could be compared: fewer than two entities, none of each type, or none any block reaches — or there are more
    /// than <see cref="MaxPairs"/>.
    /// </exception>
    public async Task<LinkageFit> FitAsync(ISourceSessions sessions, string identity, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        var (declared, rule) = Linked(identity);
        var records = await ReadAsync(sessions, declared, rule, null, cancellationToken).ConfigureAwait(false);
        if (TooMany(rule, records) is { } reason)
        {
            throw new InvalidOperationException($"'{declared.Name}' cannot be fitted: {reason}.");
        }

        if (rule.Blocks is not null)
        {
            return FitBlocked(rule, records) is { } blocked
                ? new LinkageFit(declared.Name, RuleOf(declared, rule), blocked.Parameters, records.All.Count, now) { Pairs = blocked.Pairs, Assumed = blocked.Assumed }
                : throw new InvalidOperationException($"'{declared.Name}' has no pair to fit on: no block of its rule reaches an entity on both sides of the identity.");
        }

        var analysis = LinkagePipeline.Analyze(records.All, [], Options(rule), cannotLink: records.CannotLink);
        return analysis.Parameters is { } fitted
            ? new LinkageFit(declared.Name, RuleOf(declared, rule), fitted, records.All.Count, now) { Pairs = analysis.PairLinkages.Count, Assumed = [] }
            : throw new InvalidOperationException($"'{declared.Name}' has no pair to fit on: it needs entities on both sides of the identity.");
    }

    /// <summary>
    /// The parameters of a rule with blocks. Blocked pairs are chosen for agreeing, so neither rate can be read off them as
    /// off every pair: how often two different things agree is counted over pairs drawn from all of them, blocked or not, and how often
    /// one thing's two entities do is fitted block by block, each on the fields it does not name — its own
    /// always agree there — and averaged over the blocks by the matches each found. A field no block could fit keeps <see cref="AssumedAgreement"/>.
    /// </summary>
    private static (FieldLinkageParameters Parameters, long Pairs, IReadOnlyList<string> Assumed)? FitBlocked(LinkageDeclaration rule, Records records)
    {
        var options = Options(rule);
        var nonMatch = NonMatchAgreement(records, options);
        if (nonMatch.Count == 0)
        {
            return null;
        }

        var any = FieldLinkageParameters.FromNonMatchAgreement(nonMatch, AssumedAgreement, 0.5);
        var byId = records.All.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var found = new Dictionary<string, (double[] Sum, double Weight)>(StringComparer.Ordinal);
        var (pairs, matches) = (0L, 0.0);
        var statuses = new List<EstimationStatus>();
        foreach (var block in options.BlockingRules!)
        {
            var reached = LinkagePipeline.Analyze(records.All, [], any, options with { BlockingRules = [block] }, cannotLink: records.CannotLink).PairLinkages;
            pairs += reached.Count;
            var vectors = reached
                .Select(p => (IReadOnlyDictionary<string, FieldAgreementLevel>)FieldComparator.Compare(byId[p.RecordIdA], byId[p.RecordIdB], options)
                    .Where(f => !block.Contains(f.Key) && nonMatch.ContainsKey(f.Key)).ToDictionary(StringComparer.Ordinal))
                .Where(v => v.Count > 0)
                .ToList();
            if (vectors.Count == 0 || nonMatch.Keys.Count(f => !block.Contains(f)) < 2)
            {
                continue;
            }

            var fitted = FellegiSunterEstimator.Estimate(vectors, options.MaxIterations, options.ConvergenceTolerance, nonMatch);
            statuses.Add(fitted.Status);
            if (fitted.Status == EstimationStatus.HeuristicDefault)
            {
                continue;
            }

            var weight = fitted.MatchPrior * vectors.Count;
            matches += weight;
            foreach (var (field, levels) in fitted.MLevelProbabilities.Where(m => vectors.Any(v => v.ContainsKey(m.Key))))
            {
                var (sum, total) = found.TryGetValue(field, out var so) ? so : (new double[levels.Count], 0);
                found[field] = ([.. sum.Zip(levels, (s, l) => s + weight * l)], total + weight);
            }
        }

        if (pairs == 0)
        {
            return null;
        }

        var fittedStatus = found.Count == 0 ? EstimationStatus.HeuristicDefault
            : statuses.All(s => s is EstimationStatus.Converged or EstimationStatus.HeuristicDefault) ? EstimationStatus.Converged
            : statuses.First(s => s is not (EstimationStatus.Converged or EstimationStatus.HeuristicDefault));
        var parameters = new FieldLinkageParameters(
            nonMatch.ToDictionary(
                u => u.Key,
                u => found.TryGetValue(u.Key, out var m) ? [.. m.Sum.Select(s => s / m.Weight)] : any.MLevelProbabilities[u.Key],
                StringComparer.Ordinal),
            nonMatch,
            found.Count == 0 ? 0.5 : Math.Clamp(matches / pairs, 1e-9, 1 - 1e-9),
            fittedStatus);
        return (parameters, pairs, [.. nonMatch.Keys.Where(f => !found.ContainsKey(f)).Order(StringComparer.Ordinal)]);
    }

    /// <summary>
    /// How often each compared field reaches each agreement level on pairs drawn from all an identity could join — nearly all of them two
    /// things — each level counted half a pair more than was seen, so a rate is never nought. The draw is the same for the same records.
    /// </summary>
    private static Dictionary<string, IReadOnlyList<double>> NonMatchAgreement(Records records, LinkageOptions options)
    {
        var (first, second) = (records.First, records.Within ? records.First : records.Second);
        var counts = new Dictionary<string, double[]>(StringComparer.Ordinal);
        void Count(RawRecord a, RawRecord b)
        {
            foreach (var (field, level) in FieldComparator.Compare(a, b, options))
            {
                if (!counts.TryGetValue(field, out var byLevel))
                {
                    counts[field] = byLevel = new double[level.Count];
                    Array.Fill(byLevel, 0.5);
                }

                byLevel[level.Rank]++;
            }
        }

        if (records.Pairs <= NonMatchSample)
        {
            for (var i = 0; i < first.Count; i++)
            {
                for (var j = records.Within ? i + 1 : 0; j < second.Count; j++)
                {
                    Count(first[i], second[j]);
                }
            }
        }
        else
        {
            var random = new Random(0);
            for (var drawn = 0; drawn < NonMatchSample; drawn++)
            {
                var i = random.Next(first.Count);
                var j = random.Next(records.Within ? second.Count - 1 : second.Count);
                Count(first[i], second[records.Within && j >= i ? j + 1 : j]);
            }
        }

        return counts.ToDictionary(c => c.Key, c => (IReadOnlyList<double>)[.. c.Value.Select(n => n / c.Value.Sum())], StringComparer.Ordinal);
    }

    /// <summary>Why this rule would compare more pairs than <see cref="MaxPairs"/>, or null when it would not.</summary>
    private string? TooMany(LinkageDeclaration rule, Records records)
    {
        if (rule.Blocks is not { } blocks)
        {
            return records.Pairs <= MaxPairs ? null
                : string.Create(CultureInfo.InvariantCulture, $"its rule scores every pair, {records.Pairs:N0} of them, over the {MaxPairs:N0} one run compares — declare blocks on '{rule.Name}'");
        }

        // Counted by value before a pair is made. A pair two blocks reach counts twice, so this errs on the side of refusing.
        var reached = 0L;
        foreach (var block in blocks)
        {
            string? Value(RawRecord record)
            {
                var values = block.Select(p => record.Fields[Label(p.First, p.Second)]?.Trim().Normalize(NormalizationForm.FormKC).ToUpperInvariant()).ToList();
                return values.Any(string.IsNullOrEmpty) ? null : string.Join('\u0000', values);
            }

            var first = records.First.Select(Value).OfType<string>().CountBy(v => v, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal);
            reached += records.Within
                ? first.Values.Sum(n => (long)n * (n - 1) / 2)
                : records.Second.Select(Value).OfType<string>().Sum(v => (long)first.GetValueOrDefault(v));
        }

        return reached <= MaxPairs ? null
            : string.Create(CultureInfo.InvariantCulture, $"the blocks of '{rule.Name}' reach {reached:N0} pairs, over the {MaxPairs:N0} one run compares — name a narrower block");
    }

    /// <summary>
    /// The clusters (or, for an identity a person settles, the candidate pairs) of every identity by a linkage rule,
    /// identity by identity in name order, scored with <paramref name="fits"/>. An identity whose fit is missing or was
    /// made for another rule gives nothing and is told to <paramref name="skipped"/>.
    /// </summary>
    public IAsyncEnumerable<IdentityCluster> ScoreAsync(
        ISourceSessions sessions,
        IReadOnlyDictionary<string, LinkageFit> fits,
        Action<LinkageSkip>? skipped = null,
        CancellationToken cancellationToken = default) =>
        ScoreAsync(sessions, fits, skipped, null, null, cancellationToken);

    /// <summary>
    /// The clusters of every identity by a linkage rule, as <see cref="ScoreAsync(ISourceSessions, IReadOnlyDictionary{string, LinkageFit}, Action{LinkageSkip}?, CancellationToken)"/>
    /// scores them; <paramref name="read"/> is told the IRI of every entity whose row was read for an identity that was scored, and
    /// <paramref name="scored"/>, per identity, how many pairs were scored and how many were left between the thresholds — nothing else says so.
    /// </summary>
    public async IAsyncEnumerable<IdentityCluster> ScoreAsync(
        ISourceSessions sessions,
        IReadOnlyDictionary<string, LinkageFit> fits,
        Action<LinkageSkip>? skipped,
        Action<string>? read,
        Action<ScoredPairs>? scored = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(fits);

        foreach (var identity in ontology.Identities.Values.Where(i => i.Linkage is not null).OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            var rule = ontology.Linkages[identity.Linkage!];
            if (!fits.TryGetValue(identity.Name, out var fit))
            {
                skipped?.Invoke(new LinkageSkip(identity.Name, "no fit is kept for it — run the fit first"));
                continue;
            }

            if (fit.Rule != RuleOf(identity, rule))
            {
                skipped?.Invoke(new LinkageSkip(identity.Name, "its fit was made for a rule declared otherwise — fit it again"));
                continue;
            }

            var records = await ReadAsync(sessions, identity, rule, read, cancellationToken).ConfigureAwait(false);
            if (TooMany(rule, records) is { } reason)
            {
                skipped?.Invoke(new LinkageSkip(identity.Name, reason));
                continue;
            }

            var analysis = LinkagePipeline.Analyze(records.All, [], fit.Parameters, Options(rule), cannotLink: records.CannotLink);
            scored?.Invoke(new ScoredPairs(identity.Name, analysis.PairLinkages.Count, analysis.PairLinkages.Count(p => p.Classification == LinkageClassification.GrayZone)));

            foreach (var cluster in Clusters(identity, rule, analysis.PairLinkages))
            {
                yield return cluster;
            }
        }
    }

    /// <summary>
    /// Which declarations a fit stands for: a hash of the identity's types and its rule, as declared. Who settles the
    /// identity is left out — the parameters do not depend on it.
    /// </summary>
    public static string RuleOf(IdentityDeclaration identity, LinkageDeclaration rule)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(rule);
        var stated = JsonSerializer.SerializeToUtf8Bytes<IReadOnlyList<Declaration>>(
            [identity with { Decision = IdentityDecision.Automatic }, rule], OntologyJson.Default.IReadOnlyListDeclaration);
        return Convert.ToHexStringLower(SHA256.HashData(stated))[..16];
    }

    private static IEnumerable<IdentityCluster> Clusters(IdentityDeclaration identity, LinkageDeclaration rule, IReadOnlyList<PairLinkage> pairs)
    {
        static IdentityGround Ground(LinkageDeclaration rule, PairLinkage pair)
        {
            var (first, second) = IdentityJudgments.Pair(pair.RecordIdA, pair.RecordIdB);
            return new IdentityGround(first, second, rule.Name, pair.LogLikelihoodRatio);
        }

        if (identity.Decision == IdentityDecision.Confirmed)
        {
            return pairs
                .Where(p => p.Classification != LinkageClassification.NonMatch)
                .Select(p => Ground(rule, p))
                .Select(g => new IdentityCluster(identity.Name, [g.First, g.Second]) { Grounds = [g] })
                .OrderBy(c => c.Members[0], StringComparer.Ordinal)
                .ThenBy(c => c.Members[1], StringComparer.Ordinal);
        }

        // The pairs a rule scored a match are what it states; the things are what those pairs join, and nothing more.
        var matched = pairs.Where(p => p.Classification == LinkageClassification.Match).Select(p => Ground(rule, p)).ToList();
        var parent = new Dictionary<string, string>(StringComparer.Ordinal);
        string Find(string x) => !parent.TryGetValue(x, out var p) ? parent[x] = x : p == x ? x : parent[x] = Find(p);
        foreach (var ground in matched)
        {
            var (a, b) = (Find(ground.First), Find(ground.Second));
            if (a != b)
            {
                parent[string.CompareOrdinal(a, b) < 0 ? b : a] = string.CompareOrdinal(a, b) < 0 ? a : b;
            }
        }

        return matched
            .GroupBy(g => Find(g.First), StringComparer.Ordinal)
            .Select(g => new IdentityCluster(
                identity.Name,
                [.. g.SelectMany(p => new[] { p.First, p.Second }).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)])
            {
                Grounds = [.. g.OrderBy(p => p.First, StringComparer.Ordinal).ThenBy(p => p.Second, StringComparer.Ordinal)],
            })
            .OrderBy(c => c.Members[0], StringComparer.Ordinal);
    }

    private (IdentityDeclaration Identity, LinkageDeclaration Rule) Linked(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!ontology.Identities.TryGetValue(name, out var identity))
        {
            throw new ArgumentException($"'{name}' is not a declared identity.", nameof(name));
        }

        return identity.Linkage is { } linkage
            ? (identity, ontology.Linkages[linkage])
            : throw new ArgumentException($"'{name}' tells what is one thing by a field match, not a linkage rule; it has nothing to fit.", nameof(name));
    }

    /// <summary>
    /// The entities of both types as Eyu records: each named by its IRI, its fields the rule's comparisons — the first
    /// type's value of a pair's first field and the second type's of its second, under one name per pair, so the two
    /// are compared. Within one type, a pair compares a field with itself (the ontology refuses otherwise).
    /// </summary>
    private async Task<Records> ReadAsync(
        ISourceSessions sessions, IdentityDeclaration identity, LinkageDeclaration rule, Action<string>? read, CancellationToken cancellationToken)
    {
        var first = ontology.EntityTypes[identity.First];
        var second = ontology.EntityTypes[identity.Second];
        var within = ReferenceEquals(first, second);
        var sides = new List<(EntityTypeDeclaration Type, Func<LinkageComparison, string> Field)> { (first, c => c.First) };
        if (!within)
        {
            sides.Add((second, c => c.Second));
        }

        var records = new List<RawRecord>();
        var sideOf = new Dictionary<string, int>(StringComparer.Ordinal);
        var opened = new Dictionary<string, ISourceSession>(StringComparer.Ordinal);
        try
        {
            for (var side = 0; side < sides.Count; side++)
            {
                var (type, field) = sides[side];
                if (!opened.TryGetValue(type.System, out var session))
                {
                    session = await sessions.OpenAsync(type.System, cancellationToken).ConfigureAwait(false);
                    opened.Add(type.System, session);
                }

                var columns = rule.Compare.Select(c => type.Fields[field(c)]).Distinct(StringComparer.Ordinal).ToList();
                await foreach (var row in session.ScanAsync(type.Table, type.Key, columns, cancellationToken).ConfigureAwait(false))
                {
                    var iri = iris.For(type.Name, type.Normalize(row.Key).Text);
                    read?.Invoke(iri);
                    if (!sideOf.TryAdd(iri, side))
                    {
                        continue;
                    }

                    records.Add(new RawRecord(iri, rule.Compare.ToDictionary(Label, c => Text(row.Values[type.Fields[field(c)]]), StringComparer.Ordinal)));
                }
            }
        }
        finally
        {
            foreach (var session in opened.Values)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }

        return new Records(records, sideOf, within);
    }

    /// <summary>What was read for one identity: every entity, and which of its two types each is of.</summary>
    private sealed class Records(List<RawRecord> all, Dictionary<string, int> sideOf, bool within)
    {
        public List<RawRecord> All { get; } = all;

        public bool Within { get; } = within;

        public List<RawRecord> First { get; } = [.. all.Where(r => sideOf[r.Id] == 0)];

        public List<RawRecord> Second { get; } = [.. all.Where(r => sideOf[r.Id] == 1)];

        /// <summary>How many pairs the identity could join, blocks aside.</summary>
        public long Pairs => Within ? (long)All.Count * (All.Count - 1) / 2 : (long)First.Count * Second.Count;

        /// <summary>Two rows of one type are two entities — their keys say so — when the identity joins two types.</summary>
        public bool CannotLink(RawRecord a, RawRecord b) => !Within && sideOf[a.Id] == sideOf[b.Id];
    }

    /// <summary>The scores <paramref name="identity"/>'s rule decides at — or <see langword="null"/> when it is matched by equal values and has none.</summary>
    internal static (double NonMatch, double Match)? ThresholdsOf(Ontology.Ontology ontology, string identity) =>
        ontology.Identities[identity].Linkage is { } linkage ? ThresholdsOf(ontology.Linkages[linkage]) : null;

    private static (double NonMatch, double Match) ThresholdsOf(LinkageDeclaration rule) =>
        (rule.NonMatchThreshold ?? LinkageClassifier.DefaultNonMatchThreshold, rule.MatchThreshold ?? LinkageClassifier.DefaultMatchThreshold);

    private static LinkageOptions Options(LinkageDeclaration rule) => new(
        MatchThreshold: ThresholdsOf(rule).Match,
        NonMatchThreshold: ThresholdsOf(rule).NonMatch,
        FieldComparisons: rule.Compare.ToDictionary(Label, Comparison, StringComparer.Ordinal),
        BlockingRules: rule.Blocks?.Select(b => (IReadOnlyList<string>)[.. b.Select(p => Label(p.First, p.Second))]).ToList());

    private static string Label(LinkageComparison compared) => Label(compared.First, compared.Second);

    private static string Label(string first, string second) => first + "=" + second;

    private static FieldComparison Comparison(LinkageComparison compared)
    {
        double[] thresholds = [.. compared.Thresholds ?? []];
        return compared.Method switch
        {
            LinkageMethod.JaroWinkler => FieldComparison.JaroWinkler(thresholds),
            LinkageMethod.TokenJaccard => FieldComparison.TokenJaccard(thresholds[0], thresholds[1..]),
            LinkageMethod.MongeElkan => FieldComparison.MongeElkan(thresholds),
            _ => FieldComparison.Exact,
        };
    }

    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => value.GetString(),
        _ => value.GetRawText(),
    };
}
