using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Saem.Admin.Tests;

/// <summary>
/// A person is asked about two records only where their token names the group and the MCP server shows them both, and is
/// told nothing of a question withheld. No role is needed to be asked, and none lets a person be asked elsewhere.
/// </summary>
public sealed class QuestionsApiTests
{
    private const string First = "00000000000000000000000000000001";
    private const string Second = "00000000000000000000000000000002";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Question(string id, string supplier) => new()
    {
        ["id"] = id,
        ["identity"] = "same_supplier",
        ["records"] = new JsonArray(
            new JsonObject { ["type"] = "Supplier", ["key"] = supplier, ["compared"] = new JsonArray("name") },
            new JsonObject { ["type"] = "Vendor", ["key"] = "V-1", ["compared"] = new JsonArray("title") }),
    };

    private static async Task<AdminServer> StartAsync(Executors executors, Lookups lookups) =>
        await AdminServer.StartAsync(configure: services => services.AddSingleton<IAdminExecutors>(executors).AddSingleton<IAdminLookups>(lookups));

    [Fact]
    public async Task A_member_without_any_role_is_asked_and_told_only_which_records()
    {
        var executors = new Executors(Question(First, "S-1"));
        var lookups = new Lookups();
        await using var server = await StartAsync(executors, lookups);
        var token = AdminServer.Token("pat", ["plant"]);
        using var pat = server.Client(token);

        using var response = await pat.PostAsync("api/questions/plant/next", null, Ct);
        var question = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("question");

        Assert.Equal(["id", "kind", "identity", "records", "answers"], question.EnumerateObject().Select(m => m.Name));
        Assert.Equal(["same", "different", "cannotTell", "skip"], question.GetProperty("answers").EnumerateArray().Select(a => a.GetString()!));
        // Both records were read as the person, by the fields the identity compares.
        Assert.Equal([(token, "Supplier/S-1/name"), (token, "Vendor/V-1/title")], lookups.Asked);
        Assert.Equal("pat", Assert.Single(executors.Requests).Body["requestedBy"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_question_about_a_record_the_person_may_not_see_is_withdrawn_and_nothing_is_said_of_it()
    {
        var executors = new Executors(Question(First, "S-hidden"), Question(Second, "S-2"));
        await using var server = await StartAsync(executors, new Lookups());
        using var pat = server.Client(AdminServer.Token("pat", ["plant"]));

        var body = await (await pat.PostAsync("api/questions/plant/next", null, Ct)).Content.ReadAsStringAsync(Ct);

        Assert.Contains(Second, body, StringComparison.Ordinal);
        Assert.DoesNotContain("S-hidden", body, StringComparison.Ordinal);
        Assert.Equal(["questions/next", $"questions/{First}/end", "questions/next"], executors.Requests.Select(r => r.Path));
        Assert.Equal("""{"requestedBy":"pat","how":"unseen"}""", executors.Requests[1].Body.ToJsonString());

        executors = new Executors(Question(First, "S-hidden"));
        await using var only = await StartAsync(executors, new Lookups());
        using var again = only.Client(AdminServer.Token("pat", ["plant"]));
        Assert.Equal("""{"question":null}""", await (await again.PostAsync("api/questions/plant/next", null, Ct)).Content.ReadAsStringAsync(Ct));
    }

    /// <summary>A server not reached leaves the question waiting; one that was reached and could not answer this pair lays it by, so the next is another.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lookup_that_fails_shows_no_question(bool reached)
    {
        var executors = new Executors(Question(First, "S-1"));
        await using var server = await StartAsync(executors, new Lookups { Fail = new LookupUnavailableException("no answer") { Reached = reached } });
        using var pat = server.Client(AdminServer.Token("pat", ["plant"]));

        using var response = await pat.PostAsync("api/questions/plant/next", null, Ct);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("S-1", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(reached ? ["next", "unread"] : ["next"], executors.Requests.Select(r => r.Body["how"]?.GetValue<string>() ?? "next"));
    }

    /// <summary>A group that is not theirs and one that is not there are answered alike — a builder's role changes neither.</summary>
    [Fact]
    public async Task Someone_outside_the_group_is_asked_nothing()
    {
        var executors = new Executors(Question(First, "S-1"));
        await using var server = await StartAsync(executors, new Lookups());
        using var outside = server.Client(AdminServer.Token("bob", ["ontology-builders", "sales"]));

        using var theirs = await outside.PostAsync("api/questions/plant/next", null, Ct);
        using var none = await outside.PostAsync("api/questions/sales/next", null, Ct);
        using var answer = await outside.PostAsJsonAsync($"api/questions/plant/{First}/answer", new { answer = "same" }, Ct);

        Assert.All([theirs, none, answer], r => Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode));
        static string Without(string body) => JsonNode.Parse(body)!.AsObject() is var o && o.Remove("traceId") ? o.ToJsonString() : body;
        Assert.Equal(Without(await theirs.Content.ReadAsStringAsync(Ct)), Without(await none.Content.ReadAsStringAsync(Ct)));
        Assert.Empty(executors.Requests);
    }

    [Theory]
    [InlineData(200, HttpStatusCode.NoContent)]
    [InlineData(404, HttpStatusCode.NotFound)]
    [InlineData(409, HttpStatusCode.Conflict)]
    [InlineData(503, HttpStatusCode.BadGateway)]
    public async Task An_answer_goes_to_the_executor_in_the_callers_name(int executorSays, HttpStatusCode told)
    {
        var executors = new Executors { EndStatus = executorSays };
        await using var server = await StartAsync(executors, new Lookups());
        using var pat = server.Client(AdminServer.Token("pat", ["plant"]));

        using var response = await pat.PostAsJsonAsync($"api/questions/plant/{First}/answer", new { answer = "cannotTell" }, Ct);

        Assert.Equal(told, response.StatusCode);
        var sent = Assert.Single(executors.Requests);
        Assert.Equal(($"questions/{First}/end", """{"requestedBy":"pat","how":"cannotTell"}"""), (sent.Path, sent.Body.ToJsonString()));
    }

    [Theory]
    [InlineData("""{"answer":"unseen"}""")]
    [InlineData("""{"answer":"same","requestedBy":"mallory"}""")]
    [InlineData("""{}""")]
    [InlineData("[]")]
    public async Task What_is_not_an_answer_is_refused(string body)
    {
        var executors = new Executors();
        await using var server = await StartAsync(executors, new Lookups());
        using var pat = server.Client(AdminServer.Token("pat", ["plant"]));

        using var response = await pat.PostAsync($"api/questions/plant/{First}/answer", new StringContent(body, System.Text.Encoding.UTF8, "application/json"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(executors.Requests);
    }

    private sealed class Executors(params JsonObject[] questions) : IAdminExecutors
    {
        private readonly Queue<JsonObject> _questions = new(questions);

        public List<(string Path, JsonNode Body)> Requests { get; } = [];

        public int EndStatus { get; init; } = 200;

        public IReadOnlyCollection<string> Groups => ["plant"];

        public Task<ExecutorReply> SendAsync(string group, HttpMethod method, string path, JsonNode? body, CancellationToken cancellationToken)
        {
            Requests.Add((path, body!));
            return Task.FromResult(path == "questions/next"
                ? new ExecutorReply(200, new JsonObject { ["question"] = _questions.TryDequeue(out var next) ? next : null })
                : new ExecutorReply(EndStatus, null));
        }
    }

    private sealed class Lookups : IAdminLookups
    {
        public List<(string Token, string Read)> Asked { get; } = [];

        public Exception? Fail { get; init; }

        public Task<JsonElement> LookupAsync(string presentedToken, JsonElement arguments, CancellationToken cancellationToken)
        {
            if (Fail is not null)
            {
                return Task.FromException<JsonElement>(Fail);
            }

            var start = arguments.GetProperty("start");
            var key = start.GetProperty("key").GetString();
            Asked.Add((presentedToken, $"{start.GetProperty("type").GetString()}/{key}/{arguments.GetProperty("read")[0].GetString()}"));
            return Task.FromResult(JsonSerializer.SerializeToElement(new { kind = key == "S-hidden" ? "refused" : "answered" }));
        }
    }
}
