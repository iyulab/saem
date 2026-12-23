using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Saem.Contracts;
using Saem.Materialization.Cli;
using Saem.Ontology;
using Saem.Query;
using Xunit;

namespace Saem.Materialization.Tests;

/// <summary>
/// What a person is asked: mostly what the rule could not decide and on purpose not always, each pair once, with the
/// chance it had of being drawn on record before it is shown — and never why it was asked.
/// </summary>
public sealed class PairQuestionTests : IDisposable
{
    private const string Secret = "first-secret-of-at-least-24-chars";

    private static readonly DateTimeOffset Now = new(2026, 12, 23, 6, 0, 0, TimeSpan.Zero);

    private static readonly MaterializeOptions Run = new(
        "ontology.json", "sources.json", "g-plant", new Uri("https://example.org/ontology/"), new Uri("http://plant.test/"), null, null);

    private static readonly EntityIris Iris = new(new Uri("https://example.org/ontology/"));

    private static readonly Ontology.Ontology Plant = Of(IdentityDecision.Confirmed);

    private readonly FakeFormbase _formbase = new();

    private readonly Clock _clock = new(Now);

    public void Dispose() => _formbase.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Ontology.Ontology Of(IdentityDecision decision) => Ontology.Ontology.Create(
    [
        IdentityLinkerTests.Supplier, IdentityLinkerTests.Vendor, IdentityLinkerTests.Names with { NonMatchThreshold = 0, MatchThreshold = 4 }, IdentityLinkerTests.Same(decision),
    ]);

    private static PairCandidate Candidate(string first, bool undecided) => new("same_supplier", first, "v", "supplier-names", undecided ? 2 : 9) { Undecided = undecided };

    private static PairQuestion? Draw(
        double[] random, PairCandidate[]? candidates = null, PersonJudgment[]? judged = null, (string, string, string, string)[]? answers = null, PairQuestion[]? asked = null, DateTimeOffset? now = null)
    {
        var next = 0;
        return QuestionDraw.Draw(Plant, candidates ?? [], judged ?? [], answers ?? [], asked ?? [], "p-1", now ?? Now, () => random[next++]);
    }

    private static PairQuestion Asked(string first, QuestionState state, DateTimeOffset at) =>
        new("q-" + first, "same_supplier", first, "v", QuestionSource.Undecided, 1, 1, "p-1", at) { State = state, Said = state == QuestionState.Answered ? PairAnswer.Same : null, EndedAt = at };

    [Fact]
    public void Seven_in_ten_are_what_the_rule_could_not_decide_and_the_rest_are_not()
    {
        PairCandidate[] candidates = [Candidate("a", true), Candidate("b", false)];
        PersonJudgment[] judged = [new("same_supplier", "c", "v", true, "p-9", Now)];
        (string, string, string, string)[] answers = [("same_supplier", "d", "v", "p-1")];
        PairQuestion[] asked = [Asked("d", QuestionState.Answered, Now.AddDays(-8))];
        PairCandidate[] all = [.. candidates, Candidate("d", true)];

        string At(double r) => Draw([r, 0], all, judged, answers, asked)!.DrawnFrom.ToString();

        Assert.Equal("Undecided", At(0.69));
        Assert.Equal("Matched", At(0.71));
        Assert.Equal("Matched", At(0.89));
        Assert.Equal("Judged", At(0.92));
        Assert.Equal("Repeated", At(0.97));
        Assert.Equal(0.70, Draw([0, 0], all, judged, answers, asked)!.Share, 9);
    }

    [Fact]
    public void Pairs_that_are_not_there_leave_their_share_to_the_others_and_the_record_says_so()
    {
        var question = Draw([0.99, 0.99], [Candidate("a", true), Candidate("b", true), Candidate("c", false)])!;

        Assert.Equal((QuestionSource.Matched, Math.Round(0.2 / 0.9, 9), 1), (question.DrawnFrom, Math.Round(question.Share, 9), question.Among));
        Assert.Null(Draw([0, 0]));
    }

