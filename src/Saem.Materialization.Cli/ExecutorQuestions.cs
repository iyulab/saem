using Microsoft.AspNetCore.Http;
using Saem.Ontology;
using Saem.Query;

namespace Saem.Materialization.Cli;

/// <summary>
/// The questions a group's executor puts to people: one pair at a time, whether the two are one thing. It reads and writes
/// only the group's store. Whether the person may see the two records is not its to say — it reads as the group — so the
/// caller asks that as the person, and ends the question as <c>unseen</c> without showing it when they may not. Which pairs
/// a question was drawn from is not told to the caller: a person who knew would answer to it.
/// </summary>
internal sealed class ExecutorQuestions(MaterializeOptions run, OpenGroup open, TimeProvider? time = null, Func<double>? random = null) : IDisposable
{
    // One at a time: two draws at once for one person would each find none open.
    private readonly SemaphoreSlim _turn = new(1, 1);

    private readonly Func<double> _random = random ?? Random.Shared.NextDouble;

    private readonly EntityIris _iris = new(run.BaseIri);

    public void Dispose() => _turn.Dispose();

    /// <summary>The questions of the group <paramref name="run"/> is told, its catalog read from the file it names each time.</summary>
    public static ExecutorQuestions ForFiles(MaterializeOptions run, Func<string, string?> environment) => new(run, ExecutorJobs.Files(run, environment));

    /// <summary>How a question ends, as a request names it.</summary>
    private static readonly Dictionary<string, (QuestionState State, PairAnswer? Said)> Endings = new(StringComparer.Ordinal)
    {
        ["same"] = (QuestionState.Answered, PairAnswer.Same),
        ["different"] = (QuestionState.Answered, PairAnswer.Different),
        ["cannotTell"] = (QuestionState.Answered, PairAnswer.CannotTell),
        ["skip"] = (QuestionState.Skipped, null),
        ["unseen"] = (QuestionState.Unseen, null),
        ["unread"] = (QuestionState.Unread, null),
    };

    public Task<IResult> NextAsync(string person, CancellationToken cancellationToken) => InTurnAsync(async (group, store) =>
    {
        while (await store.NextQuestionAsync(group.Ontology, person, _random, cancellationToken).ConfigureAwait(false) is { } question)
        {
            var identity = group.Ontology.Identities[question.Identity];
            if (Records(group.Ontology, identity, question) is { } records)
            {
                return Results.Json(new { question = new { question.Id, question.Identity, records } });
            }

            // Asked under declarations that have changed since: neither record is one the identity is about any more.
            await store.EndQuestionAsync(group.Ontology, question.Id, person, QuestionState.Unread, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return Results.Json(new { question = (object?)null });
    }, cancellationToken);

    public async Task<IResult> EndAsync(string id, string person, string? how, CancellationToken cancellationToken)
    {
        if (how is null || !Endings.TryGetValue(how, out var ending))
        {
            return Results.BadRequest(new { error = $"how is one of: {string.Join(", ", Endings.Keys)}." });
        }

        return await InTurnAsync(
            async (group, store) => await store.EndQuestionAsync(group.Ontology, id, person, ending.State, ending.Said, cancellationToken).ConfigureAwait(false) switch
            {
                null => Results.NotFound(),
                false => Results.Json(new { error = "The question has ended." }, statusCode: StatusCodes.Status409Conflict),
                true => Results.Json(new { id }),
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The two records by type and key, each with the fields the identity compares — names, and no value.</summary>
    private object[]? Records(Ontology.Ontology ontology, IdentityDeclaration identity, PairQuestion question)
    {
        IReadOnlyList<(string First, string Second)> compared = identity.Linkage is { } linkage
            ? [.. ontology.Linkages[linkage].Compare.Select(c => (c.First, c.Second))]
            : [.. (identity.Match ?? []).Select(m => (m.First, m.Second))];
        string[] firstFields = [.. compared.Select(c => c.First).Distinct(StringComparer.Ordinal)];
        string[] secondFields = [.. compared.Select(c => c.Second).Distinct(StringComparer.Ordinal)];

        object[]? Of(string first, string second) =>
            _iris.KeyOf(ontology.EntityTypes[identity.First], first) is { } a && _iris.KeyOf(ontology.EntityTypes[identity.Second], second) is { } b
                ? [new { type = identity.First, key = a, compared = firstFields }, new { type = identity.Second, key = b, compared = secondFields }]
                : null;
        return Of(question.First, question.Second) ?? Of(question.Second, question.First);
    }

    private async Task<IResult> InTurnAsync(Func<GroupContext, FormbaseIdentityStore, Task<IResult>> serve, CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var group = await open(cancellationToken).ConfigureAwait(false);
            return await serve(group, new FormbaseIdentityStore(run.Group, group.Store, run.StoreNamespace, time)).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }
}
