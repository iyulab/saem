using System.Text.Json;
using Saem.Materialization.Cli;
using Saem.Contracts;
using Saem.Ontology;
using Saem.Query;
using Xunit;

namespace Saem.Materialization.Tests;

/// <summary><c>saem-materialize</c>: what it is told, where its secrets come from, and one group's pass into its store.</summary>
public sealed class MaterializeCliTests
{
    private static readonly string[] Complete =
    [
        "--catalog", "ontology.json", "--sources", "sources.json", "--group", "g-plant",
        "--base-iri", "https://example.org/ontology/", "--store", "http://plant.test",
    ];

    private static readonly Ontology.Ontology Plant = Ontology.Ontology.Create(
    [
        new EntityTypeDeclaration("WorkOrder", "mes", "work_orders", "wo_no", new Dictionary<string, string> { ["item"] = "item_code" }),
        new EntityTypeDeclaration("Item", "erp", "items", "item_code", new Dictionary<string, string>()),
        new RelationDeclaration("orders_item", "WorkOrder", "item", "Item"),
    ]);

    [Fact]
    public void A_complete_command_line_reads_the_store_token_from_the_environment()
    {
        var options = MaterializeOptions.Parse(Complete, v => v == "SAEM_STORE_TOKEN" ? "t0ken" : null);

        Assert.Equal(new MaterializeOptions("ontology.json", "sources.json", "g-plant", new Uri("https://example.org/ontology/"), new Uri("http://plant.test/"), null, "t0ken"), options);
    }

    [Fact]
    public void Changed_takes_no_value_and_once()
    {
        Assert.True(MaterializeOptions.Parse([.. Complete, "--changed"], _ => null).ChangedOnly);
        Assert.False(MaterializeOptions.Parse(Complete, _ => null).ChangedOnly);
        Assert.Throws<MaterializeUsageException>(() => MaterializeOptions.Parse([.. Complete, "--changed", "--changed"], _ => null));
    }

    [Theory]
    [InlineData("--group")]
    [InlineData("--store")]
    [InlineData("--base-iri")]
    public void A_missing_or_unknown_argument_is_a_usage_error(string left)
    {
        var without = Complete.Chunk(2).Where(p => p[0] != left).SelectMany(p => p).ToArray();

        Assert.Throws<MaterializeUsageException>(() => MaterializeOptions.Parse(without, _ => null));
        Assert.Throws<MaterializeUsageException>(() => MaterializeOptions.Parse([.. Complete, "--secret", "x"], _ => null));
        Assert.Throws<MaterializeUsageException>(() => MaterializeOptions.Parse([.. Complete, "--group", "g-office"], _ => null));
    }

    [Fact]
    public void A_sources_secret_is_named_after_its_system()
    {
        Assert.Equal("SAEM_SOURCE_SECRET_MES", MaterializeOptions.SecretVariable("mes"));
        Assert.Equal("SAEM_SOURCE_SECRET_PLANT_ERP_2", MaterializeOptions.SecretVariable("plant-erp.2"));
    }

    [Fact]
    public void Each_system_logs_in_as_the_groups_account_with_the_secret_from_the_environment()
    {
        using var sources = GroupSources.Load("""
            {
              "mes": { "postgres": "Host=mes.test;Database=mes", "user": "g_plant_pw" },
              "erp": { "mysql": "Server=erp.test;Database=erp", "user": "g_plant_pw" },
              "forms": { "morphdb": "http://forms.test", "projectId": "6f1a6f6e-0000-4000-8000-000000000001" }
            }
            """, v => v.StartsWith("SAEM_SOURCE_SECRET_", StringComparison.Ordinal) ? "s3cret" : null, "plant");

        Assert.Equal(["erp", "forms", "mes"], sources.Openers.Keys.Order(StringComparer.Ordinal));
    }

