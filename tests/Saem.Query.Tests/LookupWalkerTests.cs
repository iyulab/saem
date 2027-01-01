using System.Text.Json;
using Saem.Contracts;
using Saem.Ontology;
using Xunit;

namespace Saem.Query.Tests;

/// <summary>
/// The walk over two systems, with the sources replaced by tables in memory and each person's view
/// of them decided the way a source decides it — rows the person may not see are simply not there.
/// A work order in the MES names an item; the ERP holds the item and its supplier. Supplier S-2's
/// name is a canary only alice may see.
/// </summary>
public class LookupWalkerTests
{
    private const string Canary = "CANARY-91c4-supplier-two";

    private static readonly Declaration[] Rig =
    [
        new EntityTypeDeclaration("WorkOrder", "mes", "work_orders", "wo_no", new Dictionary<string, string> { ["item"] = "item_code", ["quantity"] = "qty" }),
        new EntityTypeDeclaration("Item", "erp", "visible_items", "item_code", new Dictionary<string, string> { ["name"] = "item_name", ["supplier"] = "supplier_id" }),
        new EntityTypeDeclaration("Supplier", "erp", "visible_suppliers", "supplier_id", new Dictionary<string, string> { ["name"] = "supplier_name" }),
        // Form documents projected into rows: keyed by what each one is, cited by the document read.
        new EntityTypeDeclaration("Inspection", "forms", "inspections", "inspection_no", new Dictionary<string, string> { ["finding"] = "finding" }, ["fb_doc_id"]),
        new EntityTypeDeclaration("Defect", "forms", "inspection_defects", "defect_no", new Dictionary<string, string> { ["part"] = "part" }, ["fb_doc_id", "fb_row"]),
        new RelationDeclaration("orders_item", "WorkOrder", "item", "Item", Inverse: "ordered_by"),
        new RelationDeclaration("supplied_by", "Item", "supplier", "Supplier"),
        // The MES keeps its own materials; the identity holds which ERP item each is.
        new EntityTypeDeclaration("Material", "mes", "materials", "mat_no", new Dictionary<string, string> { ["name"] = "mat_name" }),
        new IdentityDeclaration("same_item", "Material", "Item", IdentityDecision.Automatic) { Match = [new FieldPair("name", "name")] },
    ];

    private static readonly DateTimeOffset ReadAt = new(2026, 10, 25, 2, 0, 0, TimeSpan.Zero);

    private static readonly LookupWalker Walker = new(new FixedCatalog(Ontology.Ontology.Create(Rig)), new FixedClock(ReadAt));

    // Every row of the sources, and who may see it.
    private static readonly (string System, string Table, string Key, Dictionary<string, object?> Values, string[] SeenBy)[] Rows =
    [
        ("mes", "work_orders", "WO-1", new() { ["item_code"] = "I-100", ["qty"] = 50 }, ["alice", "bob"]),
        ("mes", "work_orders", "WO-2", new() { ["item_code"] = "I-200", ["qty"] = 20 }, ["alice", "bob"]),
        ("mes", "work_orders", "WO-3", new() { ["item_code"] = "I-100", ["qty"] = 10 }, ["alice"]),
        ("mes", "work_orders", "WO-4", new() { ["item_code"] = null, ["qty"] = 5 }, ["alice"]),
        ("erp", "visible_items", "I-100", new() { ["item_name"] = "Bracket", ["supplier_id"] = "S-1" }, ["alice", "bob"]),
        ("erp", "visible_items", "I-200", new() { ["item_name"] = "Gasket", ["supplier_id"] = "S-2" }, ["alice", "bob"]),
        ("erp", "visible_suppliers", "S-1", new() { ["supplier_name"] = "Hanbit Parts" }, ["alice", "bob"]),
        ("erp", "visible_suppliers", "S-2", new() { ["supplier_name"] = Canary }, ["alice"]),
        ("forms", "inspections", "IN-7", new() { ["finding"] = "dent", ["fb_doc_id"] = "0f8e2c4a-1b2d-4c6e-9a0b-7d5e3f1a2b4c" }, ["alice"]),
        ("forms", "inspection_defects", "D-1", new() { ["part"] = "left door", ["fb_doc_id"] = "0f8e2c4a-1b2d-4c6e-9a0b-7d5e3f1a2b4c", ["fb_row"] = 1 }, ["alice"]),
        // A number-keyed table reads its key back as the integer's text, as a source's key::text does.
        ("mes", "parts", "7", new() { ["part_name"] = "Valve" }, ["alice"]),
        ("mes", "jobs", "J-1", new() { ["part_ref"] = "0007" }, ["alice"]),
        ("mes", "materials", "M-1", new() { ["mat_name"] = "Bracket" }, ["alice", "bob"]),
        ("mes", "materials", "M-2", new() { ["mat_name"] = "Bracket (old code)" }, ["alice"]),
        // Two rows under one key of the column their type declares as its key.
        ("mes", "readings", "R-1", new() { ["line"] = "L-1", ["value"] = 4 }, ["alice"]),
        ("mes", "readings", "R-1", new() { ["line"] = "L-1", ["value"] = 6 }, ["alice"]),
        ("mes", "readings", "R-2", new() { ["line"] = "L-2", ["value"] = 8 }, ["alice"]),
        ("mes", "samples", "SM-1", new() { ["reading_ref"] = "R-1" }, ["alice"]),
        // Tasks of one plan: one names its work order, two name none, one names an order alice's source does not show her.
        ("mes", "tasks", "T-1", new() { ["plan_ref"] = "P-1", ["order_ref"] = "WO-1" }, ["alice"]),
        ("mes", "tasks", "T-2", new() { ["plan_ref"] = "P-1", ["order_ref"] = null }, ["alice"]),
        ("mes", "tasks", "T-3", new() { ["plan_ref"] = "P-2", ["order_ref"] = null }, ["alice"]),
        ("mes", "tasks", "T-4", new() { ["plan_ref"] = "P-2", ["order_ref"] = "WO-404" }, ["alice"]),
        // Form documents projected into rows, some with a column the projection left empty.
        ("forms", "checks", "C-1", new() { ["result"] = null, ["wo_ref"] = "WO-1", ["note"] = "by hand", ["fb_doc_id"] = "7A1D4B90-3E2F-4C88-B5D1-6F0E2A9C1B37" }, ["alice"]),
        ("forms", "checks", "C-2", new() { ["result"] = null, ["wo_ref"] = null, ["note"] = null, ["fb_doc_id"] = "0f3c1e2a-1c4d-4e6a-9a11-2b7c9d0e4f55" }, ["alice"]),
        ("forms", "checks", "C-3", new() { ["result"] = "pass", ["wo_ref"] = "WO-1", ["note"] = null, ["fb_doc_id"] = "c0ffee00-0000-4000-8000-000000000003" }, ["alice"]),
        // Lines of an order, and what was received against them: a line says its unit, a receipt's stands on its line.
        ("mes", "lines", "LN-9", new() { ["order_ref"] = "O-1", ["seq"] = "10", ["qty"] = 4, ["unit"] = "EA", ["state"] = "D" }, ["alice", "bob"]),
        ("mes", "lines", "LN-5", new() { ["order_ref"] = "O-1", ["seq"] = "9", ["qty"] = 2.5, ["unit"] = "kg", ["state"] = "X" }, ["alice"]),
        ("mes", "lines", "LN-1", new() { ["order_ref"] = "O-1", ["seq"] = null, ["qty"] = 7, ["unit"] = " ", ["state"] = null }, ["alice"]),
        ("mes", "orders", "O-1", new() { ["title"] = "Table" }, ["alice", "bob"]),
        ("erp", "receipts", "R-1", new() { ["line_ref"] = "LN-5", ["count"] = 2, ["weight"] = 8 }, ["alice", "bob"]),
        ("erp", "receipts", "R-2", new() { ["line_ref"] = null, ["count"] = 3, ["weight"] = null }, ["alice", "bob"]),
        ("forms", "loose_checks", "L-1", new() { ["result"] = null }, ["alice"]),
    ];

    private static readonly Declaration[] Checks =
    [
        new EntityTypeDeclaration("WorkOrder", "mes", "work_orders", "wo_no", new Dictionary<string, string> { ["quantity"] = "qty" }),
        new EntityTypeDeclaration("Check", "forms", "checks", "check_no", new Dictionary<string, string> { ["result"] = "result", ["order"] = "wo_ref", ["note"] = "note" }, ["fb_doc_id"]),
        // Cited by its key: nothing says which document a row is.
        new EntityTypeDeclaration("LooseCheck", "forms", "loose_checks", "check_no", new Dictionary<string, string> { ["result"] = "result" }),
        new RelationDeclaration("check_of", "Check", "order", "WorkOrder", Inverse: "checked_by"),
    ];

    // What the projection of `checks` left out: C-1's result, and everything C-2's document holds.
    private static Projections Skipping(SourceProjection? behind = SourceProjection.Incomplete) => new(
        behind is { } state ? new() { [("forms", "checks")] = state } : [],
        new()
        {
            [("forms", "checks")] =
            [
                ("7a1d4b90-3e2f-4c88-b5d1-6f0e2a9c1b37", "result"),
                ("0f3c1e2a-1c4d-4e6a-9a11-2b7c9d0e4f55", "result"), ("0f3c1e2a-1c4d-4e6a-9a11-2b7c9d0e4f55", "wo_ref"), ("0f3c1e2a-1c4d-4e6a-9a11-2b7c9d0e4f55", "note"),
                // Another person's document: never matched, never passed on.
                ("deadbeef-0000-4000-8000-00000000000f", "result"),
            ],
            [("forms", "loose_checks")] = [("L-1", "result")],
        });

    private static LookupWalker Checking(IProjectionStates? projections) =>
        new(new FixedCatalog(Ontology.Ontology.Create(Checks)), new FixedClock(ReadAt), projections: projections);

    private static Task<LookupAnswer> Check(IProjectionStates? projections, string key, params string[] read) =>
        Checking(projections).RunAsync(new LookupCall(new EntityKey("Check", key), [], read), new FakeSessions("alice"), TestContext.Current.CancellationToken);

    /// <summary>
    /// A column the projection left empty though the form document holds a value is not that the field is empty. No claim is stated
    /// for it; the answer says the field was read and is not stated, why, and which record to read — the one a claim would have cited.
    /// </summary>
    [Theory]
    [InlineData(SourceProjection.Incomplete)]
    [InlineData(SourceProjection.Stale)]
    public async Task A_value_the_projection_left_out_of_its_column_is_not_stated_as_empty(SourceProjection behind)
    {
        var answer = Assert.IsType<Answered>(await Check(Skipping(behind), "C-1", "result", "note"));

        var stated = Assert.Single(answer.Claims);
        Assert.Equal(("note", "by hand"), (stated.Field, stated.Value.GetString()));
        var unread = Assert.Single(answer.Unread!);
        Assert.Equal((new EntityKey("Check", "C-1"), "result", UnreadReason.SkippedAtProjection), (unread.Entity, unread.Field, unread.Reason));
        Assert.Equal(stated.Sources, unread.Sources);
        Assert.Equal(("forms", "checks", "7A1D4B90-3E2F-4C88-B5D1-6F0E2A9C1B37", behind), (unread.Sources[0].System, unread.Sources[0].Table, unread.Sources[0].Record, unread.Sources[0].Projection));
    }

    /// <summary>An entity whose every asked field was left out is still found: an answer with no claim, not a refusal.</summary>
    [Fact]
    public async Task An_entity_whose_every_asked_field_was_left_out_is_answered_with_no_claim()
    {
        var answer = Assert.IsType<Answered>(await Check(Skipping(), "C-2", "result", "note"));

        Assert.Empty(answer.Claims);
        Assert.Equal(["result", "note"], answer.Unread!.Select(u => u.Field));
        var wire = JsonSerializer.SerializeToElement<LookupAnswer>(answer, ContractJson.Default.LookupAnswer);
        Assert.Equal(0, wire.GetProperty("claims").GetArrayLength());
        Assert.Equal("skippedAtProjection", wire.GetProperty("unread")[0].GetProperty("reason").GetString());
    }

