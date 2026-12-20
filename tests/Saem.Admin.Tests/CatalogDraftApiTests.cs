using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Saem.Admin.Tests;

/// <summary>
/// A builder writes the draft through the API, under the lock the review and the confirmation take: the draft they read
/// is replaced only while it is still that draft, a draft whose declarations cannot be read is refused, and writing puts
/// nothing in force.
/// </summary>
public sealed class CatalogDraftApiTests : IAsyncLifetime
{
    private const string InForce = """
        [
          { "kind": "entityType", "name": "Line", "system": "mes", "table": "lines", "key": "line_id", "fields": { "name": "name" } }
        ]
        """;

    private const string Held = """
        [
          { "kind": "entityType", "name": "Line", "system": "mes", "table": "lines", "key": "line_id", "fields": { "name": "name" } },
          { "kind": "entityType", "name": "Shift", "system": "mes", "table": "shifts", "key": "shift_id", "fields": { "name": "name" } }
        ]
        """;

    private static readonly JsonElement Written = JsonElement.Parse("""
        [
          { "kind": "entityType", "name": "Line", "system": "mes", "table": "lines", "key": "line_id", "fields": { "name": "name" } },
          { "kind": "entityType", "name": "Equipment", "system": "mes", "table": "equipment", "key": "equip_id", "fields": { "line": "line_id" } },
          { "kind": "relation", "name": "on_line", "from": "Equipment", "via": "line", "to": "Line" }
        ]
        """);

    private AdminServer _server = null!;
    private string _draft = "";
    private string _confirmations = "";

    public async ValueTask InitializeAsync()
    {
        _draft = Path.Combine(Path.GetTempPath(), $"draft-{Guid.NewGuid():N}.json");
        _confirmations = Path.Combine(Path.GetTempPath(), $"confirmations-{Guid.NewGuid():N}.jsonl");
        await File.WriteAllTextAsync(_draft, Held, TestContext.Current.CancellationToken);
        _server = await AdminServer.StartAsync(
            ontologyJson: InForce,
            settings: new Dictionary<string, string?> { ["Saem:Admin:Draft"] = _draft, ["Saem:Admin:Confirmations"] = _confirmations });
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        File.Delete(_draft);
        File.Delete(_confirmations);
    }

