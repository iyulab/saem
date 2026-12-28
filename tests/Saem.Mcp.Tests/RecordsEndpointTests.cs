using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Saem.Contracts;
using Saem.Query;
using Xunit;

namespace Saem.Mcp.Tests;

/// <summary>A listing over HTTP: every record of a type the person can see, whole or said not to be.</summary>
public sealed class RecordsEndpointTests
{
    private const string Ontology = """
        [
          { "kind": "entityType", "name": "WorkOrder", "system": "mes", "table": "work_orders", "key": "wo_no", "fields": { "status": "status", "qty": "qty" } }
        ]
        """;

    private static SourceRow Order(string no, string status, int? qty) => FakeLogins.Row(no, ("status", status), ("qty", qty));

    private static FakeLogins Logins(params SourceRow[] alices) => new(
        new() { ["alice"] = new() { ["work_orders"] = [.. alices] }, ["bob"] = new() { ["work_orders"] = [Order("WO-1", "진행", 5)] } }, failingPerson: "carol");

    private static readonly SourceRow[] Three = [Order("WO-1", "진행", 5), Order("WO-2", "완료", null), Order("WO-3", "진행", 7)];

    private static async Task<(HttpStatusCode Status, List<RecordsLine> Lines, string Text)> AskAsync(TestServer server, string? person, string body)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(server.Endpoint, "/records")) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (person is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestServer.Token(person, actor: "app"));
        }

        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return (response.StatusCode, [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonSerializer.Deserialize(l, ContractJson.Default.RecordsLine)!)], text);
    }

    private static string LastInteraction(TestServer server) => server.Logs.Lines.Last(l => l.StartsWith("interaction ", StringComparison.Ordinal));

    [Fact]
    public async Task A_listing_is_every_record_the_person_sees_between_a_start_and_an_end_that_counts_them()
    {
        await using var server = await TestServer.StartAsync(Ontology, Logins(Three));

        var (status, lines, text) = await AskAsync(server, "alice", """{ "type": "WorkOrder", "read": ["status", "qty"] }""");

        Assert.Equal(HttpStatusCode.OK, status);
        var start = Assert.IsType<RecordsStart>(lines[0]);
        Assert.Equal(("WorkOrder", "mes", "work_orders", new Viewer("alice", "app")), (start.Type, start.System, start.Table, start.AnsweredFor));
        Assert.NotNull(start.CatalogVersion);
        Assert.Null(start.VisibleTo);
        var records = lines[1..^1].Cast<ListedRecord>().ToList();
        Assert.Equal(["WO-1", "WO-2", "WO-3"], records.Select(r => r.Key.Text));
        Assert.Equal(["진행", "완료", "진행"], records.Select(r => r.Fields["status"].GetString()));
        Assert.Equal(JsonValueKind.Null, records[1].Fields["qty"].ValueKind);
        Assert.Equal(3, Assert.IsType<RecordsEnd>(lines[^1]).Records);
        Assert.Contains("진행", text, StringComparison.Ordinal);

        var logged = LastInteraction(server);
        Assert.Contains("\"operation\":\"records\"", logged, StringComparison.Ordinal);
        Assert.Contains("\"records\":3", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("WO-", logged, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_person_is_listed_what_they_see_and_one_shown_nothing_a_whole_listing_of_none()
    {
        await using var server = await TestServer.StartAsync(Ontology, Logins());

        Assert.Equal("WO-1", Assert.IsType<ListedRecord>(Assert.Single((await AskAsync(server, "bob", """{ "type": "WorkOrder", "read": [] }""")).Lines[1..^1])).Key.Text);
        var none = (await AskAsync(server, "alice", """{ "type": "WorkOrder", "read": [] }""")).Lines;
        Assert.Equal(2, none.Count);
        Assert.Equal(0, Assert.IsType<RecordsEnd>(none[1]).Records);
    }

    [Fact]
    public async Task Narrowed_by_a_field_it_lists_the_records_that_hold_the_value_and_the_log_names_the_field_only()
    {
        await using var server = await TestServer.StartAsync(Ontology, Logins(Three));

        var (_, lines, _) = await AskAsync(server, "alice", """{ "type": "WorkOrder", "read": ["qty"], "where": { "field": "status", "value": "진행" } }""");

        Assert.Equal(["WO-1", "WO-3"], lines.OfType<ListedRecord>().Select(r => r.Key.Text));
        Assert.Contains("\"where\":\"status\"", LastInteraction(server), StringComparison.Ordinal);
        Assert.DoesNotContain("진행", LastInteraction(server), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Narrowed_by_several_conditions_it_lists_the_records_that_meet_them_and_the_log_names_the_fields()
    {
        await using var server = await TestServer.StartAsync(Ontology, Logins(Three));

        var (_, lines, text) = await AskAsync(server, "alice", """
            { "type": "WorkOrder", "read": [], "where": { "any": [ { "field": "qty", "is": "empty" }, { "all": [ { "field": "status", "value": "진행" }, { "field": "qty", "is": "notEqual", "value": "5" } ] } ] } }
            """);

        Assert.Equal(["WO-2", "WO-3"], lines.OfType<ListedRecord>().Select(r => r.Key.Text));
        Assert.Equal(2, Assert.IsType<RecordsEnd>(lines[^1]).Records);
        Assert.DoesNotContain("qty", text, StringComparison.Ordinal);
        Assert.Contains("\"where\":\"qty, status\"", LastInteraction(server), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "field": "status" }""")]
    [InlineData("""{ "field": "status", "is": "empty", "value": "x" }""")]
    [InlineData("""{ "field": "status", "is": "like", "value": "x" }""")]
    [InlineData("""{ "field": "status", "is": "less", "value": "x" }""")]
    [InlineData("""{ "field": "status", "value": "x", "any": [ { "field": "qty", "is": "empty" } ] }""")]
    [InlineData("""{ "all": [], "any": [ { "field": "qty", "is": "empty" } ] }""")]
    [InlineData("""{ "all": [] }""")]
    [InlineData("""{ "all": [ null ] }""")]
    [InlineData("""{ "all": [ { "any": [ { "field": "secret-word", "is": "empty" } ] } ] }""")]
    [InlineData("{ }")]
    public async Task What_is_no_condition_is_an_error_and_not_a_listing_of_everything(string where)
    {
        await using var server = await TestServer.StartAsync(Ontology, Logins(Three));

        var (status, lines, _) = await AskAsync(server, "alice", $$"""{ "type": "WorkOrder", "read": [], "where": {{where}} }""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(RecordsFailure.Invalid, Assert.IsType<RecordsFailed>(Assert.Single(lines)).Reason);
        Assert.DoesNotContain("secret-word", LastInteraction(server), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "type": "Nothing", "read": [] }""")]
    [InlineData("""{ "type": "WorkOrder", "read": ["secret-word"] }""")]
    [InlineData("""{ "type": "WorkOrder", "read": [], "where": { "field": "secret-word", "value": "x" } }""")]
    [InlineData("""{ "type": "WorkOrder", "read": [], "limit": 5 }""")]
    [InlineData("""{ "type": "WorkOrder" }""")]
    [InlineData("not json")]
    public async Task What_is_no_listing_is_an_error_and_the_log_keeps_none_of_its_words(string body)
    {
        await using var server = await TestServer.StartAsync(Ontology, Logins(Three));

        var (status, lines, _) = await AskAsync(server, "alice", body);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(RecordsFailure.Invalid, Assert.IsType<RecordsFailed>(Assert.Single(lines)).Reason);
        Assert.Contains(" invalid ", LastInteraction(server), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-word", LastInteraction(server), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_source_that_fails_is_an_error_that_tells_nothing_of_its_host()
    {
        await using var server = await TestServer.StartAsync(Ontology, Logins());

        var (status, lines, text) = await AskAsync(server, "carol", """{ "type": "WorkOrder", "read": [] }""");

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Equal(RecordsFailure.Source, Assert.IsType<RecordsFailed>(Assert.Single(lines)).Reason);
        Assert.DoesNotContain("db-host", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task More_records_than_one_listing_holds_ends_as_failed_and_never_as_whole()
    {
        await using var server = await TestServer.StartAsync(Ontology, Logins(Three), new() { ["Saem:Records:MaxRecords"] = "2" });

        Assert.Equal(RecordsFailure.TooMany, Assert.IsType<RecordsFailed>((await AskAsync(server, "alice", """{ "type": "WorkOrder", "read": [] }""")).Lines[^1]).Reason);
        Assert.Equal(2, Assert.IsType<RecordsEnd>((await AskAsync(server, "alice", """{ "type": "WorkOrder", "read": [], "where": { "field": "status", "value": "진행" } }""")).Lines[^1]).Records);
    }

    [Fact]
    public async Task Two_records_of_one_key_are_not_listed_as_two()
    {
        await using var server = await TestServer.StartAsync(Ontology, Logins(Three[0], Three[0]));

        var (_, lines, _) = await AskAsync(server, "alice", """{ "type": "WorkOrder", "read": [] }""");

        Assert.Equal(RecordsFailure.AmbiguousKey, Assert.IsType<RecordsFailed>(lines[^1]).Reason);
    }

    [Fact]
    public async Task Without_a_token_or_a_person_in_it_nothing_is_listed()
    {
        await using var server = await TestServer.StartAsync(Ontology, Logins(Three));

        Assert.Equal(HttpStatusCode.Unauthorized, (await AskAsync(server, null, "{}")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await AskAsync(server, "", """{ "type": "WorkOrder", "read": [] }""")).Status);
    }

    /// <summary>A source that stops answering midway is broken off at the deadline, though its read never comes back; one more listing meanwhile is turned away.</summary>
    [Fact]
    public async Task A_source_that_stops_midway_is_cut_at_the_deadline_and_a_listing_beyond_the_limit_is_turned_away()
    {
        var logins = new StallingLogins();
        await using var server = await TestServer.StartAsync(Ontology, logins, new() { ["Saem:Records:Deadline"] = "00:00:02", ["Saem:Records:MaxConcurrent"] = "1" });

        var first = AskAsync(server, "alice", """{ "type": "WorkOrder", "read": [] }""");
        await logins.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var (status, lines, _) = await AskAsync(server, "alice", """{ "type": "WorkOrder", "read": [] }""");
        Assert.Equal((HttpStatusCode.TooManyRequests, RecordsFailure.Busy), (status, Assert.IsType<RecordsFailed>(Assert.Single(lines)).Reason));

        var cut = (await first).Lines;
        Assert.Single(cut.OfType<ListedRecord>());
        Assert.Equal(RecordsFailure.Deadline, Assert.IsType<RecordsFailed>(cut[^1]).Reason);
        Assert.Contains("\"records\":1", LastInteraction(server), StringComparison.Ordinal);
    }

    /// <summary>One record, then silence that hears no cancellation.</summary>
    private sealed class StallingLogins : ISourceLogins, ISourceSession
    {
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ISourceSessions SessionsFor(Person person, PresentedToken token, string lookupId) =>
            new PersonSessions(new Dictionary<string, SourceOpener> { ["mes"] = _ => ValueTask.FromResult<ISourceSession>(this) });

        public ValueTask<IReadOnlyList<SourceRow>> ReadAsync(string table, KeyParts keyColumns, KeyParts key, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<SourceRow>> FindAsync(string table, KeyParts keyColumns, KeyParts compared, KeyParts value, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<SourceRow> ScanAsync(string table, KeyParts keyColumns, IReadOnlyList<string> columns, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new SourceRow("WO-1", new Dictionary<string, JsonElement>());
            Reading.SetResult();
            await new TaskCompletionSource().Task;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