    [Fact]
    public void Those_with_the_fewest_answers_go_first_each_as_likely_as_the_next()
    {
        PairCandidate[] candidates = [Candidate("a", true), Candidate("b", true), Candidate("c", true)];
        (string, string, string, string)[] answers = [("same_supplier", "b", "v", "p-2")];

        Assert.Equal(("a", 2), (Draw([0, 0], candidates, answers: answers)!.First, Draw([0, 0], candidates, answers: answers)!.Among));
        Assert.Equal("c", Draw([0, 0.5], candidates, answers: answers)!.First);
    }

    /// <summary>Answered or passed over, a pair is done with; one the person could not see comes back after a week, since what they may see changes.</summary>
    [Theory]
    [InlineData(QuestionState.Skipped, 400, false)]
    [InlineData(QuestionState.Unseen, 6, false)]
    [InlineData(QuestionState.Unseen, 7, true)]
    [InlineData(QuestionState.Unread, 0, false)]
    [InlineData(QuestionState.Unread, 1, true)]
    public void A_pair_put_to_a_person_is_not_put_again_unless_they_never_saw_it(QuestionState state, int days, bool again)
    {
        var drawn = Draw([0, 0], [Candidate("a", true)], asked: [Asked("a", state, Now.AddDays(-days))]);

        Assert.Equal(again, drawn is not null);
    }

    [Fact]
    public void An_answered_pair_is_asked_once_more_a_week_later_and_then_no_more()
    {
        (string, string, string, string)[] answers = [("same_supplier", "a", "v", "p-1")];
        var once = Asked("a", QuestionState.Answered, Now.AddDays(-8));

        Assert.Null(Draw([0, 0], [Candidate("a", true)], answers: answers, asked: [Asked("a", QuestionState.Answered, Now.AddDays(-6))]));
        Assert.Equal(QuestionSource.Repeated, Draw([0, 0], [Candidate("a", true)], answers: answers, asked: [once])!.DrawnFrom);
        Assert.Null(Draw([0, 0], [Candidate("a", true)], answers: answers, asked: [once, once with { Id = "again" }]));
        // A pair the person answered outside of a question was not asked, so it is neither fresh nor repeated.
        Assert.Null(Draw([0, 0], [Candidate("a", true)], answers: answers));
    }

    [Fact]
    public void Nobody_is_asked_what_they_judged_themselves_or_what_an_identity_the_rule_settles_joined()
    {
        PersonJudgment mine = new("same_supplier", "v", "a", true, "p-1", Now);

        Assert.Null(Draw([0, 0], judged: [mine]));
        Assert.NotNull(Draw([0, 0], judged: [mine with { JudgedBy = "p-2" }]));
        Assert.Null(QuestionDraw.Draw(Of(IdentityDecision.Automatic), [], [mine with { JudgedBy = "p-2" }], [], [], "p-1", Now, () => 0));
    }

    private FormbaseIdentityStore Store() => new("g-plant", _formbase.Client, time: _clock);

    private async Task FillAsync(params (string Supplier, string Vendor, double Score)[] pairs) => await Store().ReplaceAsync(
        Plant,
        pairs.Select(p => (First: Iris.For("Supplier", p.Supplier), Second: Iris.For("Vendor", p.Vendor), p.Score))
            .Select(p => new IdentityCluster("same_supplier", [p.First, p.Second]) { Grounds = [new IdentityGround(p.First, p.Second, "supplier-names", p.Score)] })
            .ToAsyncEnumerable(),
        Ct);

    [Fact]
    public async Task A_question_is_on_record_before_it_is_answered_and_the_answer_is_counted_beside_the_pair()
    {
        await FillAsync(("S-1", "V-1", 2));

        var question = await Store().NextQuestionAsync(Plant, "p-1", () => 0, Ct);
        var held = Assert.Single(await Store().QuestionsAsync(Ct));
        var same = await Store().NextQuestionAsync(Plant, "p-1", () => 0, Ct);

        Assert.Equal((question, QuestionState.Open, 1), (held, held.State, held.Among));
        Assert.Equal(question!.Id, same!.Id);
        // Someone else's question is not theirs to answer.
        Assert.Null(await Store().EndQuestionAsync(Plant, question.Id, "p-2", QuestionState.Answered, PairAnswer.Same, Ct));
        Assert.True(await Store().EndQuestionAsync(Plant, question.Id, "p-1", QuestionState.Answered, PairAnswer.Different, Ct));
        Assert.False(await Store().EndQuestionAsync(Plant, question.Id, "p-1", QuestionState.Answered, PairAnswer.Same, Ct));
        Assert.Equal(new AnswerTally(0, 1, 0), Assert.Single(await Store().CandidatesAsync(Plant, Ct)).Answers);
        Assert.Equal((QuestionState.Answered, PairAnswer.Different, Now), Assert.Single(await Store().QuestionsAsync(Ct)) is var q ? (q.State, q.Said!.Value, q.EndedAt!.Value) : default);
        Assert.Null(await Store().NextQuestionAsync(Plant, "p-1", () => 0, Ct));
    }

