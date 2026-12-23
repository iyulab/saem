using Saem.Contracts;

namespace Saem.Materialization;

/// <summary>Which pairs a question was drawn from. It is kept with the question and never told to the person asked.</summary>
public enum QuestionSource
{
    /// <summary>Pairs the rule could not decide: they score between its two thresholds.</summary>
    Undecided,

    /// <summary>Pairs the rule scored a match. Asked so that what the rule is sure of and wrong about is found at all.</summary>
    Matched,

    /// <summary>Pairs someone else has judged: the answer is known, so what people's answers are worth can be read.</summary>
    Judged,

    /// <summary>Pairs the person answered a while ago, asked once more: how far a person agrees with themselves.</summary>
    Repeated,
}

/// <summary>Where a question stands.</summary>
public enum QuestionState
{
    /// <summary>Asked, and not ended.</summary>
    Open,

    /// <summary>The person said same, different or cannot tell.</summary>
    Answered,

    /// <summary>The person passed it over. It is not an answer, and is not counted as one.</summary>
    Skipped,

    /// <summary>The person may not see both records, so it was never shown to them.</summary>
    Unseen,

    /// <summary>Whether the person may see the records could not be read, so it was never shown to them.</summary>
    Unread,
}

/// <summary>
/// One pair asked of one person: are the two one thing? <see cref="Share"/> and <see cref="Among"/> are filed before the
/// question is shown, since what the answers say of the rule can only be read by how each pair came to be asked.
/// </summary>
/// <param name="Id">The question's id.</param>
/// <param name="Identity">The identity, as the ontology names it.</param>
/// <param name="First">One entity's IRI.</param>
/// <param name="Second">The other's.</param>
/// <param name="DrawnFrom">Which pairs it was drawn from.</param>
/// <param name="Share">How likely that draw was to be from those pairs.</param>
/// <param name="Among">How many of those pairs it was drawn among, each as likely: the pair's own chance was <see cref="Share"/> ÷ <see cref="Among"/>.</param>
/// <param name="AskedOf">An opaque id of the person — never a name.</param>
/// <param name="AskedAt">When it was drawn.</param>
public sealed record PairQuestion(string Id, string Identity, string First, string Second, QuestionSource DrawnFrom, double Share, int Among, string AskedOf, DateTimeOffset AskedAt)
{
    /// <summary>Where it stands.</summary>
    public QuestionState State { get; init; }

    /// <summary>What the person said, of an answered one.</summary>
    public PairAnswer? Said { get; init; }

    /// <summary>When it was answered, passed over or withdrawn.</summary>
    public DateTimeOffset? EndedAt { get; init; }
}

/// <summary>
/// Draws the next pair to ask a person about, among the pairs of identities a person settles. Mostly it is a pair the rule
/// could not decide, and on purpose not always: asked only those, people never see what the rule is sure of and wrong
/// about. Within the pairs drawn from, those with the fewest answers go first, each as likely as the next.
/// </summary>
public static class QuestionDraw
{
    /// <summary>How long after a person answered a pair it may be asked of them once more, and how long a pair they could not see is left.</summary>
    public static readonly TimeSpan Again = TimeSpan.FromDays(7);

    /// <summary>How long a pair whose records could not be read is left.</summary>
    public static readonly TimeSpan Unread = TimeSpan.FromDays(1);

    /// <summary>How often each kind of pair is drawn. What has no pair to give leaves its share to the others in proportion.</summary>
    public static IReadOnlyDictionary<QuestionSource, double> Shares { get; } = new Dictionary<QuestionSource, double>
    {
        [QuestionSource.Undecided] = 0.70,
        [QuestionSource.Matched] = 0.20,
        [QuestionSource.Judged] = 0.05,
        [QuestionSource.Repeated] = 0.05,
    };

