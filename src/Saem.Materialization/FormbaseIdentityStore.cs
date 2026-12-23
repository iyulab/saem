using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Saem.Contracts;

namespace Saem.Materialization;

/// <summary>
/// Keeps what a group's identities found in that group's own Formbase, beside its edges, under
/// four form types of text fields — none a record's body could be written into:
/// <list type="bullet">
/// <item><see cref="CanonicalFormType"/> — one record per canonical id: the identity, the id and when it was issued.</item>
/// <item><see cref="MemberFormType"/> — the cross-references: one record per entity in a thing, naming its canonical id.</item>
/// <item><see cref="GroundFormType"/> — the grounds each was judged on: the rule, its score, the pair of entities, who
/// judged and in which pass. A ground names entities by their IRIs and holds no value any record holds.</item>
/// <item><see cref="FitFormType"/> — for an identity by a linkage rule, the fit its passes score with:
/// how often each compared field agrees on pairs that are one thing and on pairs that are two — rates over the group's
/// records, never a value one holds.</item>
/// </list>
/// <para>
/// A pass carries the canonical ids on (<see cref="IdentitySuccession"/>), then makes each form type hold exactly what
/// it gives, as the edge store does: a record held unchanged is not sent again, a changed one is sent as a correction,
/// one no longer given is retired.
/// </para>
/// <para>
/// A person's judgment of a pair (<see cref="JudgeAsync"/>) is a ground of its own, judged by that person, and wins over
/// the rule run again (<see cref="IdentityJudgments"/>): a pass keeps it, and makes things of the rule's clusters and
/// people's judgments together. An identity whose pairs a person settles (<c>confirmed</c>) has the rule's pairs as
/// candidates only — its grounds are filed, and a canonical id is issued once a person has said a pair is one.
/// </para>
/// <para>
/// A thing the pass did not find again, none of whose members the pass read at all, is not taken as gone on that read
/// alone (as an edge is not — <see cref="FormbaseEdgeStore.UnseenFormType"/>): a source read while it is being filled again
/// gives part of its table, and an id retired then is issued anew when the members come back. Given what the pass read
/// (<see cref="IdentityReading"/>), such a thing is marked unseen (<see cref="UnseenFormType"/>) and kept, with its
/// cross-references and grounds; the next pass retires it if it still reads none of its members, and takes the mark away if
/// the thing is found again. A thing some of whose members were read and found apart, of an identity left out or no longer
/// declared, or with a member of a type the identity no longer reads, goes at once.
/// </para>
/// <para>
/// The store names the group it is, as the edges beside it do (<see cref="GroupMark"/>): one that names another is neither
/// read nor written.
/// </para>
/// </summary>
/// <param name="group">The group the store is, as people's tokens name it in their <c>groups</c> claim.</param>
/// <param name="http">A client whose <see cref="HttpClient.BaseAddress"/> is the group's Formbase. The caller owns its lifetime.</param>
/// <param name="formbaseNamespace">The Formbase namespace to address, sent as <c>Formbase-Namespace</c>; omitted, the instance's own.</param>
/// <param name="time">The clock a pass's ids are issued and its grounds judged by; omitted, the system's.</param>
/// <param name="issue">Issues a new canonical id; omitted, a random one.</param>
public sealed class FormbaseIdentityStore(string group, HttpClient http, string? formbaseNamespace = null, TimeProvider? time = null, Func<string>? issue = null)
{
    /// <summary>The group the store is.</summary>
    public string Group { get; } = !string.IsNullOrWhiteSpace(group) ? group : throw new ArgumentException("A group store is some group's: name it.", nameof(group));

    /// <summary>The form type the canonical ids are filed under.</summary>
    public const string CanonicalFormType = "identities";

    /// <summary>The form type the cross-references are filed under.</summary>
    public const string MemberFormType = "identity_members";

    /// <summary>The form type the grounds are filed under.</summary>
    public const string GroundFormType = "identity_grounds";

    /// <summary>The form type a thing kept unseen is marked under, keyed by its canonical id.</summary>
    public const string UnseenFormType = "identity_unseen";

    /// <summary>The form type people's answers are filed under, one for each person and pair.</summary>
    public const string AnswerFormType = "identity_answers";

    /// <summary>The form type the questions put to people are filed under, one for each time a pair was asked.</summary>
    public const string QuestionFormType = "identity_questions";

    /// <summary>The form type the linkage fits are filed under.</summary>
    public const string FitFormType = "identity_fits";

    /// <summary>The rule a field match is judged by: equal values, scored 1.</summary>
    public const string MatchRule = "match";

    /// <summary>Who judged a ground when no person did.</summary>
    public const string RuleJudge = "rule";

    /// <summary>The rule a person's judgment is filed under: scored 1 when the person said the pair is one thing, 0 when two.</summary>
    public const string PersonRule = "person";

    private static readonly string[] CanonicalFields = ["identity", "canonical_id", "issued"];

    private static readonly string[] MemberFields = ["identity", "entity_iri", "canonical_id"];

    private static readonly string[] GroundFields = ["identity", "first_iri", "second_iri", "rule", "score", "judged_by", "generation"];

    private static readonly string[] UnseenFields = ["identity", "unseen_since"];

    private static readonly string[] AnswerFields = ["identity", "first_iri", "second_iri", "answer", "answered_by", "answered_at"];

    private static readonly string[] QuestionFields = ["identity", "first_iri", "second_iri", "drawn_from", "share", "among", "asked_of", "asked_at", "state", "answer", "ended_at"];

    private static readonly string[] FitFields = ["identity", "rule", "parameters", "records", "fitted_at"];

    private static readonly JsonSerializerOptions ParameterJson = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    private readonly Func<string> _issue = issue ?? (() => Guid.NewGuid().ToString("N"));

