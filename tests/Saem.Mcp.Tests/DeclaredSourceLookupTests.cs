using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Saem.Mcp.Tests;

/// <summary>
/// A source that cannot tell people apart, attached by declaring the group that may see it whole, end to end through the server as
/// configured: a member's lookup is answered from it, anyone else's is refused as when a source shows a person no row, and nothing of
/// the row reaches them.
/// </summary>
public sealed class DeclaredSourceLookupTests : IAsyncLifetime
{
    private const string Secret = "CANARY-declared-row";

    private const string OntologyJson = """
        [
          { "kind": "entityType", "name": "Note", "system": "log", "table": "notes", "key": "id", "fields": { "body": "body" }, "called": ["body"] }
        ]
        """;

    private readonly string _file = Path.Combine(Path.GetTempPath(), "saem-declared-lookup-" + Guid.NewGuid().ToString("N") + ".db");
    private TestServer _server = null!;

    public async ValueTask InitializeAsync()
    {
        await using (var connection = new SqliteConnection($"Data Source={_file};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT); INSERT INTO notes VALUES (1, '{Secret}');";
            await command.ExecuteNonQueryAsync();
        }

        _server = await TestServer.StartAsync(
            OntologyJson,
            new Dictionary<string, string?>
            {
                ["Saem:Identity:Authority"] = TestServer.Issuer,
                ["Saem:Identity:Audience"] = TestServer.Audience,
                ["Saem:Sources:Sqlite:log"] = _file,
                ["Saem:Sources:Declared:log:Group"] = "plant",
            },
            services => services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, TestServer.TrustTestKey));
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        File.Delete(_file);
    }

    private static Dictionary<string, object?> Call(string key) => new()
    {
        ["start"] = new Dictionary<string, object?> { ["type"] = "Note", ["key"] = key },
        ["path"] = Array.Empty<string>(),
        ["read"] = new[] { "body" },
    };

    [Fact]
    public async Task A_member_of_the_declared_group_is_answered_and_anyone_else_is_refused_without_the_row()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var member = await _server.ClientAsync(TestServer.Token("alice", groups: ["plant"]), ct);
        var answered = await member.CallToolAsync("lookup", Call("1"), cancellationToken: ct);
        await using var outsider = await _server.ClientAsync(TestServer.Token("bob", groups: ["office"]), ct);
        var refused = await outsider.CallToolAsync("lookup", Call("1"), cancellationToken: ct);

        Assert.NotEqual(true, answered.IsError);
        var answer = answered.StructuredContent!.Value;
        Assert.Equal("answered", answer.GetProperty("kind").GetString());
        var claim = Assert.Single(answer.GetProperty("claims").EnumerateArray());
        Assert.Equal(Secret, claim.GetProperty("value").GetString());

        // Read through the declared login: the answer says whom the source shows the same.
        Assert.Equal("plant", claim.GetProperty("sources")[0].GetProperty("visibleTo").GetString());

        Assert.NotEqual(true, refused.IsError);
        var refusal = refused.StructuredContent!.Value;
        Assert.Equal("refused", refusal.GetProperty("kind").GetString());
        Assert.Equal("noVisibleResult", refusal.GetProperty("refusal").GetProperty("reason").GetString());
        Assert.DoesNotContain(Secret, refusal.GetRawText(), StringComparison.Ordinal);
    }

    /// <summary>A key nobody has is told to a member as one the source does not hold; an outsider hears the same as of a row that is there.</summary>
    [Fact]
    public async Task A_member_is_told_the_source_holds_no_such_row_and_an_outsider_learns_nothing_of_it()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var member = await _server.ClientAsync(TestServer.Token("alice", groups: ["plant"]), ct);
        var none = (await member.CallToolAsync("lookup", Call("2"), cancellationToken: ct)).StructuredContent!.Value.GetProperty("refusal");
        await using var outsider = await _server.ClientAsync(TestServer.Token("bob", groups: ["office"]), ct);
        var absent = (await outsider.CallToolAsync("lookup", Call("2"), cancellationToken: ct)).StructuredContent!.Value.GetProperty("refusal");
        var there = (await outsider.CallToolAsync("lookup", Call("1"), cancellationToken: ct)).StructuredContent!.Value.GetProperty("refusal");

        Assert.Equal("plant", none.GetProperty("visibleTo").GetString());
        Assert.False(absent.TryGetProperty("visibleTo", out _));
        Assert.Equal(there.GetProperty("statement").GetString(), absent.GetProperty("statement").GetString());
    }

    /// <summary>A start in a person's words reaches a member through the tool; an outsider's is refused like any other, whatever words it guesses.</summary>
    [Fact]
    public async Task Words_of_a_name_find_the_row_for_a_member_and_nothing_for_anyone_else()
    {
        var ct = TestContext.Current.CancellationToken;
        var call = Call("1");
        call["start"] = new Dictionary<string, object?> { ["type"] = "Note", ["called"] = "DECLARED-row" };

        await using var member = await _server.ClientAsync(TestServer.Token("alice", groups: ["plant"]), ct);
        var answered = (await member.CallToolAsync("lookup", call, cancellationToken: ct)).StructuredContent!.Value;
        var listed = Assert.Single(await member.ListToolsAsync(cancellationToken: ct));
        await using var outsider = await _server.ClientAsync(TestServer.Token("bob", groups: ["office"]), ct);
        var refused = (await outsider.CallToolAsync("lookup", call, cancellationToken: ct)).StructuredContent!.Value;

        Assert.Equal(Secret, answered.GetProperty("startedAt").GetProperty("fields")[0].GetProperty("value").GetString());
        Assert.Contains("called by: body", listed.Description, StringComparison.Ordinal);
        Assert.Equal("noVisibleResult", refused.GetProperty("refusal").GetProperty("reason").GetString());
        Assert.DoesNotContain(Secret, refused.GetRawText(), StringComparison.Ordinal);
    }
}
