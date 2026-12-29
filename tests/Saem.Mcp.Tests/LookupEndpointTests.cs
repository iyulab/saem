using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Saem.Contracts;
using Saem.Query;
using Xunit;

namespace Saem.Mcp.Tests;

/// <summary>The lookup over plain HTTP, for an application with no model: the same answer, checks and record as the tool gives.</summary>
public sealed class LookupEndpointTests
{
    private const string Ontology = """
        [
          { "kind": "entityType", "name": "WorkOrder", "system": "mes", "table": "work_orders", "key": "wo_no", "fields": { "status": "status", "item": "item_no" } },
          { "kind": "entityType", "name": "Item", "system": "mes", "table": "items", "key": "item_no", "fields": { "name": "name" } },
          { "kind": "relation", "name": "produces", "from": "WorkOrder", "via": "item", "to": "Item" }
        ]
        """;

    private const string Ask = """{ "start": { "type": "WorkOrder", "key": "WO-1" }, "path": ["produces"], "read": ["name"] }""";

    private static FakeLogins Logins() => new(
        new()
        {
            ["alice"] = new() { ["work_orders"] = [FakeLogins.Row("WO-1", ("status", "진행"), ("item_no", "I-1"))], ["items"] = [FakeLogins.Row("I-1", ("name", "베어링"))] },
            ["bob"] = new() { ["work_orders"] = [], ["items"] = [] },
        },
        failingPerson: "carol");