    /// <summary>An empty column nothing lists as left out is an empty field, stated as one — as is every empty column where no projection is known.</summary>
    [Fact]
    public async Task An_empty_column_the_projection_did_not_leave_out_is_stated_as_empty()
    {
        var listedElsewhere = Assert.IsType<Answered>(await Check(Skipping(), "C-3", "result", "note"));
        var noProjectionKnown = Assert.IsType<Answered>(await Check(null, "C-1", "result"));

        Assert.Null(listedElsewhere.Unread);
        Assert.Equal(JsonValueKind.Null, listedElsewhere.Claims.Single(c => c.Field == "note").Value.ValueKind);
        Assert.Null(noProjectionKnown.Unread);
        Assert.Equal(JsonValueKind.Null, Assert.Single(noProjectionKnown.Claims).Value.ValueKind);
    }

    /// <summary>What a projection left out is asked for once a lookup, and only when a row holds an empty column for a field it was asked.</summary>
    [Fact]
    public async Task What_a_projection_left_out_is_asked_only_when_an_asked_field_is_empty_and_once()
    {
        var nothingEmpty = Skipping();
        await Check(nothingEmpty, "C-1", "note");
        var twoEmpty = Skipping();
        await Check(twoEmpty, "C-2", "result", "note");

        Assert.Empty(nothingEmpty.AskedForSkippedValues);
        Assert.Single(twoEmpty.AskedForSkippedValues);
    }

    /// <summary>A type cited by its key names no document, so nothing says a row's empty column is a value left out: it is stated as empty, and nothing is asked.</summary>
    [Fact]
    public async Task A_type_that_cites_no_document_states_an_empty_column_as_empty()
    {
        var projections = Skipping();

        var answer = Assert.IsType<Answered>(await Checking(projections).RunAsync(
            new LookupCall(new EntityKey("LooseCheck", "L-1"), [], ["result"]), new FakeSessions("alice"), TestContext.Current.CancellationToken));

        Assert.Null(answer.Unread);
        Assert.Empty(projections.AskedForSkippedValues);
    }

    /// <summary>
    /// A value the projection left out cannot be followed, and is not said to be empty: the walk stops there and names the document
    /// that holds it. One a start is named by finds nothing, for now.
    /// </summary>
    [Fact]
    public async Task A_left_out_value_a_relation_leaves_through_stops_the_walk_and_is_not_called_empty()
    {
        var followed = await Checking(Skipping()).RunAsync(
            new LookupCall(new EntityKey("Check", "C-2"), ["check_of"], ["quantity"]), new FakeSessions("alice"), TestContext.Current.CancellationToken);
        var named = await Checking(Skipping()).RunAsync(
            new LookupCall(new LookupStart("Check", where: new FieldMatch("result", "pass by hand")), [], ["note"]), new FakeSessions("alice"), TestContext.Current.CancellationToken);

        Assert.Equal((RefusalReason.NothingToFollow, 1), (Assert.IsType<Refused>(followed).Refusal.Reason, Assert.IsType<Refused>(followed).Refusal.AtHop));
        var stopped = Assert.Single(followed.Stopped!);
        Assert.Equal((UnreadReason.SkippedAtProjection, "0f3c1e2a-1c4d-4e6a-9a11-2b7c9d0e4f55"), (stopped.Unread, stopped.Source.Record));
        Assert.Equal((RefusalReason.NoVisibleResult, 0), (Assert.IsType<Refused>(named).Refusal.Reason, Assert.IsType<Refused>(named).Refusal.AtHop));
    }

    /// <summary>An entity reached by two ways is one entity: its field that is not stated is said so once.</summary>
    [Fact]
    public async Task A_field_not_stated_of_an_entity_reached_two_ways_is_said_once()
    {
        var edges = new Partitions { ["g-a"] = [("check_of", "WO-1", "C-1")], ["g-b"] = [("check_of", "WO-1", "C-1"), ("check_of", "WO-1", "C-3")] };

        var answer = Assert.IsType<Answered>(await Checking(Skipping()).RunAsync(
            new LookupCall(new EntityKey("WorkOrder", "WO-1"), ["checked_by"], ["result"]), new FakeSessions("alice"), edges, TestContext.Current.CancellationToken));

        Assert.Equal(new EntityKey("Check", "C-1"), Assert.Single(answer.Unread!).Entity);
        Assert.Equal(new EntityKey("Check", "C-3"), Assert.Single(answer.Claims).Entity);
    }

    private static readonly LookupWalker Measured = new(new FixedCatalog(Ontology.Ontology.Create(
    [
        new EntityTypeDeclaration("Reading", "mes", "readings", "reading_no", new Dictionary<string, string> { ["line"] = "line", ["value"] = "value" }),
        new EntityTypeDeclaration("Sample", "mes", "samples", "sample_no", new Dictionary<string, string> { ["reading"] = "reading_ref" }),
        new RelationDeclaration("taken_as", "Sample", "reading", "Reading"),
    ])), new FixedClock(ReadAt));

