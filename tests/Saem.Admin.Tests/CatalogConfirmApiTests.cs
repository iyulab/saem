using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Saem.Admin.Tests;

/// <summary>
/// A builder's draft goes into force only as the one that was shown, against the catalog the builder
/// started from, with breaking changes acknowledged — and every confirmation leaves a line saying who made it.
/// </summary>
public sealed class CatalogConfirmApiTests : IAsyncLifetime
{
    private const string InForce = """
        [
          { "kind": "entityType", "name": "Line", "system": "mes", "table": "lines", "key": "line_id", "fields": { "name": "name" } },
          { "kind": "entityType", "name": "Equipment", "system": "mes", "table": "equipment", "key": "equip_id", "fields": { "line": "line_id" } },
          { "kind": "relation", "name": "on_line", "from": "Equipment", "via": "line", "to": "Line" }
        ]
        """;

    // The same catalog and one more type: only vocabulary is added.
    private const string Additive = """
        [
          { "kind": "entityType", "name": "Line", "system": "mes", "table": "lines", "key": "line_id", "fields": { "name": "name" } },
          { "kind": "entityType", "name": "Equipment", "system": "mes", "table": "equipment", "key": "equip_id", "fields": { "line": "line_id" } },
          { "kind": "entityType", "name": "Shift", "system": "mes", "table": "shifts", "key": "shift_id", "fields": { "name": "name" } },
          { "kind": "relation", "name": "on_line", "from": "Equipment", "via": "line", "to": "Line" }
        ]
        """;

    // The relation is taken away: a lookup that worked may now be refused.
    private const string Breaking = """
        [
          { "kind": "entityType", "name": "Line", "system": "mes", "table": "lines", "key": "line_id", "fields": { "name": "name" } },
          { "kind": "entityType", "name": "Equipment", "system": "mes", "table": "equipment", "key": "equip_id", "fields": { "line": "line_id" } }
        ]
        """;

    private AdminServer _server = null!;
    private string _draft = "";
    private string _confirmations = "";