    [Fact]
    public async Task A_pair_passed_over_is_counted_as_no_answer_and_a_question_leaves_with_its_identity()
    {
        await FillAsync(("S-1", "V-1", 2));
        var question = await Store().NextQuestionAsync(Plant, "p-1", () => 0, Ct);

        await Store().EndQuestionAsync(Plant, question!.Id, "p-1", QuestionState.Skipped, cancellationToken: Ct);

        Assert.Equal(AnswerTally.None, Assert.Single(await Store().CandidatesAsync(Plant, Ct)).Answers);
        await Store().ReplaceAsync(Ontology.Ontology.Create([.. Plant.EntityTypes.Values]), AsyncEnumerable.Empty<IdentityCluster>(), Ct);
        Assert.Empty(await Store().QuestionsAsync(Ct));
    }

    /// <summary>Over HTTP, while a job runs: a person answering does not wait for a pass, and is told no more than which two records.</summary>
    [Fact]
    public async Task Questions_are_served_while_a_job_runs_and_say_only_which_records_they_are_about()
    {
        await FillAsync(("S-1", "V-1", 2));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var questions = new ExecutorQuestions(
            Run,
            _ => Task.FromResult(new GroupContext(Plant, new Dictionary<string, SourceOpener>(), new HttpClient(_formbase, disposeHandler: false) { BaseAddress = _formbase.Client.BaseAddress })),
            _clock,
            () => 0);
        await using WebApplication app = ExecutorHost.Build(
            new Uri("http://127.0.0.1:0"), [Secret],
            new Dictionary<string, JobWork> { ["wait"] = async (_, _, ct) => { await release.Task.WaitAsync(ct); return new JobOutcome(true); } },
            questions: questions);
        await app.StartAsync(Ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First() + "/") };
        using var bare = await http.PostAsJsonAsync("questions/next", new { requestedBy = "p-1" }, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, bare.StatusCode);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Secret);
        using var job = await http.PostAsJsonAsync("jobs", new { kind = "wait", requestedBy = "b-1" }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, job.StatusCode);

        using var next = await http.PostAsJsonAsync("questions/next", new { requestedBy = "p-1" }, Ct);
        var question = (await next.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("question");
        var id = question.GetProperty("id").GetString();

        Assert.Equal(["id", "identity", "records"], question.EnumerateObject().Select(m => m.Name));
        Assert.Equal(
            """[{"type":"Supplier","key":"S-1","compared":["name","bizNo"]},{"type":"Vendor","key":"V-1","compared":["name","regNo"]}]""",
            question.GetProperty("records").GetRawText());
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync($"questions/{id}/end", new { requestedBy = "p-1", how = "maybe" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync($"questions/{id}/end", new { requestedBy = "p-1", how = "same", why = "x" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsJsonAsync($"questions/{id}/end", new { requestedBy = "p-2", how = "same" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsJsonAsync($"questions/{id}/end", new { requestedBy = "p-1", how = "cannotTell" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync($"questions/{id}/end", new { requestedBy = "p-1", how = "same" }, Ct)).StatusCode);
        using var none = await http.PostAsJsonAsync("questions/next", new { requestedBy = "p-1" }, Ct);
        Assert.Equal("""{"question":null}""", await none.Content.ReadAsStringAsync(Ct));
        // What a builder sees of the executor's jobs says nothing of who was asked what.
        Assert.DoesNotContain("p-1", await http.GetStringAsync("jobs", Ct), StringComparison.Ordinal);
        release.SetResult();
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