    [Fact]
    public async Task A_builder_replaces_the_draft_they_read_and_it_is_shown_against_the_catalog_in_force()
    {
        var ct = TestContext.Current.CancellationToken;
        using var builder = Builder();
        var read = await builder.GetFromJsonAsync<JsonElement>("api/catalog/draft", ct);

        using var response = await builder.PutAsJsonAsync("api/catalog/draft", new { draft = read.GetProperty("draft").GetString(), declarations = Written }, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var written = (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("draft").GetString();
        var shown = await builder.GetFromJsonAsync<JsonElement>("api/catalog/draft", ct);
        Assert.Equal(written, shown.GetProperty("draft").GetString());
        Assert.NotEqual(read.GetProperty("draft").GetString(), written);
        Assert.Contains(shown.GetProperty("changes").EnumerateArray(), c => c.GetProperty("declaration").GetString() == "relation on_line");
        // The file holds the declarations in the catalog file's form, and the catalog in force is untouched.
        var file = JsonElement.Parse(await File.ReadAllTextAsync(_draft, ct));
        Assert.Equal(3, file.GetArrayLength());
        Assert.Equal(InForce, await File.ReadAllTextAsync(_server.OntologyFile, ct));
    }

    [Fact]
    public async Task A_draft_written_since_the_builder_read_it_is_not_replaced()
    {
        var ct = TestContext.Current.CancellationToken;
        using var builder = Builder();
        var read = await builder.GetFromJsonAsync<JsonElement>("api/catalog/draft", ct);
        await File.WriteAllTextAsync(_draft, InForce, ct);

        using var response = await builder.PutAsJsonAsync("api/catalog/draft", new { draft = read.GetProperty("draft").GetString(), declarations = Written }, ct);

        await AssertProblem(response, HttpStatusCode.Conflict, "stale-draft");
        Assert.Equal(InForce, await File.ReadAllTextAsync(_draft, ct));
    }

    [Fact]
    public async Task The_first_draft_is_written_by_saying_there_was_none_and_saying_so_over_a_draft_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var builder = Builder();

        using var overADraft = await builder.PutAsJsonAsync("api/catalog/draft", new { draft = (string?)null, declarations = Written }, ct);
        await AssertProblem(overADraft, HttpStatusCode.Conflict, "stale-draft");
        Assert.Equal(Held, await File.ReadAllTextAsync(_draft, ct));

        File.Delete(_draft);
        using var first = await builder.PutAsJsonAsync("api/catalog/draft", new { draft = (string?)null, declarations = Written }, ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(3, JsonElement.Parse(await File.ReadAllTextAsync(_draft, ct)).GetArrayLength());
    }

    [Fact]
    public async Task A_draft_whose_declarations_cannot_be_read_is_replaced_by_saying_none_was_found()
    {
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(_draft, "{ not declarations", ct);
        using var builder = Builder();

        using var response = await builder.PutAsJsonAsync("api/catalog/draft", new { draft = (string?)null, declarations = Written }, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, JsonElement.Parse(await File.ReadAllTextAsync(_draft, ct)).GetArrayLength());
    }

    [Fact]
    public async Task Declarations_the_catalog_cannot_hold_are_refused_and_the_draft_is_kept()
    {
        var ct = TestContext.Current.CancellationToken;
        using var builder = Builder();
        var read = await builder.GetFromJsonAsync<JsonElement>("api/catalog/draft", ct);
        // The relation names a type nobody declared.
        var dangling = JsonElement.Parse("""[ { "kind": "relation", "name": "on_line", "from": "Equipment", "via": "line", "to": "Line" } ]""");

        using var response = await builder.PutAsJsonAsync("api/catalog/draft", new { draft = read.GetProperty("draft").GetString(), declarations = dangling }, ct);

        await AssertProblem(response, HttpStatusCode.UnprocessableEntity, "unreadable-draft");
        Assert.Equal(Held, await File.ReadAllTextAsync(_draft, ct));
    }

    [Theory]
    [InlineData("""{ "draft": "\ud800", "declarations": [] }""")]
    [InlineData("""{ "draft": null, "declarations": [ { "kind": "entityType", "name": "\ud800", "system": "mes", "table": "lines", "key": "line_id", "fields": { "name": "name" } } ] }""")]
    [InlineData("""{ "draft": null, "declarations": [ { "kind": "entityType", "name": "Line", "system": "mes", "table": "lines", "key": "line_id", "fields": { "\ud800": "name" } } ] }""")]
    [InlineData("""{ "draft": null, "\ud800": 1, "declarations": [] }""")]
    public async Task A_request_holding_half_of_a_surrogate_pair_is_refused_and_the_draft_is_kept(string body)
    {
        var ct = TestContext.Current.CancellationToken;
        using var builder = Builder();

        using var response = await builder.PutAsync("api/catalog/draft", new StringContent(body, System.Text.Encoding.UTF8, "application/json"), ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Held, await File.ReadAllTextAsync(_draft, ct));
    }

    [Fact]
    public async Task Every_route_that_takes_a_body_refuses_half_of_a_surrogate_pair_the_same_way()
    {
        var ct = TestContext.Current.CancellationToken;
        using var builder = Builder();

        using var response = await builder.PostAsync("api/graph/local", new StringContent("""{ "from": "\ud800" }""", System.Text.Encoding.UTF8, "application/json"), ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(40)]
    [InlineData(60)]
    [InlineData(70)]
    public async Task A_declaration_nested_deeper_than_any_declaration_is_refused_and_the_draft_is_kept(int depth)
    {
        var ct = TestContext.Current.CancellationToken;
        using var builder = Builder();
        var nested = string.Concat(Enumerable.Repeat("{\"a\":", depth)) + "1" + new string('}', depth);
        var body = $$"""{ "draft": null, "declarations": [ { "kind": "entityType", "name": "Line", "system": "mes", "table": "lines", "key": "line_id", "fields": {{nested}} } ] }""";

        using var response = await builder.PutAsync("api/catalog/draft", new StringContent(body, System.Text.Encoding.UTF8, "application/json"), ct);

        Assert.InRange((int)response.StatusCode, 400, 499);
        Assert.Equal(Held, await File.ReadAllTextAsync(_draft, ct));
    }

    [Fact]
    public async Task Only_a_builder_writes_the_draft_and_a_member_nobody_reads_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var auditor = _server.Client(AdminServer.Token("una", ["privacy-office"]));
        using var builder = Builder();
        var read = await builder.GetFromJsonAsync<JsonElement>("api/catalog/draft", ct);

        using var forbidden = await auditor.PutAsJsonAsync("api/catalog/draft", new { draft = read.GetProperty("draft").GetString(), declarations = Written }, ct);
        using var misspelt = await builder.PutAsJsonAsync("api/catalog/draft", new { draft = read.GetProperty("draft").GetString(), declarations = Written, overwrite = true }, ct);
        using var noLock = await builder.PutAsJsonAsync("api/catalog/draft", new { declarations = Written }, ct);

        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, misspelt.StatusCode);
        Assert.Contains("overwrite", await misspelt.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, noLock.StatusCode);
        Assert.Equal(Held, await File.ReadAllTextAsync(_draft, ct));
    }

    [Fact]
    public async Task An_admin_api_without_a_draft_setting_writes_no_draft()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await AdminServer.StartAsync(ontologyJson: InForce);
        using var builder = server.Client(AdminServer.Token("alice", ["ontology-builders"]));

        using var response = await builder.PutAsJsonAsync("api/catalog/draft", new { draft = (string?)null, declarations = Written }, ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private HttpClient Builder() => _server.Client(AdminServer.Token("alice", ["ontology-builders"]));

    private static async Task AssertProblem(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal(code, problem.GetProperty("code").GetString());
    }
}