    /// <summary>
    /// A key that more than one row answers is neither a refusal nor a source that failed: the declaration says the column names one
    /// row and the data says otherwise. Said as that, wherever the walk meets it, and never with the key.
    /// </summary>
    [Theory]
    [InlineData("by its key")]
    [InlineData("by a field whose matches share one key")]
    [InlineData("by a field one row matches, whose key another row shares")]
    [InlineData("at the end of a relation")]
    public async Task A_key_that_more_than_one_row_answers_is_a_mismatch_of_the_declaration_and_the_data(string reached)
    {
        var sessions = new FakeSessions("alice");
        LookupCall call = reached switch
        {
            "by its key" => new(new EntityKey("Reading", "R-1"), [], ["value"]),
            "by a field whose matches share one key" => new(new LookupStart("Reading", where: new FieldMatch("line", "L-1")), [], ["value"]),
            "by a field one row matches, whose key another row shares" => new(new LookupStart("Reading", where: new FieldMatch("value", "4")), [], ["line"]),
            _ => new(new EntityKey("Sample", "SM-1"), ["taken_as"], ["value"]),
        };

        var thrown = await Assert.ThrowsAsync<AmbiguousKeyException>(() => Measured.RunAsync(call, sessions, TestContext.Current.CancellationToken));

        Assert.Equal(("Reading", "reading_no"), (thrown.Type, thrown.KeyColumn));
        Assert.Contains("'reading_no' as the key of 'Reading'", thrown.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("R-1", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_one_row_answers_is_read_beside_keys_that_are_not()
    {
        var answer = Assert.IsType<Answered>(await Measured.RunAsync(new LookupCall(new EntityKey("Reading", "R-2"), [], ["value"]), new FakeSessions("alice"), TestContext.Current.CancellationToken));

        Assert.Equal(8, Assert.Single(answer.Claims).Value.GetInt32());
    }

    private static Task<LookupAnswer> Run(ISourceSessions sessions, string start, string key, string[] path, string[] read) =>
        Walker.RunAsync(new LookupCall(new EntityKey(start, key), path, read), sessions, TestContext.Current.CancellationToken);

    private static Task<LookupAnswer> Find(FakeSessions sessions, string start, string field, string value, string[] path, string[] read, LookupWalker? walker = null) =>
        (walker ?? Walker).RunAsync(new LookupCall(new LookupStart(start, where: new FieldMatch(field, value)), path, read), sessions, TestContext.Current.CancellationToken);

    // Jobs name their part by a zero-padded code; parts are keyed by the number it spells.
    private static readonly LookupWalker Numbered = new(new FixedCatalog(Ontology.Ontology.Create(
    [
        new EntityTypeDeclaration("Job", "mes", "jobs", "job_no", new Dictionary<string, string> { ["part"] = "part_ref" }),
        new EntityTypeDeclaration("Part", "mes", "parts", "part_no", new Dictionary<string, string> { ["name"] = "part_name" }) { KeyKind = KeyKind.Number },
        new RelationDeclaration("uses_part", "Job", "part", "Part", Inverse: "used_by"),
    ])), new FixedClock(ReadAt));

    /// <summary>A number key is read as the integer it spells: a job's «0007» reaches part 7, and a caller's «007» starts there.</summary>
    [Fact]
    public async Task A_number_key_is_followed_and_started_from_as_the_integer_it_spells()
    {
        var forward = await Numbered.RunAsync(new LookupCall(new EntityKey("Job", "J-1"), ["uses_part"], ["name"]), new FakeSessions("alice"), TestContext.Current.CancellationToken);
        var started = await Numbered.RunAsync(new LookupCall(new EntityKey("Part", "007"), [], ["name"]), new FakeSessions("alice"), TestContext.Current.CancellationToken);

        var claim = Assert.Single(Assert.IsType<Answered>(forward).Claims);
        Assert.Equal(new EntityKey("Part", "7"), claim.Entity);
        Assert.Equal(new EntityKey("Part", "7"), Assert.Single(claim.Paths[0]).To);
        Assert.Equal("Valve", Assert.Single(Assert.IsType<Answered>(started).Claims).Value.GetString());
    }

    /// <summary>Defect #12: walked backwards, a job whose field spells the part «0007» still leads to part 7 — it was silently dropped as text.</summary>
    [Fact]
    public async Task Walked_backwards_a_zero_padded_reference_to_a_number_key_still_leads_there()
    {
        var edges = new Partitions { ["g-plant"] = [("uses_part", "7", "J-1")] };

        var answer = await Numbered.RunAsync(new LookupCall(new EntityKey("Part", "0007"), ["used_by"], ["part"]), new FakeSessions("alice"), edges, TestContext.Current.CancellationToken);

        Assert.Equal(["J-1"], Assert.IsType<Answered>(answer).Claims.Select(c => c.Entity.Key));
        Assert.False(answer.Partitions![0].Blocked);
    }

    // Suppliers walked back to the items they supply, and on to the work orders that order those items.
    private static readonly Declaration[] BothWays =
    [
        .. Rig.Where(d => d is not RelationDeclaration { Name: "supplied_by" }),
        new RelationDeclaration("supplied_by", "Item", "supplier", "Supplier", Inverse: "supplies"),
    ];

    private static readonly Partitions Plant2 = new()
    {
        ["g-plant"] = [("supplied_by", "S-1", "I-100"), ("orders_item", "I-100", "WO-1"), ("orders_item", "I-100", "WO-3")],
    };

    private static LookupWalker Walking(int max = LookupWalker.DefaultMaxCandidatesPerStep) =>
        new(new FixedCatalog(Ontology.Ontology.Create(BothWays)), new FixedClock(ReadAt), maxCandidatesPerStep: max);

    /// <summary>Two steps walked backwards — every intermediate entity is read again as the person, and each answer carries the whole way back.</summary>
    [Fact]
    public async Task Two_steps_walked_backwards_answer_each_entity_the_way_back_reaches()
    {
        var answer = await Back(new FakeSessions("alice"), Plant2, "Supplier", "S-1", ["supplies", "ordered_by"], ["quantity"], Walking());

        var claims = Assert.IsType<Answered>(answer).Claims;
        Assert.Equal([("WO-1", 50), ("WO-3", 10)], claims.Select(c => (c.Entity.Key, c.Value.GetInt32())));
        Assert.Equal(["supplies", "ordered_by"], claims[0].Paths[0].Select(h => h.Relation));
        Assert.Equal(new EntityKey("Item", "I-100"), claims[0].Paths[0][0].To);
        Assert.All(claims[0].Paths[0], h => Assert.Equal("g-plant", h.Partition));
        Assert.Equal([new PartitionRead("g-plant", null, Blocked: false, Incomplete: false)], answer.Partitions);
    }

    /// <summary>The person's own reads still decide at every step: bob does not see WO-3, so the partition is blocked and WO-1 alone is answered.</summary>
    [Fact]
    public async Task Each_step_walked_backwards_keeps_only_what_the_person_reads()
    {
        var answer = await Back(new FakeSessions("bob"), Plant2, "Supplier", "S-1", ["supplies", "ordered_by"], ["quantity"], Walking());

        Assert.Equal(["WO-1"], Assert.IsType<Answered>(answer).Claims.Select(c => c.Entity.Key));
        Assert.True(Assert.Single(answer.Partitions!).Blocked);
    }

    /// <summary>An intermediate entity the person cannot read ends that way back there — and only that one.</summary>
    [Fact]
    public async Task An_intermediate_entity_the_person_cannot_read_ends_its_way_back()
    {
        var edges = new Partitions { ["g-plant"] = [("supplied_by", "S-1", "I-999"), .. Plant2["g-plant"]] };

        var answer = await Back(new FakeSessions("alice"), edges, "Supplier", "S-1", ["supplies", "ordered_by"], ["quantity"], Walking());

        Assert.Equal(["WO-1", "WO-3"], Assert.IsType<Answered>(answer).Claims.Select(c => c.Entity.Key));
        Assert.True(Assert.Single(answer.Partitions!).Blocked);
        Assert.DoesNotContain("I-999", string.Join(' ', answer.Partitions![0].Statements), StringComparison.Ordinal);
    }

    /// <summary>A step walked backwards, then forwards: the walk goes on from each entity the backward step reached.</summary>
    [Fact]
    public async Task A_forward_step_goes_on_from_each_entity_a_backward_step_reached()
    {
        var answer = await Back(new FakeSessions("alice"), Plant2, "Supplier", "S-1", ["supplies", "supplied_by"], ["name"], Walking());

        var claim = Assert.Single(Assert.IsType<Answered>(answer).Claims);
        Assert.Equal(new EntityKey("Supplier", "S-1"), claim.Entity);
        Assert.Equal(["supplies", "supplied_by"], claim.Paths[0].Select(h => h.Relation));
    }

    /// <summary>The limit bounds a step across all its ways back — none of the step's candidates is read when they exceed it.</summary>
    [Fact]
    public async Task The_limit_bounds_a_step_across_every_way_back()
    {
        var sessions = new FakeSessions("alice");

        var thrown = await Assert.ThrowsAsync<TooBroadException>(() => Back(sessions, Plant2, "Supplier", "S-1", ["supplies", "ordered_by"], ["quantity"], Walking(max: 1)));

        Assert.Equal((2, "ordered_by"), (thrown.AtHop, thrown.Relation));
        Assert.DoesNotContain(sessions.Reads, r => r.StartsWith("mes work_orders", StringComparison.Ordinal));
    }

    /// <summary>A way back that ends at a later step is refused at that step, naming it.</summary>
    [Fact]
    public async Task A_walk_whose_every_way_back_ends_is_refused_at_that_step()
    {
        var edges = new Partitions { ["g-plant"] = [("supplied_by", "S-1", "I-100")] };

        var answer = await Back(new FakeSessions("alice"), edges, "Supplier", "S-1", ["supplies", "ordered_by"], ["quantity"], Walking());

        Assert.Equal(new Refusal(RefusalReason.NoMaterializedEdge, 2, "ordered_by", "mes"), Assert.IsType<Refused>(answer).Refusal);
        Assert.NotNull(answer.Partitions);
    }

    /// <summary>A claim carries its field's declared kind — a free-text value is marked as such — and nothing where none is declared.</summary>
    [Fact]
    public async Task A_claim_carries_the_kind_its_field_declares()
    {
        var kinded = new LookupWalker(new FixedCatalog(Ontology.Ontology.Create(
        [
            new EntityTypeDeclaration("Supplier", "erp", "visible_suppliers", "supplier_id", new Dictionary<string, string> { ["name"] = "supplier_name" })
            {
                Kinds = new Dictionary<string, FieldKind> { ["name"] = FieldKind.FreeText },
            },
        ])), new FixedClock(ReadAt));

        var marked = await kinded.RunAsync(new LookupCall(new EntityKey("Supplier", "S-1"), [], ["name"]), new FakeSessions("alice"), TestContext.Current.CancellationToken);
        var plain = await Run(new FakeSessions("alice"), "Supplier", "S-1", [], ["name"]);

        Assert.Equal(FieldKind.FreeText, Assert.Single(Assert.IsType<Answered>(marked).Claims).FieldKind);
        Assert.Null(Assert.Single(Assert.IsType<Answered>(plain).Claims).FieldKind);
    }

    /// <summary>
    /// The projected tables of a deployment: how far behind each is, and the values each could not put in a column, by document
    /// and column; counts how often each is asked, and how often for its skipped values.
    /// </summary>
    private sealed class Projections(Dictionary<(string, string), SourceProjection> behind, Dictionary<(string, string), (string Document, string Column)[]>? skipped = null) : IProjectionStates
    {
        public List<(string, string)> Asked { get; } = [];

        public List<(string, string)> AskedForSkippedValues { get; } = [];

        public ValueTask<TableProjection> StateOfAsync(string system, string table, CancellationToken cancellationToken = default)
        {
            Asked.Add((system, table));
            SourceProjection? state = behind.TryGetValue((system, table), out var said) ? said : null;
            return ValueTask.FromResult(skipped is null || !skipped.TryGetValue((system, table), out var values)
                ? state is null ? TableProjection.None : new TableProjection(state, SkippedFields.None)
                : new TableProjection(state, _ =>
                {
                    AskedForSkippedValues.Add((system, table));
                    return ValueTask.FromResult(new SkippedFields(values));
                }));
        }
    }

    private static LookupWalker WithProjections(IProjectionStates projections) =>
        new(new FixedCatalog(Ontology.Ontology.Create(Rig)), new FixedClock(ReadAt), projections: projections);

    /// <summary>
    /// F-17 ③: a source read from a projected table that is behind its documents says so; a table whose projection
    /// is current, or that is no projection, says nothing — and each table is asked about once per lookup.
    /// </summary>
    [Fact]
    public async Task A_source_read_from_a_projection_behind_its_documents_says_so()
    {
        var projections = new Projections(new() { [("erp", "visible_suppliers")] = SourceProjection.Stale });

        var answer = await WithProjections(projections).RunAsync(
            new LookupCall(new EntityKey("WorkOrder", "WO-2"), ["orders_item", "supplied_by"], ["name"]), new FakeSessions("alice"), TestContext.Current.CancellationToken);

        var claim = Assert.Single(Assert.IsType<Answered>(answer).Claims);
        Assert.Equal(SourceProjection.Stale, Assert.Single(claim.Sources).Projection);
        Assert.Equal([("erp", "visible_suppliers")], projections.Asked);

        var current = await WithProjections(projections).RunAsync(
            new LookupCall(new EntityKey("Item", "I-100"), [], ["name", "supplier"]), new FakeSessions("alice"), TestContext.Current.CancellationToken);
        Assert.All(Assert.IsType<Answered>(current).Claims, c => Assert.Null(Assert.Single(c.Sources).Projection));
    }

    /// <summary>A refusal at a projected table that is behind says so: what was not found may be in documents not yet projected.</summary>
    [Fact]
    public async Task A_refusal_at_a_projection_behind_its_documents_says_so()
    {
        var projections = new Projections(new() { [("erp", "visible_suppliers")] = SourceProjection.NotProjected });

        var answer = await WithProjections(projections).RunAsync(
            new LookupCall(new EntityKey("Supplier", "S-2"), [], ["name"]), new FakeSessions("bob"), TestContext.Current.CancellationToken);

        Assert.Equal(SourceProjection.NotProjected, Assert.IsType<Refused>(answer).Refusal.Projection);
    }

    /// <summary>A refusal where nothing was read from the next table — the field naming it is empty — asks nothing of it.</summary>
    [Fact]
    public async Task A_refusal_before_a_table_is_read_asks_nothing_of_its_projection()
    {
        var projections = new Projections(new() { [("erp", "visible_items")] = SourceProjection.Stale });

        var answer = await WithProjections(projections).RunAsync(
            new LookupCall(new EntityKey("WorkOrder", "WO-4"), ["orders_item"], ["name"]), new FakeSessions("alice"), TestContext.Current.CancellationToken);

        Assert.Null(Assert.IsType<Refused>(answer).Refusal.Projection);
        Assert.DoesNotContain(("erp", "visible_items"), projections.Asked);
    }

    /// <summary>A start named by a field's value that one visible entity holds is walked from that entity.</summary>
    [Fact]
    public async Task A_start_named_by_a_value_one_visible_entity_holds_walks_from_it()
    {
        var answer = await Find(new FakeSessions("alice"), "Supplier", "name", "Hanbit Parts", [], ["name"]);

        var claim = Assert.Single(Assert.IsType<Answered>(answer).Claims);
        Assert.Equal(new EntityKey("Supplier", "S-1"), claim.Entity);
    }

    /// <summary>Several visible entities hold the value: the walk does not start, and they are offered by key and record — only the person's own rows.</summary>
    [Fact]
    public async Task A_start_named_by_a_value_several_visible_entities_hold_answers_with_them_to_choose_from()
    {
        var alice = new FakeSessions("alice");
        var answer = await Find(alice, "WorkOrder", "item", "I-100", ["orders_item"], ["name"]);

        var candidates = Assert.IsType<Candidates>(answer).Entities;
        Assert.Equal([new EntityKey("WorkOrder", "WO-1"), new EntityKey("WorkOrder", "WO-3")], candidates.Select(c => c.Entity));
        Assert.Equal(new SourceRecord("mes", "work_orders", "WO-1") { ReadAt = ReadAt }, candidates[0].Source);
        Assert.Equal(["mes work_orders item_code=I-100 [] limit 51"], alice.Reads);
        // bob sees only WO-1 of the two: one match, so his lookup walks from it.
        Assert.IsType<Answered>(await Find(new FakeSessions("bob"), "WorkOrder", "item", "I-100", ["orders_item"], ["name"]));
    }

    [Fact]
    public async Task A_start_named_by_a_value_no_visible_entity_holds_is_refused_at_the_start()
    {
        var answer = await Find(new FakeSessions("bob"), "Supplier", "name", Canary, [], ["name"]);

        Assert.Equal(new Refusal(RefusalReason.NoVisibleResult, 0, null, "erp"), Assert.IsType<Refused>(answer).Refusal);
    }

    /// <summary>More matches than one step may read is too broad — at the start, no count said.</summary>
    [Fact]
    public async Task A_start_value_more_entities_hold_than_the_limit_is_too_broad()
    {
        var narrow = new LookupWalker(new FixedCatalog(Ontology.Ontology.Create(Rig)), new FixedClock(ReadAt), maxCandidatesPerStep: 1);

        var thrown = await Assert.ThrowsAsync<TooBroadException>(() => Find(new FakeSessions("alice"), "WorkOrder", "item", "I-100", [], ["quantity"], narrow));

        Assert.Equal((0, (string?)null), (thrown.AtHop, thrown.Relation));
    }

    [Fact]
    public async Task A_start_named_by_an_undeclared_field_is_a_malformed_question_and_reads_nothing()
    {
        var sessions = new FakeSessions("alice");

        var thrown = await Assert.ThrowsAsync<UnknownTermException>(() => Find(sessions, "Supplier", "phone", "1", [], ["name"]));

        Assert.Contains("by 'phone', which is not a field of 'Supplier'", Assert.Single(thrown.Problems), StringComparison.Ordinal);
        Assert.Empty(sessions.Opened);
    }

    [Fact]
    public async Task A_walk_across_two_systems_answers_with_the_record_it_read_and_the_relations_it_followed()
    {
        var answer = await Run(new FakeSessions("alice"), "WorkOrder", "WO-2", ["orders_item", "supplied_by"], ["name"]);

        var claim = Assert.Single(Assert.IsType<Answered>(answer).Claims);
        Assert.Equal(new EntityKey("Supplier", "S-2"), claim.Entity);
        Assert.Equal("name", claim.Field);
        Assert.Equal(Canary, claim.Value.GetString());
        Assert.Equal([new SourceRecord("erp", "visible_suppliers", "S-2") { ReadAt = ReadAt }], claim.Sources);
        Assert.Equal(
            [
                new Hop("orders_item", new EntityKey("WorkOrder", "WO-2"), new EntityKey("Item", "I-200")) { Source = Read("mes", "work_orders", "WO-2") },
                new Hop("supplied_by", new EntityKey("Item", "I-200"), new EntityKey("Supplier", "S-2")) { Source = Read("erp", "visible_items", "I-200") },
            ],
            claim.Paths[0]);
    }

    [Fact]
    public async Task The_same_question_answers_differently_for_someone_who_may_see_less()
    {
        var bobs = await Run(new FakeSessions("bob"), "WorkOrder", "WO-2", ["orders_item", "supplied_by"], ["name"]);

        var refusal = Assert.IsType<Refused>(bobs).Refusal;
        Assert.Equal(new Refusal(RefusalReason.NoVisibleResult, 2, "supplied_by", "erp"), refusal);
        Assert.DoesNotContain(Canary, JsonSerializer.Serialize(bobs, ContractJson.Default.LookupAnswer), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_start_entity_the_person_may_not_see_is_refused_at_hop_zero_without_reading_further()
    {
        var sessions = new FakeSessions("bob");

        var answer = await Run(sessions, "WorkOrder", "WO-3", ["orders_item", "supplied_by"], ["name"]);

        Assert.Equal(new Refusal(RefusalReason.NoVisibleResult, 0, null, "mes"), Assert.IsType<Refused>(answer).Refusal);
        Assert.Equal(["mes"], sessions.Opened);
    }

    [Fact]
    public async Task An_empty_field_that_would_name_the_next_entity_is_said_to_be_empty_and_no_source_is_asked_for_one()
    {
        var sessions = new FakeSessions("alice");

        var answer = await Run(sessions, "WorkOrder", "WO-4", ["orders_item"], ["name"]);

        Assert.Equal(new Refusal(RefusalReason.NothingToFollow, 1, "orders_item", "mes"), Assert.IsType<Refused>(answer).Refusal);
        Assert.Equal(new StoppedWalk(1, "orders_item", new EntityKey("WorkOrder", "WO-4"), "item", new SourceRecord("mes", "work_orders", "WO-4") { ReadAt = ReadAt }), Assert.Single(answer.Stopped!));
        Assert.Equal(["mes"], sessions.Opened);
    }

    private static readonly LookupWalker Planned = new(new FixedCatalog(Ontology.Ontology.Create(
    [
        new EntityTypeDeclaration("WorkOrder", "mes", "work_orders", "wo_no", new Dictionary<string, string> { ["quantity"] = "qty" }),
        new EntityTypeDeclaration("Plan", "mes", "plans", "plan_no", new Dictionary<string, string> { ["line"] = "line" }),
        new EntityTypeDeclaration("Task", "mes", "tasks", "task_no", new Dictionary<string, string> { ["plan"] = "plan_ref", ["order"] = "order_ref" }),
        new RelationDeclaration("in_plan", "Task", "plan", "Plan", Inverse: "plan_tasks"),
        new RelationDeclaration("for_order", "Task", "order", "WorkOrder"),
    ])), new FixedClock(ReadAt));

    /// <summary>Of several ways the walk had come, one that ends at an empty field is not dropped in silence: the facts are of the others, and it is named beside them.</summary>
    [Fact]
    public async Task A_way_that_ends_at_an_empty_field_is_named_beside_the_answer_of_the_others()
    {
        var edges = new Partitions { ["g"] = [("in_plan", "P-1", "T-1"), ("in_plan", "P-1", "T-2")] };

        var answer = Assert.IsType<Answered>(await Planned.RunAsync(
            new LookupCall(new EntityKey("Plan", "P-1"), ["plan_tasks", "for_order"], ["quantity"]), new FakeSessions("alice"), edges, TestContext.Current.CancellationToken));

        Assert.Equal(new EntityKey("WorkOrder", "WO-1"), Assert.Single(answer.Claims).Entity);
        var stopped = Assert.Single(answer.Stopped!);
        Assert.Equal((2, "for_order", new EntityKey("Task", "T-2"), "order", null), (stopped.AtHop, stopped.Relation, stopped.Entity, stopped.Field, stopped.Unread));
    }

    /// <summary>A source asked for a next entity that shows none is still the source's silence; the way that ended at an empty field is named beside it.</summary>
    [Fact]
    public async Task A_refusal_after_some_ways_ended_at_an_empty_field_keeps_the_two_apart()
    {
        var edges = new Partitions { ["g"] = [("in_plan", "P-2", "T-3"), ("in_plan", "P-2", "T-4")] };

        var answer = Assert.IsType<Refused>(await Planned.RunAsync(
            new LookupCall(new EntityKey("Plan", "P-2"), ["plan_tasks", "for_order"], ["quantity"]), new FakeSessions("alice"), edges, TestContext.Current.CancellationToken));

        Assert.Equal((RefusalReason.NoVisibleResult, 2), (answer.Refusal.Reason, answer.Refusal.AtHop));
        Assert.Equal(new EntityKey("Task", "T-3"), Assert.Single(answer.Stopped!).Entity);
    }

    [Fact]
    public async Task An_empty_path_reads_the_start_entity_and_states_one_fact_per_field()
    {
        var answer = await Run(new FakeSessions("bob"), "Item", "I-100", [], ["name", "supplier"]);

        var claims = Assert.IsType<Answered>(answer).Claims;
        Assert.Equal(["Bracket", "S-1"], claims.Select(c => c.Value.GetString()));
        Assert.All(claims, c => Assert.Empty(c.Paths[0]));
    }

    /// <summary>
    /// Closing a session is clean-up after the answer is known: one that cannot be closed (its connection already gone) neither
    /// turns a finished answer into an error nor leaves the sessions after it open.
    /// </summary>
    [Fact]
    public async Task A_session_that_cannot_be_closed_neither_spoils_the_answer_nor_leaves_the_others_open()
    {
        var sessions = new FakeSessions("alice", failToCloseFor: "mes");

        var answer = await Run(sessions, "WorkOrder", "WO-2", ["orders_item", "supplied_by"], ["name"]);

        Assert.IsType<Answered>(answer);
        Assert.Equal(["mes", "erp"], sessions.Opened);
        Assert.Equal(2, sessions.Disposed);
    }

    [Fact]
    public async Task Each_system_is_opened_once_per_lookup_asked_only_for_the_columns_the_walk_needs_and_closed_after()
    {
        var sessions = new FakeSessions("alice");

        await Run(sessions, "WorkOrder", "WO-2", ["orders_item", "supplied_by"], ["name"]);

        Assert.Equal(["mes", "erp"], sessions.Opened);
        Assert.Equal(
            ["mes work_orders wo_no=WO-2 [item_code]", "erp visible_items item_code=I-200 [supplier_id]", "erp visible_suppliers supplier_id=S-2 [supplier_name]"],
            sessions.Reads);
        Assert.Equal(2, sessions.Disposed);
    }

    [Fact]
    public async Task A_type_that_declares_its_record_is_cited_by_the_record_read_not_by_its_key()
    {
        var sessions = new FakeSessions("alice");

        var inspection = Assert.Single(Assert.IsType<Answered>(await Run(sessions, "Inspection", "IN-7", [], ["finding"])).Claims);
        var defect = Assert.Single(Assert.IsType<Answered>(await Run(sessions, "Defect", "D-1", [], ["part"])).Claims);

        Assert.Equal(new EntityKey("Inspection", "IN-7"), inspection.Entity);
        Assert.Equal([new SourceRecord("forms", "inspections", "0f8e2c4a-1b2d-4c6e-9a0b-7d5e3f1a2b4c") { ReadAt = ReadAt }], inspection.Sources);
        Assert.Equal([new SourceRecord("forms", "inspection_defects", "0f8e2c4a-1b2d-4c6e-9a0b-7d5e3f1a2b4c/1") { ReadAt = ReadAt }], defect.Sources);
        Assert.Equal(
            ["forms inspections inspection_no=IN-7 [finding,fb_doc_id]", "forms inspection_defects defect_no=D-1 [part,fb_doc_id,fb_row]"],
            sessions.Reads);
    }

    [Fact]
    public async Task A_lookup_not_in_the_ontology_s_terms_reads_no_source()
    {
        var sessions = new FakeSessions("alice");

        await Assert.ThrowsAsync<UnknownTermException>(() => Run(sessions, "WorkOrder", "WO-1", ["supplied_by"], ["name"]));

        Assert.Empty(sessions.Opened);
    }

    private static Task<LookupAnswer> Back(FakeSessions sessions, IMaterializedRelations relations, string start, string key, string[] path, string[] read, LookupWalker? walker = null) =>
        (walker ?? Walker).RunAsync(new LookupCall(new EntityKey(start, key), path, read), sessions, relations, TestContext.Current.CancellationToken);

    // g-plant's edges: the work orders that make I-100, as its pass found them.
    private static readonly Partitions Plant = new() { ["g-plant"] = [("orders_item", "I-100", "WO-1"), ("orders_item", "I-100", "WO-3")] };

    // The row a hop cites is the one the person read there: walked backwards, the work order whose field names the item.
    private static Hop Backwards(string item, string workOrder, string partition) =>
        new("ordered_by", new EntityKey("Item", item), new EntityKey("WorkOrder", workOrder)) { Partition = partition, Source = Read("mes", "work_orders", workOrder) };

    private static SourceRecord Read(string system, string table, string record) => new(system, table, record) { ReadAt = ReadAt };

    /// <summary>Walked backwards, a relation answers every entity that leads to the one reached, read as the person, the hop naming its partition.</summary>
    [Fact]
    public async Task A_relation_walked_backwards_answers_each_entity_its_partition_leads_from()
    {
        var answer = await Back(new FakeSessions("alice"), Plant, "Item", "I-100", ["ordered_by"], ["quantity"]);

        var claims = Assert.IsType<Answered>(answer).Claims;
        Assert.Equal([("WO-1", 50), ("WO-3", 10)], claims.Select(c => (c.Entity.Key, c.Value.GetInt32())));
        Assert.Equal([new SourceRecord("mes", "work_orders", "WO-1") { ReadAt = ReadAt }], claims[0].Sources);
        Assert.Equal([Backwards("I-100", "WO-1", "g-plant")], claims[0].Paths[0]);
    }

    [Fact]
    public async Task A_hop_walked_backwards_says_when_its_partition_was_read()
    {
        var asOf = new DateTimeOffset(2026, 10, 24, 22, 0, 0, TimeSpan.Zero);
        var plant = new Partitions { ["g-plant"] = Plant["g-plant"], ["g-office"] = [] };
        plant.AsOf["g-plant"] = asOf;

        var answer = await Back(new FakeSessions("alice"), plant, "Item", "I-100", ["ordered_by"], ["quantity"]);

        Assert.All(Assert.IsType<Answered>(answer).Claims, c => Assert.Equal(asOf, Assert.Single(c.Paths[0]).PartitionAsOf));
        Assert.Equal(["g-plant"], plant.AsOfAsked);
    }

    /// <summary>The edges are the group's; whether the person may read each entity is still the source's (R-5).</summary>
    [Fact]
    public async Task An_entity_the_person_may_not_read_is_not_answered_though_their_group_has_its_edge()
    {
        var answer = await Back(new FakeSessions("bob"), Plant, "Item", "I-100", ["ordered_by"], ["quantity"]);

        Assert.Equal(["WO-1"], Assert.IsType<Answered>(answer).Claims.Select(c => c.Entity.Key));
    }

    /// <summary>An edge built before the source changed adds nothing: the entity is kept only while its field still names the one reached.</summary>
    [Fact]
    public async Task An_edge_the_source_no_longer_agrees_with_is_not_answered()
    {
        var stale = new Partitions { ["g-plant"] = [("orders_item", "I-100", "WO-2"), ("orders_item", "I-100", "WO-1")] };

        var answer = await Back(new FakeSessions("alice"), stale, "Item", "I-100", ["ordered_by"], ["quantity"]);

        Assert.Equal(["WO-1"], Assert.IsType<Answered>(answer).Claims.Select(c => c.Entity.Key));
    }

    /// <summary>
    /// An edge whose entity the person's read does not show — out of their sight, or changed since —
    /// marks the partition blocked. One bit: no key, no count, and the facts stay only what the person read.
    /// </summary>
    [Fact]
    public async Task A_partition_that_led_to_an_entity_the_person_does_not_see_is_reported_blocked_and_no_more()
    {
        var answer = await Back(new FakeSessions("bob"), Plant, "Item", "I-100", ["ordered_by"], ["quantity"]);

        Assert.Equal(["WO-1"], Assert.IsType<Answered>(answer).Claims.Select(c => c.Entity.Key));
        Assert.Equal([new PartitionRead("g-plant", null, Blocked: true, Incomplete: false)], answer.Partitions);
        Assert.DoesNotContain("WO-3", string.Join(' ', answer.Partitions![0].Statements), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_partition_every_edge_of_which_the_person_reads_is_not_blocked()
    {
        var answer = await Back(new FakeSessions("alice"), Plant, "Item", "I-100", ["ordered_by"], ["quantity"]);

        Assert.Equal([new PartitionRead("g-plant", null, Blocked: false, Incomplete: false)], answer.Partitions);
        Assert.Empty(answer.Partitions![0].Statements);
    }

    /// <summary>Nothing visible and the group knew of something: refused — the source shows no row — and blocked, both true at once.</summary>
    [Fact]
    public async Task A_refusal_carries_the_blocked_partition_whose_edges_the_person_could_not_read()
    {
        var hidden = new Partitions { ["g-plant"] = [("orders_item", "I-100", "WO-3")] };

        var answer = await Back(new FakeSessions("bob"), hidden, "Item", "I-100", ["ordered_by"], ["quantity"]);

        Assert.Equal(RefusalReason.NoVisibleResult, Assert.IsType<Refused>(answer).Refusal.Reason);
        Assert.Equal([new PartitionRead("g-plant", null, Blocked: true, Incomplete: false)], answer.Partitions);
    }

    /// <summary>A partition built without some documents is read over what stands and says it is incomplete — a state, not a failure.</summary>
    [Fact]
    public async Task An_incomplete_partition_is_read_over_what_stands_and_says_so()
    {
        var partial = new Partitions { ["g-office"] = [], ["g-plant"] = Plant["g-plant"] };
        partial.Incomplete.Add("g-office");

        var answer = await Back(new FakeSessions("alice"), partial, "Item", "I-100", ["ordered_by"], ["quantity"]);

        Assert.Equal(["WO-1", "WO-3"], Assert.IsType<Answered>(answer).Claims.Select(c => c.Entity.Key));
        Assert.Equal(
            [new PartitionRead("g-office", null, Blocked: false, Incomplete: true), new PartitionRead("g-plant", null, Blocked: false, Incomplete: false)],
            answer.Partitions);
    }

    /// <summary>A partition that leads nowhere and holds all it was given says nothing, and is not listed.</summary>
    [Fact]
    public async Task A_partition_with_nothing_to_say_is_not_listed()
    {
        var answer = await Back(new FakeSessions("alice"), new Partitions { ["g-office"] = [], ["g-plant"] = Plant["g-plant"] }, "Item", "I-100", ["ordered_by"], ["quantity"]);

        Assert.Equal(["g-plant"], answer.Partitions!.Select(p => p.Name));
    }

    /// <summary>A step with more candidates than the limit is not read at all — not one source read, and no count said.</summary>
    [Fact]
    public async Task A_step_with_more_candidates_than_the_limit_is_too_broad_and_reads_nothing()
    {
        var sessions = new FakeSessions("alice");
        var narrow = new LookupWalker(new FixedCatalog(Ontology.Ontology.Create(Rig)), new FixedClock(ReadAt), maxCandidatesPerStep: 1);

        var thrown = await Assert.ThrowsAsync<TooBroadException>(() => Back(sessions, Plant, "Item", "I-100", ["ordered_by"], ["quantity"], narrow));

        Assert.Equal((1, "ordered_by"), (thrown.AtHop, thrown.Relation));
        Assert.DoesNotContain("2", thrown.Message, StringComparison.Ordinal);
        Assert.Empty(sessions.Reads);
        Assert.Equal(["WO-1", "WO-3"], Assert.IsType<Answered>(await Back(new FakeSessions("alice"), Plant, "Item", "I-100", ["ordered_by"], ["quantity"],
            new LookupWalker(new FixedCatalog(Ontology.Ontology.Create(Rig)), new FixedClock(ReadAt), maxCandidatesPerStep: 2))).Claims.Select(c => c.Entity.Key));
    }

    /// <summary>Every answer names the version of the ontology it was walked in.</summary>
    [Fact]
    public async Task Every_answer_names_the_ontology_version_it_was_walked_in()
    {
        var version = Ontology.Ontology.Create(Rig).Version;

        Assert.Equal(version, (await Back(new FakeSessions("alice"), Plant, "Item", "I-100", ["ordered_by"], ["quantity"])).CatalogVersion);
        Assert.Equal(version, (await Back(new FakeSessions("alice"), Plant, "Item", "I-200", ["ordered_by"], ["quantity"])).CatalogVersion);
        Assert.Equal(version, (await Back(new FakeSessions("alice"), NoMaterializedRelations.Instance, "Item", "I-100", ["ordered_by"], ["quantity"])).CatalogVersion);
    }

    [Fact]
    public async Task Two_partitions_that_lead_to_one_fact_are_two_paths_of_one_claim_each_naming_its_own_partition()
    {
        var both = new Partitions { ["g-office"] = [("orders_item", "I-100", "WO-1")], ["g-plant"] = [("orders_item", "I-100", "WO-1")] };

        var answer = await Back(new FakeSessions("alice"), both, "Item", "I-100", ["ordered_by"], ["quantity"]);

        Assert.Equal(["g-office", "g-plant"], Assert.Single(Assert.IsType<Answered>(answer).Claims).Paths.Select(p => p[^1].Partition));
    }

    /// <summary>
    /// For a person no partition was built for, a step walked backwards asks the source as the person for the rows that name the
    /// entity: one read, whose rows are what the source shows this person now — so two people get two answers.
    /// </summary>
    [Fact]
    public async Task A_person_in_no_partition_walks_backwards_through_the_source_itself()
    {
        var sessions = new FakeSessions("alice");

        var hers = Assert.IsType<Answered>(await Back(sessions, NoMaterializedRelations.Instance, "Item", "I-100", ["ordered_by"], ["quantity"]));
        var his = Assert.IsType<Answered>(await Back(new FakeSessions("bob"), NoMaterializedRelations.Instance, "Item", "I-100", ["ordered_by"], ["quantity"]));

        Assert.Equal(["WO-1", "WO-3"], hers.Claims.Select(c => c.Entity.Key));
        Assert.Equal(["WO-1"], his.Claims.Select(c => c.Entity.Key));
        Assert.Equal(["mes work_orders item_code=I-100 [qty] limit 51"], sessions.Reads);
        Assert.Null(hers.Partitions);
        var hop = Assert.Single(hers.Claims[0].Paths[0]);
        Assert.Equal(("ordered_by", new EntityKey("Item", "I-100"), new EntityKey("WorkOrder", "WO-1"), null, "WO-1"), (hop.Relation, hop.From, hop.To, hop.Partition, hop.Source?.Record));
    }

    /// <summary>A group's partition holds nothing of a system read only as whoever asks, so its silence is no answer: the system is asked, for a person with a partition too.</summary>
    [Fact]
    public async Task A_step_back_into_a_system_read_only_as_the_person_is_asked_of_it_whatever_partitions_there_are()
    {
        var partitions = new Partitions { ["plant"] = [] };

        var held = await Walker.RunAsync(new LookupCall(new EntityKey("Item", "I-100"), ["ordered_by"], ["quantity"]), new FakeSessions("alice"), partitions, TestContext.Current.CancellationToken);
        var asked = await Walker.RunAsync(new LookupCall(new EntityKey("Item", "I-100"), ["ordered_by"], ["quantity"]), new PersonalSessions(new FakeSessions("alice"), "mes"), partitions, TestContext.Current.CancellationToken);

        Assert.Equal(RefusalReason.NoMaterializedEdge, Assert.IsType<Refused>(held).Refusal.Reason);
        Assert.Equal(["WO-1", "WO-3"], Assert.IsType<Answered>(asked).Claims.Select(c => c.Entity.Key));
    }

    private sealed class PersonalSessions(FakeSessions inner, string system) : ISourceSessions
    {
        public ValueTask<ISourceSession> OpenAsync(string name, CancellationToken cancellationToken = default) => inner.OpenAsync(name, cancellationToken);

        public bool OnlyAsPerson(string name) => name == system;
    }

    [Fact]
    public async Task A_source_that_shows_nothing_leading_here_is_its_silence_and_one_that_shows_too_much_is_too_broad()
    {
        var silent = await Back(new FakeSessions("bob"), NoMaterializedRelations.Instance, "Item", "I-404", ["ordered_by"], ["quantity"]);
        var narrow = new LookupWalker(new FixedCatalog(Ontology.Ontology.Create(Rig)), new FixedClock(ReadAt), maxCandidatesPerStep: 1);
        var broad = await Assert.ThrowsAsync<TooBroadException>(() => Back(new FakeSessions("alice"), NoMaterializedRelations.Instance, "Item", "I-100", ["ordered_by"], ["quantity"], narrow));

        Assert.Equal(new Refusal(RefusalReason.NoVisibleResult, 1, "ordered_by", "mes"), Assert.IsType<Refused>(silent).Refusal);
        Assert.Equal((1, "ordered_by"), (broad.AtHop, broad.Relation));
    }

    /// <summary>
    /// T-41: a number key may be spelled several ways, and a source compares the field as text: a row that spells it otherwise would
    /// be missed without a word. Such a step stays the partitions' to answer, and a person in none is told that — unless the source
    /// says the column holds integers.
    /// </summary>
    [Fact]
    public async Task A_step_back_to_a_number_key_is_asked_of_the_source_only_where_the_column_holds_integers()
    {
        var sessions = new FakeSessions("alice");
        var parts = new LookupWalker(new FixedCatalog(Ontology.Ontology.Create(
        [
            new EntityTypeDeclaration("Part", "mes", "parts", "part_no", new Dictionary<string, string> { ["name"] = "part_name" }) { KeyKind = KeyKind.Number },
            new EntityTypeDeclaration("Job", "mes", "jobs", "job_no", new Dictionary<string, string> { ["part"] = "part_ref" }),
            new EntityTypeDeclaration("Order", "mes", "work_orders", "wo_no", new Dictionary<string, string> { ["quantity"] = "qty" }),
            new RelationDeclaration("makes", "Job", "part", "Part", Inverse: "made_by"),
            new RelationDeclaration("counts", "Order", "quantity", "Part", Inverse: "counted_by"),
        ])), new FixedClock(ReadAt));

        var answer = await Back(sessions, NoMaterializedRelations.Instance, "Part", "7", ["made_by"], ["part"], parts);

        Assert.Equal(new Refusal(RefusalReason.NoMaterializedPartition, 1, "made_by", "mes"), Assert.IsType<Refused>(answer).Refusal);
        Assert.Empty(sessions.Reads);
        Assert.Equal("WO-1", Assert.Single(Assert.IsType<Answered>(await Back(sessions, NoMaterializedRelations.Instance, "Part", "0050", ["counted_by"], ["quantity"], parts)).Claims).Entity.Key);
    }

    private static readonly LookupWalker Named = new(new FixedCatalog(Ontology.Ontology.Create(
    [
        new EntityTypeDeclaration("Material", "mes", "materials", "mat_no", new Dictionary<string, string> { ["no"] = "mat_no", ["name"] = "mat_name" }) { Called = ["name", "no"] },
        new EntityTypeDeclaration("WorkOrder", "mes", "work_orders", "wo_no", new Dictionary<string, string> { ["item"] = "item_code", ["quantity"] = "qty" }),
        new EntityTypeDeclaration("Item", "erp", "visible_items", "item_code", new Dictionary<string, string> { ["name"] = "item_name", ["supplier"] = "supplier_id" }) { Called = ["name"] },
        new EntityTypeDeclaration("Supplier", "erp", "visible_suppliers", "supplier_id", new Dictionary<string, string> { ["name"] = "supplier_name" }),
        new RelationDeclaration("supplied_by", "Item", "supplier", "Supplier"),
    ])), new FixedClock(ReadAt));

    private static Task<LookupAnswer> Call(ISourceSessions sessions, string type, string called, string[] path, string[] read, LookupWalker? walker = null) =>
        (walker ?? Named).RunAsync(new LookupCall(new LookupStart(type, called: called), path, read), sessions, TestContext.Current.CancellationToken);

    /// <summary>
    /// People say part of a name, and a number in any case. One entity with the words in a field it is called by is walked from,
    /// and the answer says in full whose name they were found in.
    /// </summary>
    [Theory]
    [InlineData("old code")]
    [InlineData("m-2")]
    public async Task A_start_named_as_a_person_says_it_is_found_and_the_answer_names_it_in_full(string words)
    {
        var answer = Assert.IsType<Answered>(await Call(new FakeSessions("alice"), "Material", words, [], ["name"]));

        Assert.Equal("M-2", Assert.Single(answer.Claims).Entity.Key);
        Assert.Equal(new EntityKey("Material", "M-2"), answer.StartedAt!.Entity);
        Assert.Equal([("name", "Bracket (old code)"), ("no", "M-2")], answer.StartedAt.Fields!.Select(f => (f.Field, f.Value.GetString())));
    }

    /// <summary>Several are offered with what tells them apart, each once whichever field the words were in; what the person may not see is not among them.</summary>
    [Fact]
    public async Task Words_several_entities_are_called_by_offer_them_with_their_names()
    {
        var offered = Assert.IsType<Candidates>(await Call(new FakeSessions("alice"), "Material", "BRACKET", [], ["name"]));
        var his = Assert.IsType<Answered>(await Call(new FakeSessions("bob"), "Material", "BRACKET", [], ["name"]));

        Assert.Equal(["M-1", "M-2"], offered.Entities.Select(e => e.Entity.Key));
        Assert.Equal(["Bracket", "Bracket (old code)"], offered.Entities.Select(e => e.Fields![0].Value.GetString()));
        Assert.Null(offered.StartedAt);
        Assert.Equal("M-1", his.StartedAt!.Entity.Key);
    }

    /// <summary>Candidates carry the fields the lookup asked for when it asked about them, in the read that found them; with a path to walk, only their names.</summary>
    [Fact]
    public async Task Candidates_carry_what_was_asked_of_them_in_one_read()
    {
        var sessions = new FakeSessions("alice");

        var offered = Assert.IsType<Candidates>(await Find(sessions, "WorkOrder", "item", "I-100", [], ["quantity"], Named));

        Assert.Equal([50, 10], offered.Entities.Select(e => Assert.Single(e.Fields!).Value.GetInt32()));
        Assert.Equal(["mes work_orders item_code=I-100 [qty] limit 51"], sessions.Reads);
    }

    [Fact]
    public async Task A_start_named_by_what_it_is_called_walks_on_and_one_nothing_is_called_is_refused()
    {
        var walked = Assert.IsType<Answered>(await Call(new FakeSessions("alice"), "Item", "gask", ["supplied_by"], ["name"]));
        var none = Assert.IsType<Refused>(await Call(new FakeSessions("bob"), "Material", "old code", [], ["name"]));

        Assert.Equal("S-2", Assert.Single(walked.Claims).Entity.Key);
        Assert.Equal("Gasket", Assert.Single(walked.StartedAt!.Fields!).Value.GetString());
        Assert.Equal((RefusalReason.NoVisibleResult, 0), (none.Refusal.Reason, none.Refusal.AtHop));
        Assert.NotEmpty(none.Refusal.SoughtIn!);
    }

    /// <summary>A type that says nothing of what it is called, and a source that only compares whole values, are both said before anything is read.</summary>
    [Fact]
    public async Task A_name_is_not_looked_for_where_none_is_declared_or_the_source_cannot_look()
    {
        var sessions = new FakeSessions("alice");

        var undeclared = await Assert.ThrowsAsync<UnknownTermException>(() => Call(sessions, "WorkOrder", "WO", [], ["quantity"]));
        var unsearched = await Assert.ThrowsAsync<UnsearchedSourceException>(() => Call(new CopiedSessions(sessions, "mes", ReadAt), "Material", "bracket", [], ["name"]));

        Assert.Contains("declares no field people call a 'WorkOrder' by", undeclared.Message, StringComparison.Ordinal);
        Assert.Contains("'mes' only compares whole values", unsearched.Message, StringComparison.Ordinal);
        Assert.Empty(sessions.Reads);
    }

    [Fact]
    public async Task A_partition_without_an_edge_to_the_entity_is_refused_at_the_backward_step_without_reading_any_source()
    {
        var sessions = new FakeSessions("alice");

        var answer = await Back(sessions, Plant, "Item", "I-200", ["ordered_by"], ["quantity"]);

        // The copies were asked and no source was: the source did not say nothing, so this is not `NoVisibleResult`.
        Assert.Equal(new Refusal(RefusalReason.NoMaterializedEdge, 1, "ordered_by", "mes"), Assert.IsType<Refused>(answer).Refusal);
        Assert.Empty(sessions.Opened);
    }

    /// <summary>A copy that was never refreshed holds no edge at all — the walk says what it asked, not that the source was silent.</summary>
    [Fact]
    public async Task A_copy_that_holds_nothing_is_refused_for_its_edges_not_for_the_source()
    {
        var sessions = new FakeSessions("alice");

        var answer = await Back(sessions, new Partitions { ["g-plant"] = [] }, "Item", "I-100", ["ordered_by"], ["quantity"]);

        var refusal = Assert.IsType<Refused>(answer).Refusal;
        Assert.Equal(RefusalReason.NoMaterializedEdge, refusal.Reason);
        Assert.DoesNotContain("The source returned no rows", refusal.Statement, StringComparison.Ordinal);
        Assert.Contains("never refreshed", refusal.Statement, StringComparison.Ordinal);
        Assert.Empty(sessions.Opened);
    }

    /// <summary>The state of a copy is known, so the refusal tells it: the groups asked, with no time for a copy that was never refreshed.</summary>
    [Fact]
    public async Task The_refusal_for_want_of_an_edge_reports_the_groups_asked_and_as_of_when()
    {
        var edges = new Partitions { ["g-office"] = [], ["g-plant"] = [] };
        edges.AsOf["g-plant"] = DateTimeOffset.Parse("2026-11-19T07:58:41Z", System.Globalization.CultureInfo.InvariantCulture);

        var answer = await Back(new FakeSessions("alice"), edges, "Item", "I-100", ["ordered_by"], ["quantity"]);

        var refused = Assert.IsType<Refused>(answer);
        Assert.Equal(RefusalReason.NoMaterializedEdge, refused.Refusal.Reason);
        Assert.Equal([("g-office", (DateTimeOffset?)null), ("g-plant", DateTimeOffset.Parse("2026-11-19T07:58:41Z", System.Globalization.CultureInfo.InvariantCulture))], refused.Partitions!.Select(p => (p.Name, p.AsOf)));
        Assert.All(refused.Partitions!, p => Assert.False(p.Blocked || p.Incomplete));
    }

    /// <summary>Crossing an identity the groups hold nothing for is refused the same way (the person sees the entity, so it is not the source's silence).</summary>
    [Fact]
    public async Task Crossing_an_identity_no_group_holds_anything_for_is_refused_for_its_edges()
    {
        var sessions = new FakeSessions("alice");

        var answer = await Back(sessions, new Partitions { ["g-plant"] = [] }, "Item", "I-100", ["same_item"], ["name"]);

        Assert.Equal(RefusalReason.NoMaterializedEdge, Assert.IsType<Refused>(answer).Refusal.Reason);
    }

    [Fact]
    public async Task A_backward_step_follows_the_forward_ones_and_the_path_carries_them_all()
    {
        var answer = await Back(new FakeSessions("alice"), Plant, "WorkOrder", "WO-3", ["orders_item", "ordered_by"], ["quantity"]);

        var claims = Assert.IsType<Answered>(answer).Claims;
        Assert.Equal(["WO-1", "WO-3"], claims.Select(c => c.Entity.Key));
        Assert.Equal(
            [new Hop("orders_item", new EntityKey("WorkOrder", "WO-3"), new EntityKey("Item", "I-100")) { Source = Read("mes", "work_orders", "WO-3") }, Backwards("I-100", "WO-1", "g-plant")],
            claims[0].Paths[0]);
    }

    // g-plant's identities: I-100 is one thing with materials M-1 and M-2.
    private static Partitions Things()
    {
        var plant = new Partitions { ["g-plant"] = [] };
        plant.Things.Add(("g-plant", "same_item", [("Item", "I-100"), ("Material", "M-1"), ("Material", "M-2")]));
        return plant;
    }

    // Crossing an identity cites the row of the entity crossed to, read as the person.
    private static Hop Same(string from, string fromKey, string to, string toKey) =>
        new("same_item", new EntityKey(from, fromKey), new EntityKey(to, toKey))
        {
            Partition = "g-plant",
            Identity = IdentityDecision.Automatic,
            Source = to == "Material" ? Read("mes", "materials", toKey) : Read("erp", "visible_items", toKey),
        };

    /// <summary>Crossing an identity answers each entity of the other type its partition holds the same, read as the person, the hop saying who held them one.</summary>
    [Fact]
    public async Task Crossing_an_identity_answers_each_entity_its_partition_holds_the_same_thing()
    {
        var sessions = new FakeSessions("alice");

        var answer = await Back(sessions, Things(), "Item", "I-100", ["same_item"], ["name"]);

        var claims = Assert.IsType<Answered>(answer).Claims;
        Assert.Equal([("M-1", "Bracket"), ("M-2", "Bracket (old code)")], claims.Select(c => (c.Entity.Key, c.Value.GetString())));
        Assert.Equal([Same("Item", "I-100", "Material", "M-1")], claims[0].Paths[0]);
        Assert.Equal([new PartitionRead("g-plant", null, Blocked: false, Incomplete: false)], answer.Partitions);
        // The entity crossed from is read first, as the person, and then each member as the person.
        Assert.Equal(["erp visible_items item_code=I-100 []", "mes materials mat_no=M-1 [mat_name]", "mes materials mat_no=M-2 [mat_name]"], sessions.Reads);
    }

    /// <summary>A member the person does not see is not answered; the partition says it was blocked, and no more.</summary>
    [Fact]
    public async Task A_member_the_person_does_not_see_is_not_answered_and_its_partition_is_blocked()
    {
        var answer = await Back(new FakeSessions("bob"), Things(), "Item", "I-100", ["same_item"], ["name"]);

        Assert.Equal(["M-1"], Assert.IsType<Answered>(answer).Claims.Select(c => c.Entity.Key));
        Assert.True(Assert.Single(answer.Partitions!).Blocked);
    }

    /// <summary>
    /// The entity an identity is crossed from is read as the person too. A person who does not see it
    /// does not get the group's word that it is the same as another — the refusal is the one a visible entity with no
    /// counterpart gets, and nothing of the other side is read.
    /// </summary>
    [Fact]
    public async Task An_identity_is_not_crossed_from_an_entity_the_person_does_not_see()
    {
        var sessions = new FakeSessions("bob");

        var answer = await Back(sessions, Things(), "Material", "M-2", ["same_item"], ["name"]);

        Assert.Equal(new Refusal(RefusalReason.NoVisibleResult, 1, "same_item", "erp"), Assert.IsType<Refused>(answer).Refusal);
        Assert.Null(answer.Partitions);
        Assert.Equal(["mes materials mat_no=M-2 []"], sessions.Reads);
    }

    /// <summary>The walk goes on from the entity an identity led to: a material's supplier is read through the ERP item it is.</summary>
    [Fact]
    public async Task The_walk_goes_on_from_the_entity_an_identity_led_to()
    {
        var answer = await Back(new FakeSessions("alice"), Things(), "Material", "M-1", ["same_item", "supplied_by"], ["name"]);

        var claim = Assert.Single(Assert.IsType<Answered>(answer).Claims);
        Assert.Equal("Hanbit Parts", claim.Value.GetString());
        Assert.Equal(
            [Same("Material", "M-1", "Item", "I-100"), new Hop("supplied_by", new EntityKey("Item", "I-100"), new EntityKey("Supplier", "S-1")) { Source = Read("erp", "visible_items", "I-100") }],
            claim.Paths[0]);
    }

    /// <summary>An identity step is bounded as a backward one is — more members than the limit and none is read.</summary>
    [Fact]
    public async Task An_identity_step_with_more_members_than_the_limit_reads_none()
    {
        var sessions = new FakeSessions("alice");
        var narrow = new LookupWalker(new FixedCatalog(Ontology.Ontology.Create(Rig)), new FixedClock(ReadAt), maxCandidatesPerStep: 1);

        var thrown = await Assert.ThrowsAsync<TooBroadException>(() => Back(sessions, Things(), "Item", "I-100", ["same_item"], ["name"], narrow));

        Assert.Equal((1, "same_item"), (thrown.AtHop, thrown.Relation));
        Assert.DoesNotContain(sessions.Reads, r => r.Contains("materials", StringComparison.Ordinal));
    }

    /// <summary>The limit is no side channel: an entity the person does not see is refused, not reported too broad.</summary>
    [Fact]
    public async Task An_unseen_entity_with_too_many_counterparts_is_refused_not_reported_too_broad()
    {
        var narrow = new LookupWalker(new FixedCatalog(Ontology.Ontology.Create(Rig)), new FixedClock(ReadAt), maxCandidatesPerStep: 1);

        var answer = await Back(new FakeSessions("bob"), Things(), "Material", "M-2", ["same_item"], ["name"], narrow);

        Assert.Equal(RefusalReason.NoVisibleResult, Assert.IsType<Refused>(answer).Refusal.Reason);
    }

    [Fact]
    public async Task Crossing_an_identity_for_a_person_in_no_partition_is_refused_as_such()
    {
        var answer = await Run(new FakeSessions("alice"), "Item", "I-100", ["same_item"], ["name"]);

        Assert.Equal(RefusalReason.NoMaterializedPartition, Assert.IsType<Refused>(answer).Refusal.Reason);
    }

    private static readonly EntityTypeDeclaration Line = new("Line", "mes", "lines", "line_no", new Dictionary<string, string> { ["order"] = "order_ref", ["seq"] = "seq", ["quantity"] = "qty", ["unit"] = "unit", ["state"] = "state" })
    {
        FieldLabels = new Dictionary<string, string> { ["state"] = "Progress" },
        Codes = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["state"] = new Dictionary<string, string> { ["D"] = "in production" } },
        Units = new Dictionary<string, UnitDeclaration> { ["quantity"] = new() { Field = "unit" } },
    };

    private static readonly LookupWalker Lines = new(new FixedCatalog(Ontology.Ontology.Create(
    [
        Line,
        new EntityTypeDeclaration("Order", "mes", "orders", "order_no", new Dictionary<string, string> { ["title"] = "title" }),
        new EntityTypeDeclaration("Receipt", "erp", "receipts", "receipt_no", new Dictionary<string, string> { ["line"] = "line_ref", ["count"] = "count", ["weight"] = "weight" })
        {
            Units = new Dictionary<string, UnitDeclaration> { ["count"] = new() { Through = "received_for", Field = "unit" }, ["weight"] = new() { Is = "kg" } },
        },
        new RelationDeclaration("line_of", "Line", "order", "Order", Inverse: "lines") { Part = true, Order = "seq" },
        new RelationDeclaration("received_for", "Receipt", "line", "Line"),
    ])), new FixedClock(ReadAt));

    private static async Task<IReadOnlyList<Claim>> Said(FakeSessions sessions, string type, string key, string[] path, params string[] read) =>
        Assert.IsType<Answered>(await Back(sessions, NoMaterializedRelations.Instance, type, key, path, read, Lines)).Claims;

    /// <summary>A field people have a word for is answered with it beside the name a call uses, in a claim and in a candidate; one without is not.</summary>
    [Fact]
    public async Task A_field_is_answered_with_what_people_call_it()
    {
        var claims = await Said(new FakeSessions("alice"), "Order", "O-1", ["lines"], "state", "quantity");

        Assert.Equal([("quantity", null), ("state", "Progress")], claims.Select(c => (c.Field, c.FieldLabel)).Distinct().OrderBy(f => f.Field, StringComparer.Ordinal));

        var candidates = Assert.IsType<Candidates>(await Find(new FakeSessions("alice"), "Line", "order", "O-1", [], ["state"], Lines));
        Assert.All(candidates.Entities, c => Assert.Equal([("state", "Progress")], c.Fields!.Select(f => (f.Field, f.FieldLabel))));
    }

    /// <summary>A code is answered as the record holds it, with what the ontology says it stands for; one it does not list has no meaning said.</summary>
    [Fact]
    public async Task A_code_is_answered_with_what_it_stands_for()
    {
        var claims = await Said(new FakeSessions("alice"), "Order", "O-1", ["lines"], "state");

        Assert.Equal([("X", null), ("D", "in production"), (null, null)], claims.Select(c => (c.Value.GetString(), c.Meaning)));
    }

    /// <summary>The parts of a whole come in the declared order — by number though the source keeps it as text — and one with no place comes last.</summary>
    [Fact]
    public async Task Parts_are_answered_in_their_order_from_the_source_and_from_the_groups()
    {
        var groups = new Partitions { ["planning"] = [("line_of", "O-1", "LN-1"), ("line_of", "O-1", "LN-9")], ["sales"] = [("line_of", "O-1", "LN-5")] };

        Assert.Equal(["LN-5", "LN-9", "LN-1"], (await Said(new FakeSessions("alice"), "Order", "O-1", ["lines"], "quantity")).Select(c => c.Entity.Key));
        Assert.Equal(["LN-5", "LN-9", "LN-1"],
            Assert.IsType<Answered>(await Back(new FakeSessions("alice"), groups, "Order", "O-1", ["lines"], ["quantity"], Lines)).Claims.Select(c => c.Entity.Key));
    }

    /// <summary>A unit its own record says is read with the value and cites that record; one the record leaves blank is said to be unknown.</summary>
    [Fact]
    public async Task A_number_is_answered_in_the_unit_its_record_says()
    {
        var sessions = new FakeSessions("alice");

        var claims = await Said(sessions, "Order", "O-1", ["lines"], "quantity");

        Assert.Equal(["kg", "EA", null], claims.Select(c => c.Unit!.Value));
        Assert.Equal(["LN-5", "LN-9", "LN-1"], claims.Select(c => c.Unit!.Source!.Record));
        Assert.Single(sessions.Reads);
    }

    /// <summary>A unit said by the record a relation leads to is read there, as the person, and cites it.</summary>
    [Fact]
    public async Task A_number_is_answered_in_the_unit_the_record_it_points_at_says()
    {
        var claims = await Said(new FakeSessions("alice"), "Receipt", "R-1", [], "count", "weight");

        Assert.Equal(new ValueUnit("kg") { Source = Read("mes", "lines", "LN-5") }, claims[0].Unit);
        Assert.Equal(new ValueUnit("kg"), claims[1].Unit);
    }

    /// <summary>
    /// A unit that was not found is not left out: the number would read as one that has none. Nobody showed the record that says it;
    /// or the record names none to ask, and is itself what was read. A number that is not there needs no unit.
    /// </summary>
    [Fact]
    public async Task A_unit_that_was_not_found_is_said_to_be_unknown()
    {
        Assert.Equal(new ValueUnit(null), (await Said(new FakeSessions("bob"), "Receipt", "R-1", [], "count"))[0].Unit);

        var claims = await Said(new FakeSessions("bob"), "Receipt", "R-2", [], "count", "weight");
        Assert.Equal(new ValueUnit(null) { Source = Read("erp", "receipts", "R-2") }, claims[0].Unit);
        Assert.Null(claims[1].Unit);
    }

    /// <summary>What the walk passes is read with its end: each fact cites the record it stands in and only the steps that led there.</summary>
    [Fact]
    public async Task Fields_of_what_a_walk_passes_are_answered_beside_the_ones_at_its_end()
    {
        var claims = Assert.IsType<Answered>(await Run(new FakeSessions("alice"), "WorkOrder", "WO-1", ["orders_item", "supplied_by"], ["quantity", "supplier", "name"])).Claims;

        Assert.Equal(["WO-1 quantity 50 steps:0", "I-100 supplier S-1 steps:1", "S-1 name Hanbit Parts steps:2"],
            claims.Select(c => $"{c.Entity.Key} {c.Field} {c.Value} steps:{c.Paths[0].Count}"));
        Assert.Equal(["work_orders", "visible_items", "visible_suppliers"], claims.Select(c => c.Sources[0].Table));
    }

    /// <summary>A step back or across an identity needs no row of where it stands; one is read there, as the person, when a field of it is asked.</summary>
    [Fact]
    public async Task What_a_step_back_or_across_an_identity_leaves_is_read_when_asked()
    {
        var sessions = new FakeSessions("alice");
        var back = Assert.IsType<Answered>(await Back(sessions, NoMaterializedRelations.Instance, "Item", "I-100", ["ordered_by"], ["name", "quantity"])).Claims;
        var across = Assert.IsType<Answered>(await Back(new FakeSessions("alice"), Things(), "Item", "I-100", ["same_item"], ["supplier", "name"])).Claims;

        // The item both orders lead back to is one fact, not one for each.
        Assert.Equal(["I-100 name Bracket", "WO-1 quantity 50", "WO-3 quantity 10"], back.Select(c => $"{c.Entity.Key} {c.Field} {c.Value}"));
        Assert.Equal(2, sessions.Reads.Count);
        Assert.Equal(["I-100 supplier", "M-1 name", "M-2 name"], across.Select(c => $"{c.Entity.Key} {c.Field}"));
    }

    /// <summary>Asking a field of what the walk passes shows nobody what they may not see: a start the person is not shown ends the walk there.</summary>
    [Fact]
    public async Task A_passed_entity_the_person_is_not_shown_ends_the_walk_there()
    {
        // Bob is shown the order and its item, not the supplier: the walk is refused there, and nothing before it is given in its place.
        var refused = Assert.IsType<Refused>(await Run(new FakeSessions("bob"), "WorkOrder", "WO-2", ["orders_item", "supplied_by"], ["quantity", "name"])).Refusal;
        var start = Assert.IsType<Refused>(await Back(new FakeSessions("bob"), NoMaterializedRelations.Instance, "Item", "I-404", ["ordered_by"], ["name", "quantity"])).Refusal;

        Assert.Equal((2, "erp"), (refused.AtHop, refused.System));
        Assert.Equal((0, "erp"), (start.AtHop, start.System));
    }

    /// <summary>A code and a unit passed on the way are said as they are at the end.</summary>
    [Fact]
    public async Task A_passed_field_says_its_code_and_its_unit()
    {
        var claims = await Said(new FakeSessions("bob"), "Line", "LN-9", ["line_of"], "state", "quantity", "title");

        Assert.Equal([("state", "in production", null), ("quantity", null, "EA"), ("title", null, null)], claims.Select(c => (c.Field, c.Meaning, c.Unit?.Value)));
    }

    /// <summary>Whoever sees a system whole is told, when it shows them nothing, that it was not kept from them; what a group's pass led to is not said to be absent.</summary>
    [Fact]
    public async Task A_refusal_names_the_group_that_sees_the_system_whole_only_when_its_rows_were_read()
    {
        var whole = new WholeSessions(new FakeSessions("alice"), "mes", "plant");

        Assert.Equal("plant", Assert.IsType<Refused>(await Run(whole, "WorkOrder", "WO-404", [], ["quantity"])).Refusal.VisibleTo);
        Assert.Null(Assert.IsType<Refused>(await Run(whole, "Item", "I-404", [], ["name"])).Refusal.VisibleTo);
        Assert.Null(Assert.IsType<Refused>(await Run(new FakeSessions("alice"), "WorkOrder", "WO-404", [], ["quantity"])).Refusal.VisibleTo);

        var stale = new Partitions { ["g-plant"] = [("orders_item", "I-100", "WO-404")] };
        var led = await Walker.RunAsync(new LookupCall(new EntityKey("Item", "I-100"), ["ordered_by"], ["quantity"]), whole, stale, TestContext.Current.CancellationToken);
        Assert.Null(Assert.IsType<Refused>(led).Refusal.VisibleTo);
    }

    private sealed class WholeSessions(FakeSessions inner, string system, string group) : ISourceSessions
    {
        public ValueTask<ISourceSession> OpenAsync(string name, CancellationToken cancellationToken = default) => inner.OpenAsync(name, cancellationToken);

        public string? VisibleTo(string name) => name == system ? group : null;
    }

    /// <summary>Candidates say their fields as a claim would: what a code stands for and what a number is counted in.</summary>
    [Fact]
    public async Task Candidates_say_what_their_codes_and_numbers_are()
    {
        var answer = await Find(new FakeSessions("bob"), "Line", "order", "O-1", [], ["state", "quantity"], Lines);
        Assert.Equal("in production", Assert.IsType<Answered>(answer).Claims[0].Meaning);

        var offered = Assert.IsType<Candidates>(await Find(new FakeSessions("alice"), "Line", "order", "O-1", [], ["state", "quantity"], Lines));
        var fields = offered.Entities.Single(e => e.Entity.Key == "LN-9").Fields!;
        Assert.Equal(("in production", "EA"), (fields[0].Meaning, fields[1].Unit!.Value));
    }

    /// <summary>Each group's edges as its pass found them: (relation, entity led to, entity it leaves).</summary>
    private sealed class Partitions : Dictionary<string, (string Relation, string To, string From)[]>, IMaterializedRelations
    {
        IReadOnlyList<string> IMaterializedRelations.Partitions => [.. Keys.Order(StringComparer.Ordinal)];

        public Dictionary<string, DateTimeOffset> AsOf { get; } = [];

        public List<string> AsOfAsked { get; } = [];

        public HashSet<string> Incomplete { get; } = [];

        /// <summary>Each group's things, by identity: the entities it holds to be one.</summary>
        public List<(string Partition, string Identity, (string Type, string Key)[] Members)> Things { get; } = [];

        public ValueTask<PartitionEdges> SameAsAsync(string partition, IdentityDeclaration identity, string type, string key, int limit, CancellationToken cancellationToken = default)
        {
            var other = type == identity.First ? identity.Second : identity.First;
            var thing = Things.FirstOrDefault(t => t.Partition == partition && t.Identity == identity.Name && t.Members.Contains((type, key)));
            return ValueTask.FromResult(new PartitionEdges(
                [.. (thing.Members ?? []).Where(m => m != (type, key) && m.Type == other).Select(m => m.Key)],
                Incomplete.Contains(partition)));
        }

        public ValueTask<PartitionEdges> LeadingToAsync(string partition, RelationDeclaration relation, string toKey, int limit, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new PartitionEdges(
                [.. this[partition].Where(e => e.Relation == relation.Name && e.To == toKey).Select(e => e.From).Take(limit + 1)],
                Incomplete.Contains(partition)));

        public ValueTask<DateTimeOffset?> AsOfAsync(string partition, CancellationToken cancellationToken = default)
        {
            AsOfAsked.Add(partition);
            return ValueTask.FromResult<DateTimeOffset?>(AsOf.TryGetValue(partition, out var asOf) ? asOf : null);
        }
    }

    private sealed class FixedCatalog(Ontology.Ontology ontology) : IOntologyCatalog
    {
        public ValueTask<Ontology.Ontology> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(ontology);
    }

    private sealed class FakeSessions(string person, string? failToCloseFor = null) : ISourceSessions
    {
        public List<string> Opened { get; } = [];

        public List<string> Reads { get; } = [];

        public int Disposed { get; set; }

        public ValueTask<ISourceSession> OpenAsync(string system, CancellationToken cancellationToken = default)
        {
            Opened.Add(system);
            return ValueTask.FromResult<ISourceSession>(new Session(this, system));
        }

        private sealed class Session(FakeSessions owner, string system) : ISourceSession, ISearchedSource, IIntegerColumns
        {
            public ValueTask<bool> HoldsIntegersAsync(string table, string column, CancellationToken cancellationToken = default) => ValueTask.FromResult(column == "qty");

            public ValueTask<IReadOnlyList<SourceRow>> SearchAsync(string table, KeyParts keyColumn, string column, string words, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default)
            {
                owner.Reads.Add($"{system} {table} {column}~{words} [{string.Join(",", columns)}] limit {limit}");
                IReadOnlyList<SourceRow> rows =
                [
                    .. Rows
                        .Where(r => r.System == system && r.Table == table && r.SeenBy.Contains(owner.Person)
                            && (column == keyColumn ? r.Key : r.Values.GetValueOrDefault(column) as string)?.Contains(words, StringComparison.OrdinalIgnoreCase) == true)
                        .OrderBy(r => r.Key, StringComparer.Ordinal)
                        .Take(limit)
                        .Select(r => new SourceRow(r.Key, columns.ToDictionary(c => c, c => JsonSerializer.SerializeToElement(c == keyColumn ? r.Key : r.Values[c])))),
                ];
                return ValueTask.FromResult(rows);
            }

            public ValueTask<IReadOnlyList<SourceRow>> ReadAsync(string table, KeyParts keyColumn, KeyParts key, IReadOnlyList<string> columns, CancellationToken cancellationToken = default)
            {
                owner.Reads.Add($"{system} {table} {keyColumn}={key} [{string.Join(",", columns)}]");
                IReadOnlyList<SourceRow> rows =
                [
                    .. Rows
                        .Where(r => r.System == system && r.Table == table && r.Key == key && r.SeenBy.Contains(owner.Person))
                        .Select(r => new SourceRow(r.Key, columns.ToDictionary(c => c, c => JsonSerializer.SerializeToElement(r.Values[c])))),
                ];
                return ValueTask.FromResult(rows);
            }

            public ValueTask<IReadOnlyList<SourceRow>> FindAsync(string table, KeyParts keyColumn, KeyParts column, KeyParts value, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default)
            {
                owner.Reads.Add($"{system} {table} {column}={value} [{string.Join(",", columns)}] limit {limit}");
                IReadOnlyList<SourceRow> rows =
                [
                    .. Rows
                        .Where(r => r.System == system && r.Table == table && r.SeenBy.Contains(owner.Person)
                            && r.Values.TryGetValue(column.Text, out var held) && Convert.ToString(held, System.Globalization.CultureInfo.InvariantCulture) == value)
                        .OrderBy(r => r.Key, StringComparer.Ordinal)
                        .Take(limit)
                        .Select(r => new SourceRow(r.Key, columns.ToDictionary(c => c, c => JsonSerializer.SerializeToElement(r.Values[c])))),
                ];
                return ValueTask.FromResult(rows);
            }

            public IAsyncEnumerable<SourceRow> ScanAsync(string table, KeyParts keyColumn, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException("A walk reads rows by key or finds them by a field; it never scans a table.");

            public ValueTask DisposeAsync()
            {
                owner.Disposed++;
                return system == owner.FailToCloseFor ? throw new InvalidOperationException("The connection is already closed.") : ValueTask.CompletedTask;
            }
        }

        private string Person => person;

        private string? FailToCloseFor => failToCloseFor;
    }

    [Fact]
    public async Task A_source_says_when_it_was_read_and_says_so_on_the_wire()
    {
        var answer = Assert.IsType<Answered>(await Run(new FakeSessions("alice"), "WorkOrder", "WO-1", [], ["quantity"]));

        var source = Assert.Single(Assert.Single(answer.Claims).Sources);
        Assert.Equal(ReadAt, source.ReadAt);
        var wire = System.Text.Json.JsonSerializer.SerializeToElement<LookupAnswer>(answer, ContractJson.Default.LookupAnswer);
        Assert.Equal("2026-10-25T02:00:00+00:00", wire.GetProperty("claims")[0].GetProperty("sources")[0].GetProperty("readAt").GetString());
        var named = System.Text.Json.JsonSerializer.SerializeToElement(new SourceRecord("mes", "work_orders", "WO-1"), ContractJson.Default.SourceRecord);
        Assert.False(named.TryGetProperty("readAt", out _), "a record named without being read has no read time");
    }

    /// <summary>
    /// A system read from a copy: every source record of it, on a claim and on a hop, and a refusal at it say up to when the copy is
    /// current — and a source read itself, in the same walk, says nothing of it.
    /// </summary>
    [Fact]
    public async Task What_is_read_from_a_copy_says_up_to_when_the_copy_is_current()
    {
        var caught = ReadAt.AddMinutes(-7);
        var copies = new CopiedSessions(new FakeSessions("bob"), "erp", caught);

        var answered = Assert.IsType<Answered>(await Run(copies, "WorkOrder", "WO-1", ["orders_item", "supplied_by"], ["name"]));
        var claim = Assert.Single(answered.Claims);
        var source = Assert.Single(claim.Sources);
        Assert.Equal((ReadAt, caught), (source.ReadAt, source.AsOf));
        Assert.Equal([null, caught], Assert.Single(claim.Paths).Select(h => h.Source!.AsOf));

        var refused = Assert.IsType<Refused>(await Run(copies, "WorkOrder", "WO-2", ["orders_item", "supplied_by"], ["name"]));
        Assert.Equal(("erp", caught), (refused.Refusal.System, refused.Refusal.AsOf));
        Assert.Null(Assert.IsType<Refused>(await Run(copies, "WorkOrder", "WO-3", [], ["quantity"])).Refusal.AsOf);
    }

    /// <summary>Sessions whose <paramref name="copied"/> system is a copy, current to <paramref name="asOf"/> once something of a table was read.</summary>
    private sealed class CopiedSessions(ISourceSessions inner, string copied, DateTimeOffset asOf) : ISourceSessions
    {
        public async ValueTask<ISourceSession> OpenAsync(string system, CancellationToken cancellationToken = default)
        {
            var session = await inner.OpenAsync(system, cancellationToken);
            return system == copied ? new Copy(session, asOf) : session;
        }

        private sealed class Copy(ISourceSession inner, DateTimeOffset asOf) : ISourceSession, ICopiedSource
        {
            private readonly HashSet<string> _read = [];

            public DateTimeOffset? AsOf(string table) => _read.Contains(table) ? asOf : null;

            public ValueTask<IReadOnlyList<SourceRow>> ReadAsync(string table, KeyParts keyColumn, KeyParts key, IReadOnlyList<string> columns, CancellationToken cancellationToken = default)
            {
                _read.Add(table);
                return inner.ReadAsync(table, keyColumn, key, columns, cancellationToken);
            }

            public ValueTask<IReadOnlyList<SourceRow>> FindAsync(string table, KeyParts keyColumn, KeyParts column, KeyParts value, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default)
            {
                _read.Add(table);
                return inner.FindAsync(table, keyColumn, column, value, columns, limit, cancellationToken);
            }

            public IAsyncEnumerable<SourceRow> ScanAsync(string table, KeyParts keyColumn, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
                inner.ScanAsync(table, keyColumn, columns, cancellationToken);

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