    private static async Task<(HttpResponseMessage Response, string Text)> AskAsync(TestServer server, string? token, string body)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(server.Endpoint, "/lookup")) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        return (response, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static string[] Interactions(TestServer server) => [.. server.Logs.Lines.Where(l => l.StartsWith("interaction ", StringComparison.Ordinal))];

    private static LookupFailed Failed(string text) => JsonSerializer.Deserialize(text, ContractJson.Default.LookupFailed)!;

    [Fact]
    public async Task The_answer_is_the_one_the_tool_gives_and_is_recorded_the_same_but_for_its_door()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync(Ontology, Logins(), new() { ["Saem:Audit:Ocsf"] = "true" });
        var token = TestServer.Token("alice", actor: "app");

        var (response, text) = await AskAsync(server, token, Ask);

        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            Assert.True(response.Headers.CacheControl?.NoStore);
        }

        Assert.Contains("베어링", text, StringComparison.Ordinal);
        var answer = Assert.IsType<Answered>(JsonSerializer.Deserialize(text, ContractJson.Default.LookupAnswer));
        Assert.Equal(new Viewer("alice", "app"), answer.AnsweredFor);
        Assert.Single(answer.Claims);

        await using var client = await server.ClientAsync(token, ct);
        var tool = await client.CallToolAsync("lookup", JsonSerializer.Deserialize<Dictionary<string, object?>>(Ask)!, cancellationToken: ct);
        static string Shape(JsonElement e) => string.Join(",", e.EnumerateObject().Select(m => m.Name));
        Assert.Equal(Shape(tool.StructuredContent!.Value), Shape(JsonElement.Parse(text)));

        var logged = Interactions(server);
        Assert.Equal(2, logged.Length);
        Assert.Contains("\"over\":\"http\"", logged[0], StringComparison.Ordinal);
        Assert.Contains("\"over\":\"mcp\"", logged[1], StringComparison.Ordinal);
        Assert.All(logged, l => Assert.Contains("\"outcome\":\"answered\"", l, StringComparison.Ordinal));
        Assert.Contains(server.Logs.Lines, l => l.Contains("\"svc_name\":\"http\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_the_person_cannot_see_is_a_refusal_and_a_refusal_is_an_answer()
    {
        await using var server = await TestServer.StartAsync(Ontology, Logins());

        var (response, text) = await AskAsync(server, TestServer.Token("bob"), Ask);

        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal(RefusalReason.NoVisibleResult, Assert.IsType<Refused>(JsonSerializer.Deserialize(text, ContractJson.Default.LookupAnswer)).Refusal.Reason);
    }

    [Fact]
    public async Task A_source_that_fails_is_an_http_error_that_names_the_system_and_the_step_and_nothing_of_its_own_words()
    {
        await using var server = await TestServer.StartAsync(Ontology, Logins());

        var (response, text) = await AskAsync(server, TestServer.Token("carol"), Ask);

        using (response)
        {
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        }

        var failed = Failed(text);
        Assert.Equal((LookupFailure.Source, "mes", 0), (failed.Reason, failed.System, failed.AtHop));
        Assert.Contains("\"reason\":\"source\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("db-host", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{ }")]
    [InlineData("""{ "start": { "type": "WorkOrder", "key": 1 }, "path": [], "read": ["status"] }""")]
    [InlineData("""{ "start": { "type": "WorkOrder", "key": "WO-1" }, "path": [], "read": ["secret-word"] }""")]
    [InlineData("""{ "start": { "type": "WorkOrder", "key": "WO-1" }, "path": [], "read": ["status"], "secret-word": 1 }""")]
    public async Task What_is_no_lookup_in_the_ontologys_terms_is_a_bad_request_and_is_recorded_without_the_callers_words(string body)
    {
        await using var server = await TestServer.StartAsync(Ontology, Logins());

        var (response, text) = await AskAsync(server, TestServer.Token("alice"), body);

        using (response)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        var failed = Failed(text);
        Assert.Equal((LookupFailure.Invalid, null, null), (failed.Reason, failed.System, failed.AtHop));
        Assert.DoesNotContain("atHop", text, StringComparison.Ordinal);
        var logged = Assert.Single(Interactions(server));
        Assert.Contains("\"outcome\":\"invalid\"", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-word", logged, StringComparison.Ordinal);
    }

    [Fact]
    public async Task It_asks_for_a_token_and_for_one_that_names_a_person_and_says_when_no_login_is_set_up()
    {
        await using var server = await TestServer.StartAsync(Ontology, Logins());

        using var none = (await AskAsync(server, null, Ask)).Response;
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);

        var (nobody, text) = await AskAsync(server, TestServer.Token(null), Ask);
        using (nobody)
        {
            Assert.Equal(HttpStatusCode.Forbidden, nobody.StatusCode);
        }

        Assert.Equal(LookupFailure.Unavailable, Failed(text).Reason);

        using var noLogin = (await AskAsync(server, TestServer.Token("dave"), Ask)).Response;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, noLogin.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lookup_stopped_at_its_deadline_or_left_by_its_caller_is_recorded_with_what_it_was_out_for(bool callerLeaves)
    {
        var ct = TestContext.Current.CancellationToken;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await TestServer.StartAsync(Ontology, new Silent(asked), new() { ["Saem:Lookup:Deadline"] = callerLeaves ? "00:01:00" : "00:00:00.300" });

        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(server.Endpoint, "/lookup")) { Content = new StringContent(Ask, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestServer.Token("alice"));
        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sent = http.SendAsync(request, leaving.Token);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
        if (callerLeaves)
        {
            await leaving.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sent);
        }
        else
        {
            using var response = await sent;
            Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
            Assert.Equal((LookupFailure.Deadline, "mes", 0), Failed(await response.Content.ReadAsStringAsync(ct)) is var f ? (f.Reason, f.System, f.AtHop) : default);
        }

        for (var waited = 0; Interactions(server).Length == 0 && waited < 200; waited++)
        {
            await Task.Delay(50, ct);
        }

        Assert.Contains(callerLeaves ? "\"errorType\":\"caller_left\"" : "\"errorType\":\"deadline\"", Assert.Single(Interactions(server)), StringComparison.Ordinal);
    }

    /// <summary>A source that is asked and never answers.</summary>
    private sealed class Silent(TaskCompletionSource asked) : ISourceLogins
    {
        public ISourceSessions SessionsFor(Person person, PresentedToken token, string lookupId) => new PersonSessions(new Dictionary<string, SourceOpener>
        {
            ["mes"] = async ct =>
            {
                asked.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException();
            },
        });
    }
}