    private readonly FormbaseForms _forms = new(http, formbaseNamespace, message => new IdentityStoreException(message));

    private readonly GroupMark _mark = new(group, new FormbaseForms(http, formbaseNamespace, message => new IdentityStoreException(message)), message => new IdentityStoreException(message));

    /// <summary>
    /// Makes the store hold what <paramref name="clusters"/> say of the identities of <paramref name="ontology"/>,
    /// with the canonical ids carried on from what it held; an identity no longer declared leaves nothing behind.
    /// Every thing not found again is retired.
    /// </summary>
    public Task<IdentityWrite> ReplaceAsync(
        Ontology.Ontology ontology, IAsyncEnumerable<IdentityCluster> clusters, CancellationToken cancellationToken = default) =>
        ReplaceAsync(ontology, clusters, null, cancellationToken);

    /// <summary>
    /// Makes the store hold what <paramref name="clusters"/> say, as <see cref="ReplaceAsync(Ontology.Ontology, IAsyncEnumerable{IdentityCluster}, CancellationToken)"/>
    /// does — except that, given <paramref name="reading"/> (what the pass read to find the clusters), a thing none of whose
    /// members were read is kept unseen once before it is retired.
    /// </summary>
    public async Task<IdentityWrite> ReplaceAsync(
        Ontology.Ontology ontology, IAsyncEnumerable<IdentityCluster> clusters, IdentityReading? reading, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ontology);
        ArgumentNullException.ThrowIfNull(clusters);

        await _mark.OwnAsync(cancellationToken).ConfigureAwait(false);
        await _forms.DeclareAsync(CanonicalFormType, "saem_identities", CanonicalFields, cancellationToken).ConfigureAwait(false);
        await _forms.DeclareAsync(MemberFormType, "saem_identity_members", MemberFields, cancellationToken).ConfigureAwait(false);
        await _forms.DeclareAsync(GroundFormType, "saem_identity_grounds", GroundFields, cancellationToken).ConfigureAwait(false);
        var heldCanonical = await _forms.HeldAsync(CanonicalFormType, "", CanonicalFields, cancellationToken).ConfigureAwait(false);
        var heldMembers = await _forms.HeldAsync(MemberFormType, "", MemberFields, cancellationToken).ConfigureAwait(false);
        await _forms.DeclareAsync(UnseenFormType, "saem_identity_unseen", UnseenFields, cancellationToken).ConfigureAwait(false);
        var heldUnseen = await _forms.HeldAsync(UnseenFormType, "", UnseenFields, cancellationToken).ConfigureAwait(false);
        var heldGrounds = await _forms.HeldAsync(GroundFormType, "", GroundFields, cancellationToken).ConfigureAwait(false);

        var found = new Dictionary<string, List<IdentityCluster>>(StringComparer.Ordinal);
        await foreach (var cluster in clusters.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (!ontology.Identities.ContainsKey(cluster.Identity))
            {
                throw new IdentityStoreException($"A cluster of '{cluster.Identity}' was given, which is not a declared identity.");
            }

            if (!found.TryGetValue(cluster.Identity, out var list))
            {
                found.Add(cluster.Identity, list = []);
            }

            list.Add(cluster);
        }

        var now = _time.GetUtcNow();
        var generation = now.ToString("O", CultureInfo.InvariantCulture);
        var canonical = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var members = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var grounds = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var judgments = Judgments(ontology, heldGrounds);
        var unseen = new Dictionary<string, string[]>(StringComparer.Ordinal);
        int issued = 0, merged = 0;
        foreach (var identity in ontology.Identities.Values.OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            var given = found.GetValueOrDefault(identity.Name) ?? [];
            foreach (var (key, ground) in heldGrounds.Where(g => g.Value[0] == identity.Name && g.Value[3] == PersonRule))
            {
                grounds[key] = ground;
            }

            foreach (var cluster in given)
            {
                // A cluster of equal values pairs its first member with each other one — every pair is equal, and these name
                // each member once; a scored one carries the pairs that were scored.
                foreach (var pair in cluster.GroundsOrEqual())
                {
                    var key = $"{identity.Name} {pair.First} {pair.Second}";
                    string[] ground = [identity.Name, pair.First, pair.Second, pair.Rule, Score(pair.Score), RuleJudge, generation];

                    // A ground judged the same way before keeps the pass that first judged it.
                    grounds[key] = heldGrounds.TryGetValue(key, out var before) && before.AsSpan(0, 6).SequenceEqual(ground.AsSpan(0, 6)) ? before : ground;
                }
            }

            var held = HeldOf(identity.Name, heldCanonical, heldMembers);
            var things = IdentityJudgments.Apply(identity, given, judgments);
            var succession = IdentitySuccession.Succeed(held, things, now, _issue);
            var heldIds = held.ToDictionary(h => h.Id, StringComparer.Ordinal);
            var standingMembers = succession.Standing.SelectMany(t => t.Members).ToHashSet(StringComparer.Ordinal);
            issued += succession.Standing.Count(t => !heldIds.ContainsKey(t.Id));
            merged += succession.Retired.Count(id => heldIds[id].Members.Any(standingMembers.Contains));
            // A thing gone with none of its members read may have been read while its source was short: it stands once, marked.
            var kept = reading is null
                ? []
                : succession.Retired.Select(id => heldIds[id])
                    .Where(h => h.Members.Count > 0 && !h.Members.Any(standingMembers.Contains) && !heldUnseen.ContainsKey(h.Id))
                    .Where(h => reading.MayBeShort(identity, h.Members))
                    .ToList();
            foreach (var thing in succession.Standing.Concat(kept))
            {
                canonical[thing.Id] = [identity.Name, thing.Id, thing.Issued.ToString("O", CultureInfo.InvariantCulture)];
                foreach (var member in thing.Members)
                {
                    members[$"{identity.Name} {member}"] = [identity.Name, member, thing.Id];
                }
            }

            foreach (var thing in kept)
            {
                unseen[thing.Id] = [identity.Name, generation];
                var of = thing.Members.ToHashSet(StringComparer.Ordinal);
                foreach (var (key, ground) in heldGrounds.Where(g => g.Value[0] == identity.Name && of.Contains(g.Value[1]) && of.Contains(g.Value[2])))
                {
                    grounds.TryAdd(key, ground);
                }
            }
        }

