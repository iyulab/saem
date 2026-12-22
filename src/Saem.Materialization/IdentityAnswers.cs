namespace Saem.Materialization;

/// <summary>What a person asked whether two entities are one thing may say.</summary>
public enum PairAnswer
{
    /// <summary>They are one thing.</summary>
    Same,

    /// <summary>They are two.</summary>
    Different,

    /// <summary>What the person could see does not say which — an answer, not a missing one: it says the pair is hard, or its records are thin.</summary>
    CannotTell,
}

/// <summary>
/// What one person said of one pair, asked whether the two are one thing. An answer settles nothing: it is kept for whoever
/// judges the pair (<see cref="PersonJudgment"/>), one per person and pair, beside what the others said.
/// </summary>
/// <param name="Identity">The identity, as the ontology names it.</param>
/// <param name="First">One entity's IRI.</param>
/// <param name="Second">The other's.</param>
/// <param name="Said">What the person said.</param>
/// <param name="AnsweredBy">An opaque id of the person — never a name.</param>
/// <param name="At">When the person answered.</param>
public sealed record PersonAnswer(string Identity, string First, string Second, PairAnswer Said, string AnsweredBy, DateTimeOffset At);

/// <summary>How many people said what of a pair. Who said it is not told.</summary>
/// <param name="Same">How many said one thing.</param>
/// <param name="Different">How many said two.</param>
/// <param name="CannotTell">How many could not tell.</param>
public sealed record AnswerTally(int Same, int Different, int CannotTell)
{
    /// <summary>No one was asked, or no one answered.</summary>
    public static AnswerTally None { get; } = new(0, 0, 0);
}