    public async ValueTask InitializeAsync()
    {
        _draft = Path.GetTempFileName();
        _confirmations = Path.Combine(Path.GetTempPath(), $"confirmations-{Guid.NewGuid():N}.jsonl");
        await File.WriteAllTextAsync(_draft, Additive, TestContext.Current.CancellationToken);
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
    public async Task The_draft_is_read_against_the_catalog_in_force_with_breaking_changes_first()
    {
        await File.WriteAllTextAsync(_draft, Breaking, TestContext.Current.CancellationToken);
        using var builder = _server.Client(AdminServer.Token("alice", ["ontology-builders"]));

        var view = await builder.GetFromJsonAsync<JsonElement>("api/catalog/draft", TestContext.Current.CancellationToken);

        Assert.Equal(await VersionInForce(builder), view.GetProperty("inForce").GetString());
        Assert.NotEqual(view.GetProperty("inForce").GetString(), view.GetProperty("draft").GetString());
        Assert.Equal(1, view.GetProperty("breaking").GetInt32());
        var change = view.GetProperty("changes").EnumerateArray().Single();
        Assert.Equal("breaking", change.GetProperty("kind").GetString());
        Assert.Equal("relation on_line", change.GetProperty("declaration").GetString());
    }

    [Fact]
    public async Task Confirming_replaces_the_catalog_with_the_draft_that_was_shown_and_records_who_did_it()
    {
        using var builder = _server.Client(AdminServer.Token("alice", ["ontology-builders"]));
        var view = await builder.GetFromJsonAsync<JsonElement>("api/catalog/draft", TestContext.Current.CancellationToken);

        using var response = await builder.PostAsJsonAsync(
            "api/catalog/confirm",
            new { @base = view.GetProperty("inForce").GetString(), draft = view.GetProperty("draft").GetString() },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Additive, await File.ReadAllTextAsync(_server.OntologyFile, TestContext.Current.CancellationToken));
        Assert.Equal(view.GetProperty("draft").GetString(), await VersionInForce(builder));
        var line = JsonDocument.Parse(Assert.Single(await File.ReadAllLinesAsync(_confirmations, TestContext.Current.CancellationToken))).RootElement;
        Assert.Equal("alice", line.GetProperty("by").GetString());
        Assert.Equal(view.GetProperty("inForce").GetString(), line.GetProperty("from").GetString());
        Assert.Equal(view.GetProperty("draft").GetString(), line.GetProperty("to").GetString());
        Assert.False(line.GetProperty("acknowledgedBreaking").GetBoolean());
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_server.OntologyFile)!, $".{Path.GetFileName(_server.OntologyFile)}.*.confirm"));
    }

    [Fact]
    public async Task A_catalog_that_changed_since_the_builder_started_is_not_replaced()
    {
        using var builder = _server.Client(AdminServer.Token("alice", ["ontology-builders"]));
        var view = await builder.GetFromJsonAsync<JsonElement>("api/catalog/draft", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(_server.OntologyFile, Breaking, TestContext.Current.CancellationToken);

        using var response = await builder.PostAsJsonAsync(
            "api/catalog/confirm",
            new { @base = view.GetProperty("inForce").GetString(), draft = view.GetProperty("draft").GetString() },
            TestContext.Current.CancellationToken);

        await AssertRefused(response, "stale-base");
        Assert.Equal(Breaking, await File.ReadAllTextAsync(_server.OntologyFile, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(_confirmations) && new FileInfo(_confirmations).Length > 0);
    }

    [Fact]
    public async Task A_draft_that_changed_since_the_builder_read_it_is_not_confirmed()
    {
        using var builder = _server.Client(AdminServer.Token("alice", ["ontology-builders"]));
        var view = await builder.GetFromJsonAsync<JsonElement>("api/catalog/draft", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(_draft, Breaking, TestContext.Current.CancellationToken);

        using var response = await builder.PostAsJsonAsync(
            "api/catalog/confirm",
            new { @base = view.GetProperty("inForce").GetString(), draft = view.GetProperty("draft").GetString(), acknowledgeBreaking = true },
            TestContext.Current.CancellationToken);

        await AssertRefused(response, "stale-draft");
        Assert.Equal(InForce, await File.ReadAllTextAsync(_server.OntologyFile, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Breaking_changes_go_in_force_only_when_the_builder_acknowledges_them()
    {
        await File.WriteAllTextAsync(_draft, Breaking, TestContext.Current.CancellationToken);
        using var builder = _server.Client(AdminServer.Token("alice", ["ontology-builders"]));
        var view = await builder.GetFromJsonAsync<JsonElement>("api/catalog/draft", TestContext.Current.CancellationToken);
        var ask = new { @base = view.GetProperty("inForce").GetString(), draft = view.GetProperty("draft").GetString() };

        using var refused = await builder.PostAsJsonAsync("api/catalog/confirm", ask, TestContext.Current.CancellationToken);
        await AssertRefused(refused, "breaking");
        Assert.Equal(InForce, await File.ReadAllTextAsync(_server.OntologyFile, TestContext.Current.CancellationToken));

        using var acknowledged = await builder.PostAsJsonAsync("api/catalog/confirm", new { ask.@base, ask.draft, acknowledgeBreaking = true }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, acknowledged.StatusCode);
        Assert.Equal(Breaking, await File.ReadAllTextAsync(_server.OntologyFile, TestContext.Current.CancellationToken));
        var line = JsonDocument.Parse(Assert.Single(await File.ReadAllLinesAsync(_confirmations, TestContext.Current.CancellationToken))).RootElement;
        Assert.True(line.GetProperty("acknowledgedBreaking").GetBoolean());
        Assert.Equal(1, line.GetProperty("breaking").GetInt32());
    }

    /// <summary>
    /// The acknowledgement that lets breaking changes through is a boolean the builder gave. A text that reads like one
    /// (<c>"true"</c>) is not read as «no» and the confirmation then refused as if nothing was said: it is a malformed request.
    /// </summary>
    [Theory]
    [InlineData("\"true\"")]
    [InlineData("1")]
    public async Task An_acknowledgement_that_is_not_a_boolean_is_a_malformed_request(string value)
    {
        await File.WriteAllTextAsync(_draft, Breaking, TestContext.Current.CancellationToken);
        using var builder = _server.Client(AdminServer.Token("alice", ["ontology-builders"]));
        var view = await builder.GetFromJsonAsync<JsonElement>("api/catalog/draft", TestContext.Current.CancellationToken);
        var body = $$"""{ "base": "{{view.GetProperty("inForce").GetString()}}", "draft": "{{view.GetProperty("draft").GetString()}}", "acknowledgeBreaking": {{value}} }""";

        using var response = await builder.PostAsync("api/catalog/confirm", new StringContent(body, System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(InForce, await File.ReadAllTextAsync(_server.OntologyFile, TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// A member the confirmation does not read is refused and named: <c>acknowledgeBreakng: true</c> is not «no acknowledgement»,
    /// it is a builder who believes they said something.
    /// </summary>
    [Theory]
    [InlineData("acknowledgeBreakng", "true")]
    [InlineData("requestedBy", "\"mallory\"")]
    public async Task A_confirmation_with_a_member_nobody_reads_is_refused_and_names_it(string member, string value)
    {
        await File.WriteAllTextAsync(_draft, Breaking, TestContext.Current.CancellationToken);
        using var builder = _server.Client(AdminServer.Token("alice", ["ontology-builders"]));
        var view = await builder.GetFromJsonAsync<JsonElement>("api/catalog/draft", TestContext.Current.CancellationToken);
        var body = $$"""{ "base": "{{view.GetProperty("inForce").GetString()}}", "draft": "{{view.GetProperty("draft").GetString()}}", "acknowledgeBreaking": true, "{{member}}": {{value}} }""";

        using var response = await builder.PostAsync("api/catalog/confirm", new StringContent(body, System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(member, (await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(InForce, await File.ReadAllTextAsync(_server.OntologyFile, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_draft_that_declares_what_is_in_force_has_nothing_to_confirm()
    {
        await File.WriteAllTextAsync(_draft, InForce, TestContext.Current.CancellationToken);
        using var builder = _server.Client(AdminServer.Token("alice", ["ontology-builders"]));
        var view = await builder.GetFromJsonAsync<JsonElement>("api/catalog/draft", TestContext.Current.CancellationToken);

        using var response = await builder.PostAsJsonAsync(
            "api/catalog/confirm",
            new { @base = view.GetProperty("inForce").GetString(), draft = view.GetProperty("draft").GetString() },
            TestContext.Current.CancellationToken);

        await AssertRefused(response, "nothing-to-confirm");
    }

    [Fact]
    public async Task A_draft_the_ontology_refuses_is_shown_with_why_and_never_confirmed()
    {
        await File.WriteAllTextAsync(_draft, """[ { "kind": "relation", "name": "r", "from": "Nowhere", "via": "x", "to": "Nowhere" } ]""", TestContext.Current.CancellationToken);
        using var builder = _server.Client(AdminServer.Token("alice", ["ontology-builders"]));

        using var shown = await builder.GetAsync("api/catalog/draft", TestContext.Current.CancellationToken);
        using var confirmed = await builder.PostAsJsonAsync("api/catalog/confirm", new { @base = "a", draft = "b" }, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, shown.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, confirmed.StatusCode);
        Assert.Equal(InForce, await File.ReadAllTextAsync(_server.OntologyFile, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Two_builders_confirming_from_the_same_catalog_cannot_both_win()
    {
        using var alice = _server.Client(AdminServer.Token("alice", ["ontology-builders"]));
        using var bob = _server.Client(AdminServer.Token("bob", ["ontology-builders"]));
        var view = await alice.GetFromJsonAsync<JsonElement>("api/catalog/draft", TestContext.Current.CancellationToken);
        var ask = new { @base = view.GetProperty("inForce").GetString(), draft = view.GetProperty("draft").GetString() };

        var both = await Task.WhenAll(
            alice.PostAsJsonAsync("api/catalog/confirm", ask, TestContext.Current.CancellationToken),
            bob.PostAsJsonAsync("api/catalog/confirm", ask, TestContext.Current.CancellationToken));

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], both.Select(r => r.StatusCode).Order());
        Assert.Single(await File.ReadAllLinesAsync(_confirmations, TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// A catalog goes in force with its record or not at all. The device opens for writing and refuses every write, as a full disk does.
    /// </summary>
    [Fact]
    public async Task A_confirmation_whose_record_cannot_be_written_leaves_the_catalog_as_it_was()
    {
        Assert.SkipUnless(File.Exists("/dev/full"), "This system has no device that refuses writes.");
        await using var full = await AdminServer.StartAsync(
            ontologyJson: InForce,
            settings: new Dictionary<string, string?> { ["Saem:Admin:Draft"] = _draft, ["Saem:Admin:Confirmations"] = "/dev/full" });
        using var builder = full.Client(AdminServer.Token("alice", ["ontology-builders"]));

        using var response = await ConfirmShown(builder);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(InForce, await File.ReadAllTextAsync(full.OntologyFile, TestContext.Current.CancellationToken));
        // The device cannot be cut back either: the answer still names the write that failed, not only the cleaning up after it.
        var problem = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("No space left", problem, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("may remain", problem, StringComparison.Ordinal);
    }

    /// <summary>A confirmation that did not happen leaves no line saying it did: not in the confirmations, and not in the settled records.</summary>
    [Fact]
    public async Task A_catalog_that_cannot_be_replaced_leaves_no_record_of_a_confirmation()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("The folder is closed to writing with Unix permissions.");
            return;
        }

        Assert.SkipWhen(Environment.UserName == "root", "Root writes into a folder that is closed to writing.");
        var ct = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("catalog-");
        var catalog = Path.Combine(folder.FullName, "catalog.json");
        var proposals = Path.GetTempFileName();
        var records = Path.GetTempFileName();
        await File.WriteAllTextAsync(catalog, InForce, ct);
        await File.WriteAllTextAsync(proposals, """{ "pass": "pass-2", "added": [{ "kind": "entityType", "name": "Shift", "system": "mes", "table": "shifts", "key": "shift_id", "fields": { "name": "name" } }] }""", ct);
        await File.WriteAllTextAsync(_confirmations, "{\"by\":\"earlier\"}\n", ct);
        await File.WriteAllTextAsync(records, "{\"batch\":\"pass-1\"}\n", ct);
        try
        {
            await using var closed = await AdminServer.StartAsync(
                ontologyJson: InForce,
                settings: new Dictionary<string, string?>
                {
                    ["Saem:Admin:Ontology"] = catalog,
                    ["Saem:Admin:Draft"] = _draft,
                    ["Saem:Admin:Confirmations"] = _confirmations,
                    ["Saem:Admin:Proposals"] = proposals,
                    ["Saem:Admin:SettledRecords"] = records,
                });
            using var builder = closed.Client(AdminServer.Token("alice", ["ontology-builders"]));
            File.SetUnixFileMode(folder.FullName, UnixFileMode.UserRead | UnixFileMode.UserExecute);

            using var refused = await ConfirmShown(builder);

            Assert.Equal(HttpStatusCode.InternalServerError, refused.StatusCode);
            Assert.Equal(InForce, await File.ReadAllTextAsync(catalog, ct));
            Assert.Equal("{\"by\":\"earlier\"}\n", await File.ReadAllTextAsync(_confirmations, ct));
            Assert.Equal("{\"batch\":\"pass-1\"}\n", await File.ReadAllTextAsync(records, ct));

            // Once the folder can be written again, the same confirmation goes through and is recorded once.
            File.SetUnixFileMode(folder.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var confirmed = await ConfirmShown(builder);

            Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
            Assert.Equal(2, (await File.ReadAllLinesAsync(_confirmations, ct)).Length);
            Assert.Equal(2, (await File.ReadAllLinesAsync(records, ct)).Length);
        }
        finally
        {
            File.SetUnixFileMode(folder.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            folder.Delete(recursive: true);
            File.Delete(proposals);
            File.Delete(records);
        }
    }

    [Fact]
    public async Task Only_builders_see_or_confirm_a_draft()
    {
        using var auditor = _server.Client(AdminServer.Token("ann", ["privacy-office"]));
        using var anonymous = _server.Client();

        using var seen = await auditor.GetAsync("api/catalog/draft", TestContext.Current.CancellationToken);
        using var asked = await auditor.PostAsJsonAsync("api/catalog/confirm", new { @base = "a", draft = "b" }, TestContext.Current.CancellationToken);
        using var unknown = await anonymous.GetAsync("api/catalog/draft", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, seen.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, asked.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
    }

    [Fact]
    public async Task An_admin_api_without_a_draft_setting_confirms_nothing()
    {
        await using var plain = await AdminServer.StartAsync(ontologyJson: InForce);
        using var builder = plain.Client(AdminServer.Token("alice", ["ontology-builders"]));

        using var shown = await builder.GetAsync("api/catalog/draft", TestContext.Current.CancellationToken);
        using var confirmed = await builder.PostAsJsonAsync("api/catalog/confirm", new { @base = "a", draft = "b" }, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, shown.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, confirmed.StatusCode);
    }

    /// <summary>Reads the draft and confirms what was shown.</summary>
    private static async Task<HttpResponseMessage> ConfirmShown(HttpClient builder)
    {
        var view = await builder.GetFromJsonAsync<JsonElement>("api/catalog/draft", TestContext.Current.CancellationToken);
        return await builder.PostAsJsonAsync(
            "api/catalog/confirm",
            new { @base = view.GetProperty("inForce").GetString(), draft = view.GetProperty("draft").GetString() },
            TestContext.Current.CancellationToken);
    }

    private static async Task<string> VersionInForce(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>("api/catalog", TestContext.Current.CancellationToken)).GetProperty("version").GetString()!;

    private static async Task AssertRefused(HttpResponseMessage response, string code)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal(code, problem.GetProperty("code").GetString());
    }
}