        // A fit is kept only while its identity is one by a linkage rule: one dropped or turned to a field match leaves none.
        await _forms.DeclareAsync(FitFormType, "saem_identity_fits", FitFields, cancellationToken).ConfigureAwait(false);
        var heldFits = await _forms.HeldAsync(FitFormType, "", FitFields, cancellationToken).ConfigureAwait(false);
        var staleFits = heldFits.Keys.Where(k => !ontology.Identities.TryGetValue(k, out var i) || i.Linkage is null).Order(StringComparer.Ordinal).ToList();
        foreach (var stale in staleFits)
        {
            await _forms.RetireAsync(FitFormType, stale, "Retiring a linkage fit", cancellationToken).ConfigureAwait(false);
        }

        if (staleFits.Count > 0)
        {
            await _forms.ProjectAsync(FitFormType, "Projecting the linkage fits", cancellationToken).ConfigureAwait(false);
        }

        // What people said of an identity no longer declared leaves with it, and so does what they were asked.
        await _forms.DeclareAsync(AnswerFormType, "saem_identity_answers", AnswerFields, cancellationToken).ConfigureAwait(false);
        var staleAnswers = (await _forms.HeldAsync(AnswerFormType, "", AnswerFields, cancellationToken).ConfigureAwait(false))
            .Where(a => !ontology.Identities.ContainsKey(a.Value[0])).Select(a => a.Key).Order(StringComparer.Ordinal).ToList();
        foreach (var stale in staleAnswers)
        {
            await _forms.RetireAsync(AnswerFormType, stale, "Retiring an answer", cancellationToken).ConfigureAwait(false);
        }

        if (staleAnswers.Count > 0)
        {
            await _forms.ProjectAsync(AnswerFormType, "Projecting the answers", cancellationToken).ConfigureAwait(false);
        }

        await _forms.DeclareAsync(QuestionFormType, "saem_identity_questions", QuestionFields, cancellationToken).ConfigureAwait(false);
        var staleQuestions = (await _forms.HeldAsync(QuestionFormType, "", QuestionFields, cancellationToken).ConfigureAwait(false))
            .Where(q => !ontology.Identities.ContainsKey(q.Value[0])).Select(q => q.Key).Order(StringComparer.Ordinal).ToList();
        foreach (var stale in staleQuestions)
        {
            await _forms.RetireAsync(QuestionFormType, stale, "Retiring a question", cancellationToken).ConfigureAwait(false);
        }

        if (staleQuestions.Count > 0)
        {
            await _forms.ProjectAsync(QuestionFormType, "Projecting the questions", cancellationToken).ConfigureAwait(false);
        }

        var marking = unseen.Where(u => !heldUnseen.ContainsKey(u.Key)).OrderBy(u => u.Key, StringComparer.Ordinal).ToList();
        var unmarking = heldUnseen.Keys.Where(k => !unseen.ContainsKey(k)).Order(StringComparer.Ordinal).ToList();
        var write = new IdentityWrite(
            await MakeHoldAsync(CanonicalFormType, CanonicalFields, heldCanonical, canonical, "canonical id", cancellationToken).ConfigureAwait(false),
            await MakeHoldAsync(MemberFormType, MemberFields, heldMembers, members, "cross-reference", cancellationToken).ConfigureAwait(false),
            await MakeHoldAsync(GroundFormType, GroundFields, heldGrounds, grounds, "ground", cancellationToken).ConfigureAwait(false))
        {
            Issued = issued,
            Merged = merged,
            Unseen = marking.Count,
        };

        foreach (var (id, mark) in marking)
        {
            await _forms.FileAsync(UnseenFormType, id, UnseenFields, mark, "Marking an identified thing unseen", cancellationToken).ConfigureAwait(false);
        }

        foreach (var id in unmarking)
        {
            await _forms.RetireAsync(UnseenFormType, id, "Taking an unseen mark away", cancellationToken).ConfigureAwait(false);
        }

        if (marking.Count + unmarking.Count > 0)
        {
            await _forms.ProjectAsync(UnseenFormType, "Projecting the unseen marks", cancellationToken).ConfigureAwait(false);
        }