    /// <summary>Refused before anything is read: no secret set, a kind of source saem does not read, a login in the connection string, no login name, not an object of systems.</summary>
    [Theory]
    [InlineData("""{ "mes": { "postgres": "Host=mes.test", "user": "g" } }""", false)]
    [InlineData("""{ "mes": { "oracle": "x", "user": "g" } }""", true)]
    [InlineData("""{ "mes": { "postgres": "Host=mes.test;Username=root", "user": "g" } }""", true)]
    [InlineData("""{ "mes": { "postgres": "Host=mes.test" } }""", true)]
    [InlineData("""[ "mes" ]""", true)]
    public void A_source_without_its_secret_or_not_readable_is_refused_before_anything_is_read(string json, bool secretSet)
    {
        Assert.Throws<MaterializeUsageException>(() => GroupSources.Load(json, _ => secretSet ? "s3cret" : null, "plant"));
    }

    /// <summary>
    /// A SQLite system has no logins to tell people apart, so it names the one group it is visible to and needs no secret. The pass for
    /// that group opens it; a pass for another group is refused before anything is read, so its rows never become that group's edges.
    /// A check, which writes to no group, opens it.
    /// </summary>
    [Fact]
    public void A_sqlite_system_opens_only_for_the_group_it_is_visible_to()
    {
        const string json = """{ "log": { "sqlite": "/data/log.db", "visibleTo": "plant" } }""";

        using (var forPlant = GroupSources.Load(json, _ => null, "plant"))
        {
            Assert.Equal(["log"], forPlant.Openers.Keys);
        }

        using (var forCheck = GroupSources.Load(json, _ => null, group: null))
        {
            Assert.Equal(["log"], forCheck.Openers.Keys);
        }

        var refused = Assert.Throws<MaterializeUsageException>(() => GroupSources.Load(json, _ => null, "office"));
        Assert.Contains("'plant'", refused.Message, StringComparison.Ordinal);
        Assert.Contains("'office'", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A system with logins whose account is shared by more than one group (a declared source) is visible to one group only. Its entry may
    /// name that group: a pass for another group is then refused before anything is read, so the shared login cannot make edges in a
    /// group that may not see the rows. A check, which writes to no group, opens it, and an entry that names no group is read as before.
    /// </summary>
    [Theory]
    [InlineData("""{ "mes": { "postgres": "Host=mes.test;Database=mes", "user": "shared", "visibleTo": "plant" } }""")]
    [InlineData("""{ "mes": { "mysql": "Server=mes.test;Database=mes", "user": "shared", "visibleTo": "plant" } }""")]
    [InlineData("""{ "mes": { "morphdb": "http://mes.test", "projectId": "6f9619ff-8b86-d011-b42d-00c04fc964ff", "visibleTo": "plant" } }""")]
    public void A_system_that_names_its_group_opens_only_for_that_group(string json)
    {
        using (var forPlant = GroupSources.Load(json, _ => "s3cret", "plant"))
        {
            Assert.Equal(["mes"], forPlant.Openers.Keys);
        }

        using (var forCheck = GroupSources.Load(json, _ => "s3cret", group: null))
        {
            Assert.Equal(["mes"], forCheck.Openers.Keys);
        }

        var refused = Assert.Throws<MaterializeUsageException>(() => GroupSources.Load(json, _ => "s3cret", "office"));
        Assert.Contains("'plant'", refused.Message, StringComparison.Ordinal);
        Assert.Contains("'office'", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_sqlite_system_visible_to_no_group_is_refused()
    {
        var refused = Assert.Throws<MaterializeUsageException>(() => GroupSources.Load("""{ "log": { "sqlite": "/data/log.db" } }""", _ => null, group: null));
        Assert.Contains("visibleTo", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>A collected copy is read with an application's key, which tells no people apart: its entry names the one group it is visible to, and its key comes from the environment.</summary>
    [Fact]
    public void A_collected_copy_names_its_group_and_takes_its_key_from_the_environment()
    {
        const string json = """{ "ops": { "copy": "http://copy.test", "visibleTo": "plant" } }""";
        using (var forPlant = GroupSources.Load(json, name => name == "SAEM_SOURCE_SECRET_OPS" ? "key" : null, "plant"))
        {
            Assert.Equal(["ops"], forPlant.Openers.Keys);
        }

        Assert.Throws<MaterializeUsageException>(() => GroupSources.Load(json, _ => null, "plant"));
        Assert.Contains("'office'", Assert.Throws<MaterializeUsageException>(() => GroupSources.Load(json, _ => "key", "office")).Message, StringComparison.Ordinal);
        Assert.Contains("visibleTo", Assert.Throws<MaterializeUsageException>(() => GroupSources.Load("""{ "ops": { "copy": "http://copy.test" } }""", _ => "key", null)).Message, StringComparison.Ordinal);
    }

    /// <summary>A system read only as the person asking has no account here: it needs no secret, and a pass makes no edge from it — and still makes those that lead to it.</summary>
    [Fact]
    public void A_system_read_only_as_the_person_is_no_material_for_a_pass()
    {
        var ontology = Ontology.Ontology.Create(
        [
            new EntityTypeDeclaration("Trip", "trips", "Trips", "Id", new Dictionary<string, string> { ["order"] = "OrderNo" }),
            new EntityTypeDeclaration("Order", "erp", "orders", "no", new Dictionary<string, string> { ["trip"] = "trip_id" }),
            new RelationDeclaration("made_for", "Trip", "order", "Order", Inverse: "trips_of"),
            new RelationDeclaration("billed_to", "Order", "trip", "Trip"),
        ]);
        using var sources = GroupSources.Load("""{ "trips": { "readAs": "person" }, "erp": { "postgres": "Host=erp", "user": "u" } }""", name => name == "SAEM_SOURCE_SECRET_ERP" ? "s" : null, "plant");

        Assert.Equal(["erp"], sources.Openers.Keys);
        Assert.Equal(["billed_to"], sources.Materialized(ontology).Relations.Keys);
        Assert.Throws<MaterializeUsageException>(() => GroupSources.Load("""{ "trips": { "readAs": "group" } }""", _ => "s", "plant"));
        Assert.Throws<MaterializeUsageException>(() => GroupSources.Load("""{ "trips": { "readAs": "person", "odata": "http://trips.test" } }""", _ => "s", "plant"));
    }

    [Fact]
    public void An_OData_service_names_its_group_and_its_account_and_takes_the_secret_from_the_environment()
    {
        const string json = """{ "plan": { "odata": "http://plan.test/$data", "tokenEndpoint": "/token", "clientId": "saem", "visibleTo": "plant" } }""";
        using (var forPlant = GroupSources.Load(json, name => name == "SAEM_SOURCE_SECRET_PLAN" ? "s" : null, "plant"))
        {
            Assert.Equal(["plan"], forPlant.Openers.Keys);
        }

        Assert.Throws<MaterializeUsageException>(() => GroupSources.Load(json, _ => null, "plant"));
        Assert.Contains("'office'", Assert.Throws<MaterializeUsageException>(() => GroupSources.Load(json, _ => "s", "office")).Message, StringComparison.Ordinal);
        Assert.Contains("visibleTo", Assert.Throws<MaterializeUsageException>(() => GroupSources.Load(json.Replace(", \"visibleTo\": \"plant\"", "", StringComparison.Ordinal), _ => "s", null)).Message, StringComparison.Ordinal);
        Assert.Contains("clientId", Assert.Throws<MaterializeUsageException>(() => GroupSources.Load(json.Replace("clientId", "client", StringComparison.Ordinal), _ => "s", "plant")).Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A system's secret variable is its name with everything but letters and digits made «_» and the letters upper-cased, so two names
    /// can name the same variable. They would then log in with one secret, each as if it were its own: refused, naming both.
    /// </summary>
    [Theory]
    [InlineData("erp-1", "erp_1")]
    [InlineData("Erp", "erp")]
    public void Two_systems_whose_names_give_one_secret_variable_are_refused_naming_both(string first, string second)
    {
        var json = $$"""
            {
              "{{first}}": { "postgres": "Host=a.test;Database=a", "user": "g" },
              "{{second}}": { "postgres": "Host=b.test;Database=b", "user": "g" }
            }
            """;

        var refused = Assert.Throws<MaterializeUsageException>(() => GroupSources.Load(json, _ => "s3cret", "plant"));

        Assert.Contains($"'{first}'", refused.Message, StringComparison.Ordinal);
        Assert.Contains($"'{second}'", refused.Message, StringComparison.Ordinal);
        Assert.Contains(MaterializeOptions.SecretVariable(first), refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pass_writes_the_groups_edges_and_reports_what_it_did()
    {
        var formbase = new FakeFormbase();
        var output = new StringWriter();
        var openers = new Dictionary<string, SourceOpener>
        {
            ["mes"] = _ => ValueTask.FromResult<ISourceSession>(new Table([Row("WO-1", "I-100"), Row("WO-2", null)])),
        };

        var write = await MaterializeRun.RunAsync(Plant, openers, "g-plant", new EntityIris(new Uri("https://example.org/ontology/")), new FormbaseEdgeStore("g-plant", formbase.Client), null, output, TestContext.Current.CancellationToken);

        Assert.Equal(new EdgeWrite(1, 0, 0), write with { ReadFrom = null, RowsRead = 0 });
        Assert.Equal($"group g-plant: 1 edge(s) written, 0 unchanged, 0 retired; as of {write.ReadFrom:O}.", output.ToString().Trim());
    }

    /// <summary>
    /// Two rows under one key do not stop the pass: the entity gets no edge, the rest are written, and the pass says how many such
    /// entities it skipped and names them. A comparison afterwards says the same and agrees with what the pass wrote.
    /// </summary>
    [Fact]
    public async Task A_pass_over_rows_that_share_a_key_skips_that_entity_writes_the_rest_and_says_so()
    {
        var formbase = new FakeFormbase();
        var output = new StringWriter();
        var openers = new Dictionary<string, SourceOpener>
        {
            ["mes"] = _ => ValueTask.FromResult<ISourceSession>(new Table([Row("WO-1", "I-100"), Row("WO-1", "I-200"), Row("WO-2", "I-100")])),
        };
        var iris = new EntityIris(new Uri("https://example.org/ontology/"));

        var write = await MaterializeRun.RunAsync(Plant, openers, "g-plant", iris, new FormbaseEdgeStore("g-plant", formbase.Client), null, output, TestContext.Current.CancellationToken);
        var verified = new StringWriter();
        var agrees = await MaterializeRun.VerifyAsync(Plant, openers, "g-plant", iris, new FormbaseEdgeStore("g-plant", formbase.Client), null, verified, TestContext.Current.CancellationToken);

        Assert.Equal((1, 1), (write.Written, write.Contradictory));
        var lines = output.ToString().Trim().ReplaceLineEndings("\n").Split('\n');
        Assert.Equal($"group g-plant: 1 edge(s) written, 0 unchanged, 0 retired; 1 contradictory, skipped; as of {write.ReadFrom:O}.", lines[0]);
        Assert.Equal("group g-plant: more than one row is https://example.org/ontology/WorkOrder/WO-1, which 'orders_item' leaves; no edge is kept for it.", lines[1]);
        Assert.Equal(2, lines.Length);
        Assert.True(agrees.Agrees);
        Assert.Equal(1, agrees.Contradictory);
        Assert.Contains("1 contradictory", verified.ToString(), StringComparison.Ordinal);
        Assert.Contains("https://example.org/ontology/WorkOrder/WO-1", verified.ToString(), StringComparison.Ordinal);
    }

    /// <summary>An identity over a type whose rows share a key is still matched by the pass that skipped that entity's edge.</summary>
    [Fact]
    public async Task A_pass_over_rows_that_share_a_key_still_matches_its_identities()
    {
        var formbase = new FakeFormbase();
        var duplicates = Ontology.Ontology.Create(
        [
            .. Plant.EntityTypes.Values, .. Plant.Relations.Values,
            new IdentityDeclaration("same_order", "WorkOrder", "WorkOrder", IdentityDecision.Automatic) { Match = [new FieldPair("item", "item")] },
        ]);
        var openers = new Dictionary<string, SourceOpener>
        {
            ["mes"] = _ => ValueTask.FromResult<ISourceSession>(new Table([Row("WO-1", "I-100"), Row("WO-1", "I-200"), Row("WO-2", "I-100")])),
        };
        var output = new StringWriter();

        var write = await MaterializeRun.RunAsync(
            duplicates, openers, "g-plant", new EntityIris(new Uri("https://example.org/ontology/")),
            new FormbaseEdgeStore("g-plant", formbase.Client), new FormbaseIdentityStore("g-plant", formbase.Client), output, TestContext.Current.CancellationToken);

        Assert.Equal(1, write.Contradictory);
        Assert.Contains("identified thing(s)", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pass_with_a_store_for_identities_files_what_each_finds_after_the_edges()
    {
        var formbase = new FakeFormbase();
        var output = new StringWriter();
        var openers = new Dictionary<string, SourceOpener>
        {
            ["mes"] = _ => ValueTask.FromResult<ISourceSession>(new Table([Row("WO-1", "I-100"), Row("WO-2", "I-100"), Row("WO-3", "I-200")])),
        };
        var duplicates = Ontology.Ontology.Create(
        [
            .. Plant.EntityTypes.Values,
            .. Plant.Relations.Values,
            new IdentityDeclaration("same_order", "WorkOrder", "WorkOrder", IdentityDecision.Automatic) { Match = [new FieldPair("item", "item")] },
        ]);

        await MaterializeRun.RunAsync(
            duplicates, openers, "g-plant", new EntityIris(new Uri("https://example.org/ontology/")), new FormbaseEdgeStore("g-plant", formbase.Client), new FormbaseIdentityStore("g-plant", formbase.Client), output, TestContext.Current.CancellationToken);

        Assert.EndsWith(
            "group g-plant: 1 identified thing(s) — 1 new, 0 merged, 0 gone; 2 cross-reference(s) and 1 ground(s) written.",
            output.ToString().Trim(),
            StringComparison.Ordinal);
        Assert.Equal(
            ["https://example.org/ontology/WorkOrder/WO-1", "https://example.org/ontology/WorkOrder/WO-2"],
            Assert.Single(await new FormbaseIdentityStore("g-plant", formbase.Client).ReadAsync(TestContext.Current.CancellationToken)).Members);
    }

    [Fact]
    public async Task A_linkage_identity_is_left_out_until_fitted_then_scored_with_the_kept_fit_and_verified()
    {
        var formbase = new FakeFormbase();
        var sources = IdentityLinkerTests.Sources();
        var openers = new Dictionary<string, SourceOpener>
        {
            ["mes"] = cancellationToken => sources.OpenAsync("mes", cancellationToken),
            ["erp"] = cancellationToken => sources.OpenAsync("erp", cancellationToken),
        };
        var linked = Ontology.Ontology.Create(
        [
            IdentityLinkerTests.Supplier, IdentityLinkerTests.Vendor, IdentityLinkerTests.Names, IdentityLinkerTests.Same(IdentityDecision.Automatic),
        ]);
        var iris = new EntityIris(new Uri("https://example.org/ontology/"));
        var store = new FormbaseIdentityStore("g-plant", formbase.Client);
        var ct = TestContext.Current.CancellationToken;

        var before = new StringWriter();
        await MaterializeRun.RunAsync(linked, openers, "g-plant", iris, new FormbaseEdgeStore("g-plant", formbase.Client), store, before, ct);
        Assert.Contains("group g-plant: identity 'same_supplier' left out — no fit is kept for it — run the fit first.", before.ToString(), StringComparison.Ordinal);
        Assert.Empty(await store.ReadAsync(ct));

        var fitted = new StringWriter();
        Assert.True(await FitRun.RunAsync(linked, "same_supplier", openers, "g-plant", iris, store, DateTimeOffset.UnixEpoch, fitted, ct));
        Assert.StartsWith("group g-plant: 'same_supplier' fitted on 24 entities, 144 pair(s) — converged;", fitted.ToString(), StringComparison.Ordinal);
        Assert.Equal(DateTimeOffset.UnixEpoch, (await store.FitsAsync(ct))["same_supplier"].FittedAt);

        var after = new StringWriter();
        await MaterializeRun.RunAsync(linked, openers, "g-plant", iris, new FormbaseEdgeStore("g-plant", formbase.Client), store, after, ct);
        Assert.DoesNotContain("left out", after.ToString(), StringComparison.Ordinal);
        Assert.Equal(8, (await store.ReadAsync(ct)).Count);
        Assert.All(formbase.Type("identity_grounds").Rows, r => Assert.Equal("supplier-names", (string?)r.Body!["rule"]));

        var verified = new StringWriter();
        Assert.True((await MaterializeRun.VerifyAsync(linked, openers, "g-plant", iris, new FormbaseEdgeStore("g-plant", formbase.Client), store, verified, ct)).Agrees);

        // The identity dropped from the catalog leaves no fit behind.
        await MaterializeRun.RunAsync(
            Ontology.Ontology.Create([IdentityLinkerTests.Supplier, IdentityLinkerTests.Vendor]), openers, "g-plant", iris, new FormbaseEdgeStore("g-plant", formbase.Client), store, new StringWriter(), ct);
        Assert.Empty(await store.FitsAsync(ct));
    }

    [Theory]
    [InlineData(new[] { "--catalog", "c" }, "--identity <name> is required.")]
    [InlineData(new[] { "--identity", "same", "--changed" }, "--base-iri is required.")]
    public void A_fit_command_line_names_its_identity_and_reads_whole(string[] args, string message)
    {
        Assert.Equal(message, Assert.Throws<MaterializeUsageException>(() => FitRun.Parse(args, _ => null)).Message);
        Assert.Equal(
            "--changed reads part of a table; a fit reads both types whole.",
            Assert.Throws<MaterializeUsageException>(() => FitRun.Parse([.. Complete, "--identity", "same", "--changed"], _ => null)).Message);
        Assert.Equal("same", FitRun.Parse([.. Complete, "--identity", "same"], _ => null).Identity);
    }

    [Fact]
    public async Task A_claim_from_the_command_line_says_whose_the_store_was()
    {
        var formbase = new FakeFormbase();
        var output = new StringWriter();
        async Task Claim(params string[] args) =>
            await ClaimRun.RunAsync(ClaimRun.Parse([.. args, "--store", "http://store.test"], _ => null), formbase.Client, output, TestContext.Current.CancellationToken);

        await Claim("--group", "g-plant");
        await Claim("--group", "g-plant");
        await Assert.ThrowsAsync<GroupMarkException>(() => Claim("--group", "g-factory"));
        await Claim("--group", "g-factory", "--from", "g-plant");

        Assert.Equal(
            [
                "group g-plant: the store named no group and is now this group's.",
                "group g-plant: the store is already this group's.",
                "group g-factory: the store was the group g-plant's and is now this group's.",
            ],
            output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    [Theory]
    [InlineData(new[] { "--store", "http://s" }, "--group is required.")]
    [InlineData(new[] { "--group", "g" }, "--store is required.")]
    [InlineData(new[] { "--group", "g", "--store", "ftp://s" }, "--store takes an http(s) address, not 'ftp://s'.")]
    [InlineData(new[] { "--group", "g", "--store", "http://s", "--from" }, "--from needs a value.")]
    [InlineData(new[] { "--group", "g", "--store", "http://s", "--catalog", "c" }, "Unknown argument '--catalog'.")]
    public void A_claim_command_line_that_is_incomplete_is_refused(string[] args, string message)
    {
        Assert.Equal(message, Assert.Throws<MaterializeUsageException>(() => ClaimRun.Parse(args, _ => null)).Message);
    }

    [Fact]
    public async Task A_judgment_from_the_command_line_is_filed_as_the_persons_ground()
    {
        var formbase = new FakeFormbase();
        var options = JudgeRun.Parse(
            ["--catalog", "c.json", "--group", "g-plant", "--store", "http://store.test", "--base-iri", "https://example.org/ontology/", "--identity", "same_order", "--first", "https://example.org/ontology/WorkOrder/2", "--second", "https://example.org/ontology/WorkOrder/1", "--different", "--by", "p-3"],
            name => name == "SAEM_STORE_TOKEN" ? "k" : null);
        var duplicates = Ontology.Ontology.Create(
        [
            .. Plant.EntityTypes.Values,
            new IdentityDeclaration("same_order", "WorkOrder", "WorkOrder", IdentityDecision.Automatic) { Match = [new FieldPair("item", "item")] },
        ]);
        var output = new StringWriter();

        await JudgeRun.RunAsync(duplicates, options, new FormbaseIdentityStore("g-plant", formbase.Client), DateTimeOffset.UnixEpoch, output, TestContext.Current.CancellationToken);

        Assert.Equal((new Uri("http://store.test/"), "k", false), (options.Store, options.StoreToken, options.Same));
        var ground = Assert.Single(formbase.Type("identity_grounds").Rows);
        Assert.Equal("same_order https://example.org/ontology/WorkOrder/1 https://example.org/ontology/WorkOrder/2 person", ground.Key);
        Assert.Equal(("0", "p-3"), ((string?)ground.Body!["score"], (string?)ground.Body["judged_by"]));
        Assert.Equal("same_order: https://example.org/ontology/WorkOrder/2 and https://example.org/ontology/WorkOrder/1 judged two things by p-3; the next pass takes it in.", output.ToString().Trim());
    }

    [Theory]
    [InlineData(new[] { "--catalog", "c", "--group", "g", "--store", "http://s", "--base-iri", "https://example.org/", "--identity", "i", "--first", "a", "--second", "b", "--by", "p" }, "--same or --different is required.")]
    [InlineData(new[] { "--catalog", "c", "--group", "g", "--store", "http://s", "--base-iri", "https://example.org/", "--identity", "i", "--first", "a", "--second", "b", "--same", "--different", "--by", "p" }, "--same and --different are given more than once together.")]
    [InlineData(new[] { "--catalog", "c", "--group", "g", "--store", "ftp://s", "--base-iri", "https://example.org/", "--identity", "i", "--first", "a", "--second", "b", "--same", "--by", "p" }, "--store takes an http(s) address, not 'ftp://s'.")]
    [InlineData(new[] { "--catalog", "c", "--group", "g", "--store", "http://s", "--base-iri", "https://example.org/", "--identity", "i", "--first", "a", "--second", "b", "--same" }, "--by is required.")]
    [InlineData(new[] { "--catalog", "c", "--store", "http://s", "--base-iri", "https://example.org/", "--identity", "i", "--first", "a", "--second", "b", "--same", "--by", "p" }, "--group is required.")]
    [InlineData(new[] { "--catalog", "c", "--group", "g", "--store", "http://s", "--identity", "i", "--first", "a", "--second", "b", "--same", "--by", "p" }, "--base-iri is required.")]
    [InlineData(new[] { "--catalog", "c", "--group", "g", "--store", "http://s", "--base-iri", "relative/path", "--identity", "i", "--first", "a", "--second", "b", "--same", "--by", "p" }, "--base-iri takes an absolute IRI, not 'relative/path'.")]
    public void A_judge_command_line_that_is_incomplete_is_refused(string[] args, string message)
    {
        Assert.Equal(message, Assert.Throws<MaterializeUsageException>(() => JudgeRun.Parse(args, _ => null)).Message);
    }

    /// <summary>A system missing from the sources file is found before the pass, so the store is not left half replaced.</summary>
    [Fact]
    public async Task A_relation_leaving_a_system_the_sources_do_not_name_is_refused_before_the_store_is_touched()
    {
        var formbase = new FakeFormbase();

        await Assert.ThrowsAsync<MaterializeUsageException>(() => MaterializeRun.RunAsync(
            Plant, new Dictionary<string, SourceOpener>(), "g-plant", new EntityIris(new Uri("https://example.org/ontology/")), new FormbaseEdgeStore("g-plant", formbase.Client), new FormbaseIdentityStore("g-plant", formbase.Client), TextWriter.Null, TestContext.Current.CancellationToken));
        Assert.Empty(formbase.Requests);
    }

    private static SourceRow Row(string key, string? item) =>
        new(key, new Dictionary<string, JsonElement> { ["item_code"] = JsonSerializer.SerializeToElement(item) });

    private sealed class Table(List<SourceRow> rows) : ISourceSession
    {
        public ValueTask<IReadOnlyList<SourceRow>> ReadAsync(string table, KeyParts keyColumn, KeyParts key, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ValueTask<IReadOnlyList<SourceRow>> FindAsync(string table, KeyParts keyColumn, KeyParts column, KeyParts value, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<SourceRow> ScanAsync(string table, KeyParts keyColumn, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
            rows.ToAsyncEnumerable();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