    /// <summary>The next question for <paramref name="person"/>, without an id; null when nothing is left to ask them.</summary>
    /// <param name="ontology">The declarations in force.</param>
    /// <param name="candidates">The pairs no one has judged.</param>
    /// <param name="judgments">The pairs people have judged.</param>
    /// <param name="answers">Whose answers are kept to which pair, asked as a question or not.</param>
    /// <param name="asked">Every question asked so far.</param>
    /// <param name="person">Whom it is for.</param>
    /// <param name="now">When it is drawn.</param>
    /// <param name="random">A number from 0 up to 1, afresh each time.</param>
    public static PairQuestion? Draw(
        Ontology.Ontology ontology,
        IReadOnlyList<PairCandidate> candidates,
        IReadOnlyList<PersonJudgment> judgments,
        IReadOnlyList<(string Identity, string First, string Second, string By)> answers,
        IReadOnlyList<PairQuestion> asked,
        string person,
        DateTimeOffset now,
        Func<double> random)
    {
        static PairKey Key(string identity, string first, string second)
        {
            var (a, b) = IdentityJudgments.Pair(first, second);
            return new(identity, a, b);
        }

        var settled = ontology.Identities.Values.Where(i => i.Decision == IdentityDecision.Confirmed).Select(i => i.Name).ToHashSet(StringComparer.Ordinal);
        var mine = asked.Where(q => q.AskedOf == person).ToLookup(q => Key(q.Identity, q.First, q.Second));
        var counts = answers.GroupBy(a => Key(a.Identity, a.First, a.Second)).ToDictionary(g => g.Key, g => g.Count());
        var answeredByMe = answers.Where(a => a.By == person).Select(a => Key(a.Identity, a.First, a.Second)).ToHashSet();
        var latest = judgments.Where(j => settled.Contains(j.Identity)).GroupBy(j => Key(j.Identity, j.First, j.Second)).Select(g => (g.Key, By: g.MaxBy(j => j.At)!.JudgedBy)).ToList();

        // One already put to the person is not put again: answered or passed over it is done with, and one they could not see is left a while.
        bool Fresh(PairKey pair) => !answeredByMe.Contains(pair) && mine[pair].All(q => q.State switch
        {
            QuestionState.Unseen => now - q.EndedAt >= Again,
            QuestionState.Unread => now - q.EndedAt >= Unread,
            _ => false,
        });

        var pairs = candidates.Select(c => (Pair: Key(c.Identity, c.First, c.Second), c.Undecided)).Where(c => Fresh(c.Pair)).ToList();
        var current = candidates.Select(c => Key(c.Identity, c.First, c.Second)).Concat(latest.Select(j => j.Key)).ToHashSet();
        var pools = new Dictionary<QuestionSource, List<PairKey>>
        {
            [QuestionSource.Undecided] = [.. pairs.Where(c => c.Undecided).Select(c => c.Pair).Distinct()],
            [QuestionSource.Matched] = [.. pairs.Where(c => !c.Undecided).Select(c => c.Pair).Distinct()],
            [QuestionSource.Judged] = [.. latest.Where(j => j.By != person && Fresh(j.Key)).Select(j => j.Key)],
            [QuestionSource.Repeated] = [.. mine
                .Where(g => current.Contains(g.Key)
                    && g.Count(q => q.State == QuestionState.Answered) == 1
                    && g.All(q => q.State is not (QuestionState.Skipped or QuestionState.Open) && now - q.EndedAt >= Again))
                .Select(g => g.Key)],
        };

        var open = Shares.Where(s => pools[s.Key].Count > 0).ToList();
        if (open.Count == 0)
        {
            return null;
        }

        var whole = open.Sum(s => s.Value);
        var at = random() * whole;
        var source = open[^1].Key;
        foreach (var (candidate, share) in open)
        {
            if (at < share)
            {
                source = candidate;
                break;
            }

            at -= share;
        }

        var fewest = pools[source].Min(p => counts.GetValueOrDefault(p));
        var among = pools[source].Where(p => counts.GetValueOrDefault(p) == fewest).OrderBy(p => p.Identity, StringComparer.Ordinal).ThenBy(p => p.First, StringComparer.Ordinal).ThenBy(p => p.Second, StringComparer.Ordinal).ToList();
        var drawn = among[Math.Min((int)(random() * among.Count), among.Count - 1)];
        return new PairQuestion("", drawn.Identity, drawn.First, drawn.Second, source, Shares[source] / whole, among.Count, person, now);
    }

    private readonly record struct PairKey(string Identity, string First, string Second);
}