        return write;
    }

    /// <summary>
    /// Compares what the store holds with <paramref name="clusters"/> — what a pass would find now — and writes nothing.
    /// Canonical ids are issued, not derived, so a thing is compared by its members: held as found, found
    /// and not held, held with other members, or held and no longer found; grounds by the pair and how it was judged.
    /// Counts only — no entity is named.
    /// </summary>
    public async Task<IdentityComparison> CompareAsync(
        Ontology.Ontology ontology, IAsyncEnumerable<IdentityCluster> clusters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ontology);
        ArgumentNullException.ThrowIfNull(clusters);

        await _mark.RequireAsync(cancellationToken).ConfigureAwait(false);
        var skipped = 0;
        var heldCanonical = await _forms.HeldAsync(CanonicalFormType, "", CanonicalFields, cancellationToken, readOn: n => skipped += n).ConfigureAwait(false);
        var heldMembers = await _forms.HeldAsync(MemberFormType, "", MemberFields, cancellationToken, readOn: n => skipped += n).ConfigureAwait(false);
        var heldGrounds = await _forms.HeldAsync(GroundFormType, "", GroundFields, cancellationToken, readOn: n => skipped += n).ConfigureAwait(false);

        var found = new List<IdentityCluster>();
        await foreach (var cluster in clusters.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            found.Add(cluster);
        }

        // Things by "identity member member …", the members in order, as a pass would make them of the rule's clusters and
        // people's judgments; a held thing of an identity no longer declared is held and not given.
        static string Thing(string identity, IEnumerable<string> members) => identity + " " + string.Join(' ', members);
        var judgments = Judgments(ontology, heldGrounds);
        var things = ontology.Identities.Values
            .SelectMany(i => IdentityJudgments.Apply(i, [.. found.Where(c => c.Identity == i.Name)], judgments))
            .ToList();
        var givenThings = things.Select(c => Thing(c.Identity, c.Members)).ToHashSet(StringComparer.Ordinal);
        var heldThings = heldCanonical.Values.Select(c => c[0]).Distinct(StringComparer.Ordinal)
            .SelectMany(identity => HeldOf(identity, heldCanonical, heldMembers))
            .Select(h => (Key: Thing(h.Identity, h.Members), h.Identity, h.Members, h.Id))
            .ToList();
        var heldKeys = heldThings.Select(h => h.Key).ToHashSet(StringComparer.Ordinal);
        var heldMember = heldThings.SelectMany(h => h.Members.Select(m => h.Identity + " " + m)).ToHashSet(StringComparer.Ordinal);
        var givenMember = things.SelectMany(c => c.Members.Select(m => c.Identity + " " + m)).ToHashSet(StringComparer.Ordinal);

        var matching = givenThings.Count(heldKeys.Contains);
        var unmatched = things.Where(c => !heldKeys.Contains(Thing(c.Identity, c.Members))).ToList();
        var differing = unmatched.Count(c => c.Members.Any(m => heldMember.Contains(c.Identity + " " + m)));
        var extraThings = heldThings.Where(h => !givenThings.Contains(h.Key) && !h.Members.Any(m => givenMember.Contains(h.Identity + " " + m))).ToList();
        var marked = await _forms.HeldAsync(UnseenFormType, "", UnseenFields, cancellationToken).ConfigureAwait(false);

        var givenGrounds = found.Where(c => ontology.Identities.ContainsKey(c.Identity))
            .SelectMany(c => c.GroundsOrEqual().Select(pair => $"{c.Identity} {pair.First} {pair.Second}"))
            .Concat(heldGrounds.Where(g => g.Value[3] == PersonRule && ontology.Identities.ContainsKey(g.Value[0])).Select(g => g.Key))
            .ToHashSet(StringComparer.Ordinal);
        var groundsMissing = givenGrounds.Count(k => !heldGrounds.ContainsKey(k));
        var groundsExtra = heldGrounds.Keys.Count(k => !givenGrounds.Contains(k));

        return new IdentityComparison(matching, unmatched.Count - differing, differing, extraThings.Count, groundsMissing, groundsExtra, skipped)
        {
            ExtraUnseen = extraThings.Count(h => marked.ContainsKey(h.Id)),
        };
    }

    /// <summary>
    /// Files a person's judgment of a pair: a ground of its own, under <see cref="PersonRule"/> and the person's opaque id,
    /// that a pass keeps and takes over the rule's. A later judgment of the same pair corrects it. The things the store
    /// holds change on the next pass.
    /// </summary>
    /// <exception cref="IdentityStoreException">The identity is not declared, the pair is one entity, or the person is not named.</exception>
    public async Task JudgeAsync(Ontology.Ontology ontology, PersonJudgment judgment, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ontology);
        ArgumentNullException.ThrowIfNull(judgment);
        var (first, second) = PairOf(ontology, "A judgment", judgment.Identity, judgment.First, judgment.Second, judgment.JudgedBy);
        await _mark.OwnAsync(cancellationToken).ConfigureAwait(false);
        await _forms.DeclareAsync(GroundFormType, "saem_identity_grounds", GroundFields, cancellationToken).ConfigureAwait(false);
        await _forms.FileAsync(
            GroundFormType,
            $"{judgment.Identity} {first} {second} {PersonRule}",
            GroundFields,
            [judgment.Identity, first, second, PersonRule, judgment.Same ? "1" : "0", judgment.JudgedBy, judgment.At.ToString("O", CultureInfo.InvariantCulture)],
            "Filing a judgment",
            cancellationToken).ConfigureAwait(false);
        await _forms.ProjectAsync(GroundFormType, "Projecting the grounds", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Files what a person said of a pair, under the person's opaque id. It settles nothing — neither the things the store
    /// holds nor what a pass makes of them change by it, and the pair still awaits a judgment; it is counted beside the pair
    /// (<see cref="CandidatesAsync"/>) for whoever judges it. The same person's later answer to the same pair corrects it.
    /// </summary>
    /// <exception cref="IdentityStoreException">The identity is not declared, the pair is one entity, or the person is not named.</exception>
    public async Task AnswerAsync(Ontology.Ontology ontology, PersonAnswer answer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ontology);
        ArgumentNullException.ThrowIfNull(answer);
        var (first, second) = PairOf(ontology, "An answer", answer.Identity, answer.First, answer.Second, answer.AnsweredBy);
        await _mark.OwnAsync(cancellationToken).ConfigureAwait(false);
        await _forms.DeclareAsync(AnswerFormType, "saem_identity_answers", AnswerFields, cancellationToken).ConfigureAwait(false);
        await _forms.FileAsync(
            AnswerFormType,
            $"{answer.Identity} {first} {second} {answer.AnsweredBy}",
            AnswerFields,
            [answer.Identity, first, second, answer.Said.ToString(), answer.AnsweredBy, answer.At.ToString("O", CultureInfo.InvariantCulture)],
            "Filing an answer",
            cancellationToken).ConfigureAwait(false);
        await _forms.ProjectAsync(AnswerFormType, "Projecting the answers", cancellationToken).ConfigureAwait(false);
    }

    private static (string First, string Second) PairOf(Ontology.Ontology ontology, string what, string identity, string first, string second, string by)
    {
        if (!ontology.Identities.ContainsKey(identity))
        {
            throw new IdentityStoreException($"'{identity}' is not a declared identity.");
        }

        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second) || first == second)
        {
            throw new IdentityStoreException($"{what} is of two entities, each named by its IRI.");
        }

        return string.IsNullOrWhiteSpace(by)
            ? throw new IdentityStoreException($"{what} names whose it is, by an opaque id.")
            : IdentityJudgments.Pair(first, second);
    }

    /// <summary>
    /// The pairs a person is yet to judge: for each identity a person settles ("confirmed"), the pairs its rule found that
    /// no one has judged — the ones the rule is least sure of first: those whose score lies nearest the middle of the rule's
    /// two thresholds, so the undecided come before the matches. Each comes with how many people said what of it.
    /// Only IRIs, scores and counts — a ground holds no value any record holds.
    /// </summary>
    public async Task<IReadOnlyList<PairCandidate>> CandidatesAsync(Ontology.Ontology ontology, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ontology);

        await _mark.RequireAsync(cancellationToken).ConfigureAwait(false);
        await _forms.DeclareAsync(GroundFormType, "saem_identity_grounds", GroundFields, cancellationToken).ConfigureAwait(false);
        var held = await _forms.HeldAsync(GroundFormType, "", GroundFields, cancellationToken).ConfigureAwait(false);
        var judged = held.Values.Where(g => g[3] == PersonRule).Select(g => (g[0], IdentityJudgments.Pair(g[1], g[2]))).ToHashSet();
        await _forms.DeclareAsync(AnswerFormType, "saem_identity_answers", AnswerFields, cancellationToken).ConfigureAwait(false);
        var answers = (await _forms.HeldAsync(AnswerFormType, "", AnswerFields, cancellationToken).ConfigureAwait(false)).Values
            .GroupBy(a => (a[0], (a[1], a[2])))
            .ToDictionary(g => g.Key, g => new AnswerTally(
                g.Count(a => a[3] == nameof(PairAnswer.Same)), g.Count(a => a[3] == nameof(PairAnswer.Different)), g.Count(a => a[3] == nameof(PairAnswer.CannotTell))));

        // Equal values carry no score to be unsure by: they stand at one distance and fall to the order below.
        double Unsureness(PairCandidate c) => IdentityLinker.ThresholdsOf(ontology, c.Identity) is var (nonMatch, match) ? Math.Abs(c.Score - ((match + nonMatch) / 2)) : 0;
        return [.. held.Values
            .Where(g => g[3] != PersonRule
                && ontology.Identities.TryGetValue(g[0], out var identity) && identity.Decision == IdentityDecision.Confirmed
                && !judged.Contains((g[0], IdentityJudgments.Pair(g[1], g[2]))))
            .Select(g => new PairCandidate(g[0], g[1], g[2], g[3], double.Parse(g[4], CultureInfo.InvariantCulture))
            {
                Undecided = IdentityLinker.ThresholdsOf(ontology, g[0]) is var (_, match) && double.Parse(g[4], CultureInfo.InvariantCulture) < match,
                Answers = answers.GetValueOrDefault((g[0], IdentityJudgments.Pair(g[1], g[2])), AnswerTally.None),
            })
            .OrderBy(c => c.Identity, StringComparer.Ordinal)
            .ThenBy(Unsureness)
            .ThenBy(c => c.Score)
            .ThenBy(c => c.First, StringComparer.Ordinal)
            .ThenBy(c => c.Second, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The next question for <paramref name="person"/>: the one they were asked and have not ended, or a pair drawn by
    /// <see cref="QuestionDraw"/> — filed, with how likely it was to be drawn, before it is given back, so what was asked
    /// is on record whether or not it is answered. Null when there is nothing to ask them.
    /// </summary>
    /// <remarks>Two calls at once for one person may each draw; whoever serves people asks one at a time.</remarks>
    public async Task<PairQuestion?> NextQuestionAsync(Ontology.Ontology ontology, string person, Func<double> random, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ontology);
        ArgumentException.ThrowIfNullOrWhiteSpace(person);
        ArgumentNullException.ThrowIfNull(random);

        await _mark.OwnAsync(cancellationToken).ConfigureAwait(false);
        var asked = await QuestionsAsync(cancellationToken).ConfigureAwait(false);
        if (asked.Where(q => q.AskedOf == person && q.State == QuestionState.Open && ontology.Identities.ContainsKey(q.Identity)).MinBy(q => q.AskedAt) is { } open)
        {
            return open;
        }

        var candidates = await CandidatesAsync(ontology, cancellationToken).ConfigureAwait(false);
        var judged = Judgments(ontology, await _forms.HeldAsync(GroundFormType, "", GroundFields, cancellationToken).ConfigureAwait(false));
        var answers = (await _forms.HeldAsync(AnswerFormType, "", AnswerFields, cancellationToken).ConfigureAwait(false)).Values
            .Select(a => (Identity: a[0], First: a[1], Second: a[2], By: a[4])).ToList();
        if (QuestionDraw.Draw(ontology, candidates, judged, answers, asked, person, _time.GetUtcNow(), random) is not { } drawn)
        {
            return null;
        }

        var question = drawn with { Id = Guid.NewGuid().ToString("N") };
        await FileQuestionAsync(question, cancellationToken).ConfigureAwait(false);
        return question;
    }

    /// <summary>
    /// Ends a question <paramref name="person"/> was asked. An answer (<paramref name="said"/>) is kept beside the pair as
    /// <see cref="AnswerAsync"/> keeps one, and on the question too — so a pair asked twice keeps both answers.
    /// </summary>
    /// <returns>Whether it was open: false for one already ended, or null when the person was asked no such question.</returns>
    public async Task<bool?> EndQuestionAsync(
        Ontology.Ontology ontology, string id, string person, QuestionState state, PairAnswer? said = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ontology);
        ArgumentException.ThrowIfNullOrWhiteSpace(person);
        if (state == QuestionState.Open || (state == QuestionState.Answered) != (said is not null))
        {
            throw new ArgumentException("A question ends answered, with what was said, or in another way without it.", nameof(state));
        }

        await _mark.OwnAsync(cancellationToken).ConfigureAwait(false);
        var question = (await QuestionsAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(q => q.Id == id && q.AskedOf == person);
        if (question is null)
        {
            return null;
        }

        if (question.State != QuestionState.Open)
        {
            return false;
        }

        var now = _time.GetUtcNow();
        if (said is { } answer)
        {
            // The answer first: were the question ended and the answer lost, no one would be asked for it again.
            await AnswerAsync(ontology, new PersonAnswer(question.Identity, question.First, question.Second, answer, person, now), cancellationToken).ConfigureAwait(false);
        }

        await FileQuestionAsync(question with { State = state, Said = said, EndedAt = now }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Every question put to people, open and ended, with how likely each was to be drawn — what a reading of the answers is weighed by.</summary>
    public async Task<IReadOnlyList<PairQuestion>> QuestionsAsync(CancellationToken cancellationToken = default)
    {
        await _mark.RequireAsync(cancellationToken).ConfigureAwait(false);
        await _forms.DeclareAsync(QuestionFormType, "saem_identity_questions", QuestionFields, cancellationToken).ConfigureAwait(false);
        return [.. (await _forms.HeldAsync(QuestionFormType, "", QuestionFields, cancellationToken).ConfigureAwait(false))
            .Select(held => (held.Key, Value: held.Value))
            .Select(q => new PairQuestion(
                q.Key, q.Value[0], q.Value[1], q.Value[2],
                Enum.Parse<QuestionSource>(q.Value[3]), double.Parse(q.Value[4], CultureInfo.InvariantCulture), int.Parse(q.Value[5], CultureInfo.InvariantCulture),
                q.Value[6], At(q.Value[7]))
            {
                State = Enum.Parse<QuestionState>(q.Value[8]),
                Said = q.Value[9].Length > 0 ? Enum.Parse<PairAnswer>(q.Value[9]) : null,
                EndedAt = q.Value[10].Length > 0 ? At(q.Value[10]) : null,
            })
            .OrderBy(q => q.AskedAt)
            .ThenBy(q => q.Id, StringComparer.Ordinal)];

        static DateTimeOffset At(string text) => DateTimeOffset.ParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None);
    }

    private async Task FileQuestionAsync(PairQuestion q, CancellationToken cancellationToken)
    {
        await _forms.FileAsync(
            QuestionFormType,
            q.Id,
            QuestionFields,
            [
                q.Identity, q.First, q.Second, q.DrawnFrom.ToString(), q.Share.ToString("R", CultureInfo.InvariantCulture), q.Among.ToString(CultureInfo.InvariantCulture),
                q.AskedOf, q.AskedAt.ToString("O", CultureInfo.InvariantCulture), q.State.ToString(), q.Said?.ToString() ?? "", q.EndedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "",
            ],
            "Filing a question",
            cancellationToken).ConfigureAwait(false);
        await _forms.ProjectAsync(QuestionFormType, "Projecting the questions", cancellationToken).ConfigureAwait(false);
    }

    private static List<PersonJudgment> Judgments(Ontology.Ontology ontology, Dictionary<string, string[]> grounds) =>
        [.. grounds.Values
            .Where(g => g[3] == PersonRule && ontology.Identities.ContainsKey(g[0]))
            .Select(g => new PersonJudgment(
                g[0], g[1], g[2], g[4] == "1", g[5],
                DateTimeOffset.TryParseExact(g[6], "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                    ? at
                    : throw new IdentityStoreException($"A judgment of '{g[0]}' names its time as '{g[6]}', which is not a round-trip time.")))];

    /// <summary>The things each identity holds now, by canonical id, each with its members — every one of them, or a failure when a projection skipped documents.</summary>
    public async Task<IReadOnlyList<CanonicalIdentity>> ReadAsync(CancellationToken cancellationToken = default)
    {
        await _mark.RequireAsync(cancellationToken).ConfigureAwait(false);
        var heldCanonical = await _forms.HeldAsync(CanonicalFormType, "", CanonicalFields, cancellationToken).ConfigureAwait(false);
        var heldMembers = await _forms.HeldAsync(MemberFormType, "", MemberFields, cancellationToken).ConfigureAwait(false);
        return [.. heldCanonical.Values.Select(c => c[0]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .SelectMany(identity => HeldOf(identity, heldCanonical, heldMembers))];
    }

    /// <summary>
    /// The IRIs of the entities <paramref name="identity"/> holds to be the same thing as the one named <paramref name="iri"/> —
    /// the members of its canonical id, never that entity itself; none when the entity is in no thing. A member is filed only once its pair is settled as one (by the rule where the identity is
    /// <c>automatic</c> and no person said otherwise, by a person where it is <c>confirmed</c>), so the members are what may
    /// be said to be the same. A projection that skipped documents is read over the records that stand and reported, as the
    /// edge store's walk is: a member missing from a skipped document can only leave one out.
    /// </summary>
    public async Task<SameAs> SameAsAsync(string identity, string iri, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(identity);
        ArgumentException.ThrowIfNullOrEmpty(iri);
        await _mark.RequireAsync(cancellationToken).ConfigureAwait(false);
        var skipped = 0;
        var of = Filter(identity, "entity_iri", iri);
        var own = await _forms.HeldAsync(MemberFormType, of, MemberFields, cancellationToken, readOn: count => skipped = count).ConfigureAwait(false);
        if (own.Values.Select(m => m[2]).Distinct(StringComparer.Ordinal).ToList() is not [var canonicalId])
        {
            return own.Count == 0
                ? new SameAs([], skipped)
                : throw new IdentityStoreException($"'{iri}' is filed under more than one canonical id of '{identity}'; a pass files each entity under one.");
        }

        // The thing is read whole: its members are of both types and the caller keeps one, so a cut by count could leave out
        // members the caller would have counted. A thing is as large as the entities one value or one link ties together.
        var members = await _forms.HeldAsync(
            MemberFormType, Filter(identity, "canonical_id", canonicalId), MemberFields, cancellationToken, readOn: count => skipped = count).ConfigureAwait(false);
        return new SameAs([.. members.Values.Select(m => m[1]).Where(m => m != iri).Order(StringComparer.Ordinal)], skipped);
    }

    /// <summary>A score as the grounds hold it: the shortest text that reads back as the same number.</summary>
    private static string Score(double score) => score.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>
    /// Keeps <paramref name="fit"/> as the one its identity's passes score with, in place of any kept before. The next pass
    /// scores with it.
    /// </summary>
    /// <exception cref="IdentityStoreException">The identity is not one by a linkage rule, or the fit carries record values.</exception>
    public async Task KeepFitAsync(Ontology.Ontology ontology, LinkageFit fit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ontology);
        ArgumentNullException.ThrowIfNull(fit);
        if (!ontology.Identities.TryGetValue(fit.Identity, out var identity) || identity.Linkage is null)
        {
            throw new IdentityStoreException($"'{fit.Identity}' is not a declared identity by a linkage rule.");
        }

        // Value frequencies are shares of the values records hold: rates, but keyed by the values themselves.
        if (fit.Parameters.ValueFrequencies is not null)
        {
            throw new IdentityStoreException($"The fit of '{fit.Identity}' carries value frequencies, which name record values; a fit kept here holds rates only.");
        }

        await _mark.OwnAsync(cancellationToken).ConfigureAwait(false);
        await _forms.DeclareAsync(FitFormType, "saem_identity_fits", FitFields, cancellationToken).ConfigureAwait(false);
        await _forms.FileAsync(
            FitFormType,
            fit.Identity,
            FitFields,
            [fit.Identity, fit.Rule, JsonSerializer.Serialize(fit.Parameters, ParameterJson), fit.Records.ToString(CultureInfo.InvariantCulture), fit.FittedAt.ToString("O", CultureInfo.InvariantCulture)],
            "Filing a linkage fit",
            cancellationToken).ConfigureAwait(false);
        await _forms.ProjectAsync(FitFormType, "Projecting the linkage fits", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The fits kept for the identities by a linkage rule, by identity; none when nothing was ever fitted.</summary>
    public async Task<IReadOnlyDictionary<string, LinkageFit>> FitsAsync(CancellationToken cancellationToken = default)
    {
        await _mark.RequireAsync(cancellationToken).ConfigureAwait(false);
        await _forms.DeclareAsync(FitFormType, "saem_identity_fits", FitFields, cancellationToken).ConfigureAwait(false);
        var held = await _forms.HeldAsync(FitFormType, "", FitFields, cancellationToken).ConfigureAwait(false);
        return held.Values.ToDictionary(
            f => f[0],
            f => new LinkageFit(
                f[0],
                f[1],
                Parameters(f[0], f[2]),
                int.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out var records)
                    ? records
                    : throw new IdentityStoreException($"The fit of '{f[0]}' names its records as '{f[3]}', which is not a count."),
                DateTimeOffset.TryParseExact(f[4], "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                    ? at
                    : throw new IdentityStoreException($"The fit of '{f[0]}' names its time as '{f[4]}', which is not a round-trip time.")),
            StringComparer.Ordinal);
    }

    private static Eyu.Core.Linkage.FieldLinkageParameters Parameters(string identity, string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Eyu.Core.Linkage.FieldLinkageParameters>(json, ParameterJson)
                ?? throw new IdentityStoreException($"The fit of '{identity}' holds no parameters.");
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            throw new IdentityStoreException($"The fit of '{identity}' holds parameters that cannot be read: {e.Message}", e);
        }
    }

    private static string Filter(string identity, string field, string value) =>
        $"&filter={Uri.EscapeDataString("identity:" + identity)}&filter={Uri.EscapeDataString(field + ":" + value)}";

    private static List<CanonicalIdentity> HeldOf(string identity, Dictionary<string, string[]> canonical, Dictionary<string, string[]> members)
    {
        var byId = members.Values.Where(m => m[0] == identity).GroupBy(m => m[2], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(m => m[1]).Order(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
        return [.. canonical.Values.Where(c => c[0] == identity).OrderBy(c => c[1], StringComparer.Ordinal).Select(c => new CanonicalIdentity(
            identity,
            c[1],
            DateTimeOffset.TryParseExact(c[2], "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                ? at
                : throw new IdentityStoreException($"The canonical id '{c[1]}' names its issue as '{c[2]}', which is not a round-trip time."),
            byId.GetValueOrDefault(c[1]) ?? []))];
    }

    private async Task<RecordWrite> MakeHoldAsync(
        string formType, string[] fields, Dictionary<string, string[]> held, Dictionary<string, string[]> given, string what, CancellationToken cancellationToken)
    {
        int written = 0, unchanged = 0, retired = 0;
        foreach (var (key, values) in given.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (held.TryGetValue(key, out var current) && current.SequenceEqual(values))
            {
                unchanged++;
                continue;
            }

            await _forms.FileAsync(formType, key, fields, values, $"Filing a {what}", cancellationToken).ConfigureAwait(false);
            written++;
        }

        foreach (var key in held.Keys.Where(k => !given.ContainsKey(k)).Order(StringComparer.Ordinal))
        {
            await _forms.RetireAsync(formType, key, $"Retiring a {what}", cancellationToken).ConfigureAwait(false);
            retired++;
        }

        await _forms.ProjectAsync(formType, $"Projecting the {what}s", cancellationToken).ConfigureAwait(false);
        return new RecordWrite(written, unchanged, retired);
    }
}

/// <summary>What a pass did to one of the identity store's form types.</summary>
/// <param name="Written">Records sent — new ones, and corrections of held ones.</param>
/// <param name="Unchanged">Records the store already held as given, not sent again.</param>
/// <param name="Retired">Held records the pass did not give, taken out.</param>
public sealed record RecordWrite(int Written, int Unchanged, int Retired);

/// <summary>What an identity holds to be the same thing as one entity.</summary>
/// <param name="Members">The IRIs of the other entities in its thing.</param>
/// <param name="SkippedDocuments">How many documents the projection skipped, so members may be missing; 0 when it holds them all.</param>
public sealed record SameAs(IReadOnlyList<string> Members, int SkippedDocuments)
{
    /// <summary>Whether members may be missing.</summary>
    public bool Incomplete => SkippedDocuments > 0;
}

/// <summary>A pair an identity's rule found that no person has judged yet.</summary>
/// <param name="Identity">The identity.</param>
/// <param name="First">One entity's IRI.</param>
/// <param name="Second">The other's.</param>
/// <param name="Rule">How the pair was found.</param>
/// <param name="Score">How well the rule scored it (1 for equal values).</param>
public sealed record PairCandidate(string Identity, string First, string Second, string Rule, double Score)
{
    /// <summary>Whether the rule could not say: its score lies between the rule's thresholds. False for a pair scored a match, or found by equal values.</summary>
    public bool Undecided { get; init; }

    /// <summary>How many people said what of the pair.</summary>
    public AnswerTally Answers { get; init; } = AnswerTally.None;
}

/// <summary>What a pass did to the identity store.</summary>
/// <param name="Canonical">The canonical ids.</param>
/// <param name="Members">The cross-references.</param>
/// <param name="Grounds">The grounds.</param>
public sealed record IdentityWrite(RecordWrite Canonical, RecordWrite Members, RecordWrite Grounds)
{
    /// <summary>Canonical ids issued by this pass, for things found for the first time or split off.</summary>
    public int Issued { get; init; }

    /// <summary>Canonical ids retired because their thing merged into an older one.</summary>
    public int Merged { get; init; }

    /// <summary>
    /// Things not found again, none of whose members the pass read, kept and marked for the first time: the next pass retires
    /// each one it still reads no member of.
    /// </summary>
    public int Unseen { get; init; }
}

/// <summary>
/// What a pass read to find an identity's clusters, so the store can tell a thing whose members were read and found apart
/// (gone) from one none of whose members were read (perhaps read while its source was short).
/// </summary>
/// <param name="Entities">The IRIs of every entity whose row the pass read for an identity.</param>
/// <param name="LeftOut">The identities the pass did not read at all — a linkage rule with no fit, or a fit of another rule.</param>
/// <param name="Iris">How entities were named, to tell a member of a type the identity still reads.</param>
public sealed record IdentityReading(IReadOnlySet<string> Entities, IReadOnlySet<string> LeftOut, EntityIris Iris)
{
    /// <summary>
    /// Whether <paramref name="members"/>, of a thing of <paramref name="identity"/> the pass did not find again, may only have
    /// been missed: the identity was read, every member is of a type it reads, and none of them was read.
    /// </summary>
    public bool MayBeShort(Ontology.IdentityDeclaration identity, IReadOnlyList<string> members)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(members);
        return !LeftOut.Contains(identity.Name)
            && members.All(m => Iris.KeyOf(identity.First, m) is not null || Iris.KeyOf(identity.Second, m) is not null)
            && !members.Any(Entities.Contains);
    }
}

/// <summary>How the identity store compares with what a pass would find now.</summary>
/// <param name="Matching">Things held with exactly the members found.</param>
/// <param name="Missing">Things found that share no member with any held one.</param>
/// <param name="Differing">Things found that the store holds with other members — merged, split, or grown since.</param>
/// <param name="Extra">Things held that share no member with anything found.</param>
/// <param name="GroundsMissing">Pairs found that the store holds no ground for.</param>
/// <param name="GroundsExtra">Grounds held for pairs no longer found.</param>
/// <param name="SkippedDocuments">Documents the store's projections skipped.</param>
public sealed record IdentityComparison(int Matching, int Missing, int Differing, int Extra, int GroundsMissing, int GroundsExtra, int SkippedDocuments)
{
    /// <summary>The store holds what a pass would make it hold, up to the canonical ids, which a pass carries on.</summary>
    public bool Agrees => Missing == 0 && Differing == 0 && Extra == 0 && GroundsMissing == 0 && GroundsExtra == 0 && SkippedDocuments == 0;

    /// <summary>Of <see cref="Extra"/>, the things a pass has already kept unseen once: the next pass retires them if it reads none of their members.</summary>
    public int ExtraUnseen { get; init; }
}

/// <summary>The group's identity store refused a pass, or holds what saem did not write.</summary>
public sealed class IdentityStoreException : Exception
{
    public IdentityStoreException()
    {
    }

    public IdentityStoreException(string message)
        : base(message)
    {
    }

    public IdentityStoreException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
