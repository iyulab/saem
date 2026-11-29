using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Saem.Contracts;
using Saem.Query;
using Xunit;

namespace Saem.Mcp.Tests;

/// <summary>
/// A value a forms projection could not put in its column, as a caller of the tool sees it: the field is listed as read and
/// not stated, with the record to read, instead of being stated as empty — and nothing of the projection's list of skipped
/// values, which names other people's documents, reaches the answer or the log.
/// </summary>
public sealed class LookupUnreadFieldTests
{
    private const string OntologyJson = """
        [
          { "kind": "entityType", "name": "Inspection", "system": "mes", "table": "inspections", "key": "inspection_no",
            "fields": { "finding": "finding", "result": "result" }, "record": [ "fb_doc_id" ] }
        ]
        """;

    private const string Mine = "7a1d4b90-3e2f-4c88-b5d1-6f0e2a9c1b37";
    private const string Theirs = "deadbeef-0000-4000-8000-00000000000f";

    private static FakeLogins Alice() => new(new()
    {
        ["alice"] = new()
        {
            ["inspections"] =
            [
                FakeLogins.Row("IN-1", ("finding", "dent"), ("result", null), ("fb_doc_id", Mine)),
                FakeLogins.Row("IN-2", ("finding", null), ("result", null), ("fb_doc_id", Mine)),
            ],
        },
    });

    /// <summary>A projection that is current and left the result of two documents out of its column — one of them not this person's.</summary>
    private sealed class LeftOut : IProjectionStates
    {
        public ValueTask<TableProjection> StateOfAsync(string system, string table, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new TableProjection(SourceProjection.Incomplete, new SkippedFields([(Mine, "result"), (Mine, "finding"), (Theirs, "result")])));
    }

    private static Task<TestServer> StartAsync() => TestServer.StartAsync(
        OntologyJson,
        new Dictionary<string, string?>
        {
            ["Saem:Identity:Authority"] = TestServer.Issuer,
            ["Saem:Identity:Audience"] = TestServer.Audience,
            ["Saem:Audit:HmacKey"] = "a-deployment-secret-for-naming-records",
            ["Saem:Audit:Ocsf"] = "true",
        },
        services =>
        {
            services.AddSingleton<ISourceLogins>(Alice());
            services.AddSingleton<IProjectionStates>(new LeftOut());
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, TestServer.TrustTestKey);
        });

    private static Dictionary<string, object?> Call(string key, params string[] read) => new()
    {
        ["start"] = new Dictionary<string, object?> { ["type"] = "Inspection", ["key"] = key },
        ["path"] = Array.Empty<string>(),
        ["read"] = read,
    };

    [Fact]
    public async Task A_value_left_out_of_the_table_is_listed_as_unread_and_not_stated_as_empty()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        await using var alice = await server.ClientAsync(TestServer.Token("alice"), ct);

        var result = await alice.CallToolAsync("lookup", Call("IN-1", "finding", "result"), cancellationToken: ct);

        Assert.True(result.IsError is not true);
        var answer = result.StructuredContent!.Value;
        Assert.Equal("answered", answer.GetProperty("kind").GetString());
        Assert.Equal("finding", Assert.Single(answer.GetProperty("claims").EnumerateArray()).GetProperty("field").GetString());
        var unread = Assert.Single(answer.GetProperty("unread").EnumerateArray());
        Assert.Equal(("result", "skippedAtProjection"), (unread.GetProperty("field").GetString(), unread.GetProperty("reason").GetString()));
        var source = Assert.Single(unread.GetProperty("sources").EnumerateArray());
        Assert.Equal((Mine, "incomplete"), (source.GetProperty("record").GetString(), source.GetProperty("projection").GetString()));
        Assert.DoesNotContain(Theirs, answer.GetRawText() + string.Join('\n', server.Logs.Lines), StringComparison.Ordinal);
    }

    /// <summary>The record of the call counts the fields read and not stated; it holds no value, as it never does, and names no document.</summary>
    [Fact]
    public async Task An_answer_with_no_claim_is_answered_and_its_record_counts_what_was_not_stated()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        await using var alice = await server.ClientAsync(TestServer.Token("alice"), ct);

        var result = await alice.CallToolAsync("lookup", Call("IN-2", "finding", "result"), cancellationToken: ct);

        Assert.True(result.IsError is not true);
        Assert.Equal(0, result.StructuredContent!.Value.GetProperty("claims").GetArrayLength());
        Assert.Equal(2, result.StructuredContent!.Value.GetProperty("unread").GetArrayLength());
        var line = Assert.Single(server.Logs.Lines, l => l.StartsWith("interaction ", StringComparison.Ordinal));
        var interaction = JsonDocument.Parse(line[line.IndexOf('{', StringComparison.Ordinal)..]).RootElement;
        Assert.Equal(("answered", 2), (interaction.GetProperty("outcome").GetString(), interaction.GetProperty("unreadFields").GetInt32()));
        Assert.Contains(server.Logs.Lines, l => l.Contains("\"saem_unread_fields\":2", StringComparison.Ordinal));
        Assert.DoesNotContain(Mine, string.Join('\n', server.Logs.Lines), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_listing_says_what_an_unread_field_means()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await StartAsync();
        await using var alice = await server.ClientAsync(TestServer.Token("alice"), ct);

        var tool = Assert.Single(await alice.ListToolsAsync(cancellationToken: ct));

        Assert.Contains("skippedAtProjection", tool.Description, StringComparison.Ordinal);
        Assert.Contains("read the document", tool.Description, StringComparison.Ordinal);
    }
}
