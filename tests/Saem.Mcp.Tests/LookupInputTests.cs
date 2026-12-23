using ModelContextProtocol.Protocol;
using Xunit;
using Saem.Contracts;

namespace Saem.Mcp.Tests;

/// <summary>A call that is not shaped like a lookup is said so — it is not an outage of a source it never reached.</summary>
public sealed class LookupInputTests
{
    private const string OntologyJson = """
        [
          { "kind": "entityType", "name": "WorkOrder", "system": "mes", "table": "work_orders", "key": "wo_no",
            "fields": { "note": "note", "item": "item_code" } }
        ]
        """;

    private static readonly string[] ThroughOf = ["of"];
    private static readonly string[] ReadName = ["name"];

    private static FakeLogins Alice() => new(new()
    {
        ["alice"] = new() { ["work_orders"] = [FakeLogins.Row("WO-3", ("note", "n"), ("item_code", "I-200"))] },
    });

    private static Dictionary<string, object?> WithStart(Dictionary<string, object?> start) => new()
    {
        ["start"] = start,
        ["path"] = Array.Empty<string>(),
        ["read"] = new[] { "note" },
    };

    public static TheoryData<string, Dictionary<string, object?>> Malformed => new()
    {
        { "a where naming nothing", new() { ["type"] = "WorkOrder", ["where"] = new Dictionary<string, object?>() } },
        { "a where without a value", new() { ["type"] = "WorkOrder", ["where"] = new Dictionary<string, object?> { ["field"] = "item" } } },
        { "a where without a field", new() { ["type"] = "WorkOrder", ["where"] = new Dictionary<string, object?> { ["value"] = "I-200" } } },
        { "a start without a type", new() { ["key"] = "WO-3" } },
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public async Task A_start_that_is_not_shaped_like_one_is_a_call_error_and_not_a_source_failure(string _, Dictionary<string, object?> start)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync(OntologyJson, Alice());
        await using var alice = await server.ClientAsync(TestServer.Token("alice"), ct);

        var result = await alice.CallToolAsync("lookup", WithStart(start), cancellationToken: ct);

        Assert.True(result.IsError);
        var message = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.DoesNotContain("failed while the lookup ran", message, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.DoesNotContain(server.Logs.Lines, l => l.Contains("failed at a source", StringComparison.Ordinal));
    }

    /// <summary>
    /// Half of a surrogate pair parses as JSON and cannot be read as text. Sent as raw JSON (a client library would not
    /// write it), the protocol library refuses the message before the lookup is reached: the caller gets a protocol
    /// error, no source is asked and nothing of the message is repeated.
    /// </summary>
    [Theory]
    [InlineData("""{ "start": { "type": "WorkOrder", "key": "\ud800" }, "path": [], "read": ["note"] }""")]
    [InlineData("""{ "start": { "type": "\ud800", "key": "WO-3" }, "path": [], "read": ["note"] }""")]
    [InlineData("""{ "start": { "type": "WorkOrder", "key": "WO-3" }, "path": [], "read": ["\ud800"] }""")]
    [InlineData("""{ "start": { "type": "WorkOrder", "key": "WO-3", "\ud800": 1 }, "path": [], "read": ["note"] }""")]
    public async Task Half_of_a_surrogate_pair_in_the_arguments_is_an_error_that_reaches_no_source(string arguments)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync(OntologyJson, Alice());
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", TestServer.Token("alice"));
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        using var request = new HttpRequestMessage(HttpMethod.Post, server.Endpoint)
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"lookup","arguments":""" + arguments + "}}", System.Text.Encoding.UTF8, "application/json"),
        };

        using var answered = await http.SendAsync(request, ct);
        var body = await answered.Content.ReadAsStringAsync(ct);

        Assert.True((int)answered.StatusCode < 500, $"{(int)answered.StatusCode} {body}");
        Assert.Contains("\"error\"", body, StringComparison.Ordinal);
        Assert.DoesNotContain("\"result\"", body, StringComparison.Ordinal);
        Assert.DoesNotContain("WO-3", body, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Logs.Lines, l => l.Contains("failed at a source", StringComparison.Ordinal));
    }

    /// <summary>A value or a key is written as a string whatever the field holds; one written as a number is told so, in the member's own name.</summary>
    [Theory]
    [InlineData("value")]
    [InlineData("key")]
    public async Task A_value_or_a_key_written_as_a_number_is_told_to_be_written_as_a_string(string member)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync(OntologyJson, Alice());
        await using var alice = await server.ClientAsync(TestServer.Token("alice"), ct);
        Dictionary<string, object?> start = member == "value"
            ? new() { ["type"] = "WorkOrder", ["where"] = new Dictionary<string, object?> { ["field"] = "item", ["value"] = 73519 } }
            : new() { ["type"] = "WorkOrder", ["key"] = 73519 };

        var result = await alice.CallToolAsync("lookup", WithStart(start), cancellationToken: ct);

        Assert.True(result.IsError);
        var message = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Contains($"'{member}'", message, StringComparison.Ordinal);
        Assert.Contains("as a string", message, StringComparison.Ordinal);
        Assert.DoesNotContain("73519", message + string.Join('\n', server.Logs.Lines), StringComparison.Ordinal);
    }

    /// <summary>
    /// A value the source cannot compare the field with — text where the column holds a number — is the caller's to correct: an error
    /// about the arguments naming the field, not a source that failed, and with nothing of the value in the log.
    /// </summary>
    [Fact]
    public async Task A_value_the_source_cannot_read_as_the_fields_kind_is_an_error_about_the_arguments()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync(OntologyJson, new Uncomparable("item_code"));
        await using var alice = await server.ClientAsync(TestServer.Token("alice"), ct);

        var result = await alice.CallToolAsync("lookup", WithStart(new() { ["type"] = "WorkOrder", ["where"] = new Dictionary<string, object?> { ["field"] = "item", ["value"] = "CANARY-1e3" } }), cancellationToken: ct);

        Assert.True(result.IsError);
        var message = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.StartsWith("The arguments are not a lookup", message, StringComparison.Ordinal);
        Assert.Contains("'item'", message, StringComparison.Ordinal);
        Assert.DoesNotContain("failed while the lookup ran", message, StringComparison.Ordinal);
        Assert.Contains(server.Logs.Lines, l => l.StartsWith("interaction ", StringComparison.Ordinal)
            && l.Contains("\"outcome\":\"invalid\"", StringComparison.Ordinal) && l.Contains("\"errorType\":\"malformed_arguments\"", StringComparison.Ordinal)
            && l.Contains("\"startType\":\"WorkOrder\"", StringComparison.Ordinal));
        Assert.DoesNotContain("CANARY", message + string.Join('\n', server.Logs.Lines), StringComparison.Ordinal);
    }

    /// <summary>The same refusal about a column the call did not compare is not the caller's value: it stays a source that failed.</summary>
    [Fact]
    public async Task A_refusal_about_a_column_the_call_did_not_compare_is_still_a_source_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync(OntologyJson, new Uncomparable("some_other_column"));
        await using var alice = await server.ClientAsync(TestServer.Token("alice"), ct);

        var result = await alice.CallToolAsync("lookup", WithStart(new() { ["type"] = "WorkOrder", ["where"] = new Dictionary<string, object?> { ["field"] = "item", ["value"] = "x" } }), cancellationToken: ct);

        Assert.True(result.IsError);
        Assert.Contains("failed while the lookup ran", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// A key the source cannot read as the key column's kind — text where the key is a number — is the caller's to correct, as a
    /// value is: an error about the arguments naming the key, not a source that failed, and with nothing of the key in the log.
    /// </summary>
    [Fact]
    public async Task A_key_the_source_cannot_read_as_the_keys_kind_is_an_error_about_the_arguments()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync(OntologyJson, new Uncomparable("wo_no", keys: true));
        await using var alice = await server.ClientAsync(TestServer.Token("alice"), ct);

        var result = await alice.CallToolAsync("lookup", Call(["note"], key: "CANARY-not-a-number"), cancellationToken: ct);

        Assert.True(result.IsError);
        var message = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.StartsWith("The arguments are not a lookup", message, StringComparison.Ordinal);
        Assert.Contains("'key'", message, StringComparison.Ordinal);
        Assert.Contains("'WorkOrder'", message, StringComparison.Ordinal);
        Assert.DoesNotContain("failed while the lookup ran", message, StringComparison.Ordinal);
        Assert.Contains(server.Logs.Lines, l => l.StartsWith("interaction ", StringComparison.Ordinal)
            && l.Contains("\"outcome\":\"invalid\"", StringComparison.Ordinal) && l.Contains("\"errorType\":\"malformed_arguments\"", StringComparison.Ordinal));
        Assert.DoesNotContain("CANARY", message + string.Join('\n', server.Logs.Lines), StringComparison.Ordinal);
    }

    /// <summary>
    /// The same refusal for a key the walk took from a row — a reference whose value the next type's key cannot hold — is the data's,
    /// not the caller's: it stays a source that failed.
    /// </summary>
    [Fact]
    public async Task A_key_the_walk_took_from_a_row_that_the_source_cannot_read_is_still_a_source_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        const string twoTypes = """
            [
              { "kind": "entityType", "name": "WorkOrder", "system": "mes", "table": "work_orders", "key": "wo_no",
                "fields": { "note": "note", "item": "item_code" } },
              { "kind": "entityType", "name": "Item", "system": "mes", "table": "items", "key": "code", "fields": { "name": "name" } },
              { "kind": "relation", "name": "of", "from": "WorkOrder", "to": "Item", "via": "item" }
            ]
            """;
        await using var server = await TestServer.StartAsync(twoTypes, new Uncomparable("code", keys: true, exceptTable: "work_orders"));
        await using var alice = await server.ClientAsync(TestServer.Token("alice"), ct);

        var result = await alice.CallToolAsync("lookup", new Dictionary<string, object?>
        {
            ["start"] = new Dictionary<string, object?> { ["type"] = "WorkOrder", ["key"] = "WO-3" },
            ["path"] = ThroughOf,
            ["read"] = ReadName,
        }, cancellationToken: ct);

        Assert.True(result.IsError);
        Assert.Contains("failed while the lookup ran", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// A source whose every find — or, with <paramref name="keys"/>, every read by key outside <paramref name="exceptTable"/> — is
    /// refused as comparing <paramref name="column"/> with a value it cannot hold.
    /// </summary>
    private sealed class Uncomparable(string column, bool keys = false, string? exceptTable = null) : ISourceLogins
    {
        public Saem.Query.ISourceSessions SessionsFor(Person person, PresentedToken token, string lookupId) => new Saem.Query.PersonSessions(
            new Dictionary<string, Saem.Query.SourceOpener> { ["mes"] = _ => ValueTask.FromResult<Saem.Query.ISourceSession>(new Session(column, keys, exceptTable)) });

        private sealed class Session(string column, bool keys, string? exceptTable) : Saem.Query.ISourceSession
        {
            public ValueTask<IReadOnlyList<Saem.Query.SourceRow>> ReadAsync(string table, KeyParts keyColumn, KeyParts key, IReadOnlyList<string> columns, CancellationToken cancellationToken = default)
            {
                if (table == exceptTable)
                {
                    var values = columns.ToDictionary(c => c, _ => System.Text.Json.JsonSerializer.SerializeToElement("x"), StringComparer.Ordinal);
                    return ValueTask.FromResult<IReadOnlyList<Saem.Query.SourceRow>>([new Saem.Query.SourceRow(key, values)]);
                }

                return keys
                    ? throw new Saem.Query.UncomparableValueException(column)
                    : ValueTask.FromResult<IReadOnlyList<Saem.Query.SourceRow>>([]);
            }

            public ValueTask<IReadOnlyList<Saem.Query.SourceRow>> FindAsync(string table, KeyParts keyColumn, KeyParts compared, KeyParts value, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default) =>
                throw new Saem.Query.UncomparableValueException(column);

            public IAsyncEnumerable<Saem.Query.SourceRow> ScanAsync(string table, KeyParts keyColumn, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
                AsyncEnumerable.Empty<Saem.Query.SourceRow>();

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static Dictionary<string, object?> Call(string[] read, string key = "WO-3") => new()
    {
        ["start"] = new Dictionary<string, object?> { ["type"] = "WorkOrder", ["key"] = key },
        ["path"] = Array.Empty<string>(),
        ["read"] = read,
    };

    /// <summary>
    /// A field named twice is the same field: reading it again asks for nothing more, so the answer holds each fact once
    /// however many times the call named it — an answer that grew with the repeats would be counted by a caller that adds
    /// values up, and a call that repeats a name thousands of times would be answered with megabytes.
    /// </summary>
    [Theory]
    [InlineData(3)]
    [InlineData(5000)]
    public async Task A_field_named_more_than_once_is_read_once(int times)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync(OntologyJson, Alice());
        await using var alice = await server.ClientAsync(TestServer.Token("alice"), ct);

        var once = await alice.CallToolAsync("lookup", Call(["note"]), cancellationToken: ct);
        var repeated = await alice.CallToolAsync("lookup", Call([.. Enumerable.Repeat("note", times)]), cancellationToken: ct);

        Assert.True(once.IsError is not true);
        Assert.True(repeated.IsError is not true);
        Assert.Equal(
            once.StructuredContent!.Value.GetProperty("claims").GetArrayLength(),
            repeated.StructuredContent!.Value.GetProperty("claims").GetArrayLength());
        static string[] Facts(CallToolResult result) =>
            [.. result.StructuredContent!.Value.GetProperty("claims").EnumerateArray().Select(c => $"{c.GetProperty("field").GetString()}={c.GetProperty("value").GetString()}")];
        Assert.Equal(Facts(once), Facts(repeated));
    }

    /// <summary>
    /// A key or name this long is not a key or a name: it is said to be a call that cannot be run, not reported as a source
    /// that failed — the walker would otherwise carry the text to the sources.
    /// </summary>
    [Fact]
    public async Task A_key_longer_than_any_key_is_a_call_error_and_not_a_source_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync(OntologyJson, Alice());
        await using var alice = await server.ClientAsync(TestServer.Token("alice"), ct);

        var result = await alice.CallToolAsync("lookup", Call(["note"], key: new string('9', 100_000)), cancellationToken: ct);

        Assert.True(result.IsError);
        var message = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Contains("1000", message, StringComparison.Ordinal);
        Assert.DoesNotContain("failure", message, StringComparison.OrdinalIgnoreCase);
        Assert.True(message.Length < 500);
        Assert.DoesNotContain(server.Logs.Lines, l => l.Contains("failed at a source", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_name_longer_than_any_name_is_a_call_error_that_does_not_repeat_it()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync(OntologyJson, Alice());
        await using var alice = await server.ClientAsync(TestServer.Token("alice"), ct);
        var long_ = new string('f', 100_000);

        var result = await alice.CallToolAsync("lookup", Call([long_]), cancellationToken: ct);

        Assert.True(result.IsError);
        var message = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.DoesNotContain(long_, message, StringComparison.Ordinal);
        Assert.True(message.Length < 500);
    }

    /// <summary>The message names the member the call should not have sent; the contract types behind it are the server's own business.</summary>
    [Theory]
    [InlineData("limit", false)]
    [InlineData("keys", true)]
    public async Task A_member_the_call_does_not_declare_is_named_without_the_names_of_the_servers_own_types(string stray, bool inStart)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync(OntologyJson, Alice());
        await using var alice = await server.ClientAsync(TestServer.Token("alice"), ct);
        var call = Call(["note"]);
        if (inStart)
        {
            ((Dictionary<string, object?>)call["start"]!)[stray] = new[] { "WO-9" };
        }
        else
        {
            call[stray] = 1;
        }

        var result = await alice.CallToolAsync("lookup", call, cancellationToken: ct);

        Assert.True(result.IsError);
        var message = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Contains(stray, message, StringComparison.Ordinal);
        Assert.DoesNotContain("Saem.", message, StringComparison.Ordinal);
        Assert.DoesNotContain("LookupCall", message, StringComparison.Ordinal);
        Assert.DoesNotContain("LookupStart", message, StringComparison.Ordinal);
    }
}
