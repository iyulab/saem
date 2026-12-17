using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Saem.Contracts;
using Xunit;

namespace Saem.Materialization.Tests;

/// <summary>
/// The edge store against a stand-in Formbase that keeps documents by record key and projects them the way
/// Formbase documents it (each record once, its latest document; a retired record gone). The live
/// counterpart writes into a group's Formbase on the rig.
/// </summary>
public sealed class FormbaseEdgeStoreTests
{
    private static readonly SourceRecord WorkOrderRow = new("mes", "work_orders", "WO-1");

    private static MaterializedEdge Edge(string from, string to, string relation = "orders_item") =>
        new($"https://example.org/WorkOrder/{from}", relation, $"https://example.org/Item/{to}", WorkOrderRow with { Record = from });

    [Fact]
    public async Task A_first_pass_declares_the_edge_shape_files_every_edge_and_projects_them()
    {
        var formbase = new FakeFormbase();

        var write = await new FormbaseEdgeStore("g-plant", formbase.Client).ReplaceAsync(Of(Edge("WO-1", "I-1"), Edge("WO-2", "I-2")), TestContext.Current.CancellationToken);

        Assert.Equal(new EdgeWrite(Written: 2, Unchanged: 0, Retired: 0), write with { ReadFrom = null, RowsRead = 0 });
        var declaration = Assert.IsType<JsonObject>(formbase.Declaration);
        Assert.Equal("saem_edges", (string?)declaration["tableName"]);
        Assert.Equal(
            ["from_iri", "relation", "to_iri", "source_system", "source_table", "source_record"],
            declaration["fields"]!.AsArray().Select(f => (string?)f!["name"]));
        Assert.All(declaration["fields"]!.AsArray(), f => Assert.Equal(("text", false), ((string?)f!["type"], (bool)f["nullable"]!)));
        Assert.Equal([Edge("WO-1", "I-1"), Edge("WO-2", "I-2")], await new FormbaseEdgeStore("g-plant", formbase.Client).ReadAsync(TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>A document carries the edge's six fields and nothing else — there is nowhere a record's body could go.</summary>
    [Fact]
    public async Task A_filed_edge_carries_only_the_edge_fields()
    {
        var formbase = new FakeFormbase();

        await new FormbaseEdgeStore("g-plant", formbase.Client).ReplaceAsync(Of(Edge("WO-1", "I-1")), TestContext.Current.CancellationToken);

        var document = Assert.Single(formbase.Stream).Body!;
        Assert.Equal(["from_iri", "relation", "to_iri", "source_system", "source_table", "source_record"], document.Select(p => p.Key));
        Assert.Equal("orders_item https://example.org/WorkOrder/WO-1", Assert.Single(formbase.Stream).Key);
    }

    [Fact]
    public async Task A_pass_made_again_over_the_same_edges_sends_nothing()
    {
        var formbase = new FakeFormbase();
        var store = new FormbaseEdgeStore("g-plant", formbase.Client);
        await store.ReplaceAsync(Of(Edge("WO-1", "I-1"), Edge("WO-2", "I-2")), TestContext.Current.CancellationToken);

        var again = await store.ReplaceAsync(Of(Edge("WO-2", "I-2"), Edge("WO-1", "I-1")), TestContext.Current.CancellationToken);

        Assert.Equal(new EdgeWrite(Written: 0, Unchanged: 2, Retired: 0), again with { ReadFrom = null, RowsRead = 0 });
        Assert.Equal(2, formbase.Stream.Count);
    }

    [Fact]
    public async Task An_entity_that_now_leads_elsewhere_is_corrected_and_one_no_longer_given_is_retired()
    {
        var formbase = new FakeFormbase();
        var store = new FormbaseEdgeStore("g-plant", formbase.Client);
        await store.ReplaceAsync(Of(Edge("WO-1", "I-1"), Edge("WO-2", "I-2")), TestContext.Current.CancellationToken);

        var next = await store.ReplaceAsync(Of(Edge("WO-1", "I-9")), TestContext.Current.CancellationToken);

        Assert.Equal(new EdgeWrite(Written: 1, Unchanged: 0, Retired: 1), next with { ReadFrom = null, RowsRead = 0 });
        Assert.Equal([Edge("WO-1", "I-9")], await store.ReadAsync(TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>Walked backwards, a relation gives the edges that lead to one entity — asked of the store by its fields.</summary>
    [Fact]
    public async Task The_edges_leading_to_an_entity_are_those_of_the_relation_whose_target_it_is()
    {
        var formbase = new FakeFormbase();
        var store = new FormbaseEdgeStore("g-plant", formbase.Client);
        await store.ReplaceAsync(Of(Edge("WO-1", "I-1"), Edge("WO-2", "I-2"), Edge("WO-3", "I-1"), Edge("WO-4", "I-1", relation: "replaces")), TestContext.Current.CancellationToken);

        var leading = await store.LeadingToAsync("orders_item", "https://example.org/Item/I-1", 50, TestContext.Current.CancellationToken);

        Assert.Equal([Edge("WO-1", "I-1"), Edge("WO-3", "I-1")], leading.Edges);
        Assert.False(leading.Incomplete);
        Assert.Empty((await new FormbaseEdgeStore("g-plant", new FakeFormbase().Client).LeadingToAsync("orders_item", "https://example.org/Item/I-1", 50, TestContext.Current.CancellationToken)).Edges);
    }

    /// <summary>A limit stops the read at one past it: enough to know there are more, without reading them all.</summary>
    [Fact]
    public async Task The_edges_leading_to_an_entity_are_read_to_one_past_the_limit()
    {
        var formbase = new FakeFormbase();
        var store = new FormbaseEdgeStore("g-plant", formbase.Client);
        await store.ReplaceAsync(Of(Edge("WO-1", "I-1"), Edge("WO-2", "I-1"), Edge("WO-3", "I-1"), Edge("WO-4", "I-1")), TestContext.Current.CancellationToken);

        var leading = await store.LeadingToAsync("orders_item", "https://example.org/Item/I-1", 1, TestContext.Current.CancellationToken);

        Assert.Equal(2, leading.Edges.Count);
    }

    /// <summary>
    /// A projection that skipped a document is read over the rows that stand for a lookup, and the read says it is
    /// incomplete: an edge is a candidate read again as the person, so a missing one can only leave an answer out.
    /// A pass never reads on — what it cannot see it cannot retire — nor does a read of the whole store.
    /// </summary>
    [Fact]
    public async Task A_lookup_reads_a_partly_skipped_projection_over_what_stands_and_a_pass_does_not()
    {
        var ct = TestContext.Current.CancellationToken;
        var formbase = new FakeFormbase();
        await new FormbaseEdgeStore("g-plant", formbase.Client).ReplaceAsync(Of(Edge("WO-1", "I-1")), ct);
        formbase.Edges.Skipped = 1;
        var store = new FormbaseEdgeStore("g-plant", formbase.Client);

        var leading = await store.LeadingToAsync("orders_item", "https://example.org/Item/I-1", 50, ct);

        Assert.Equal([Edge("WO-1", "I-1")], leading.Edges);
        Assert.True(leading.Incomplete);
        Assert.Equal(1, leading.SkippedDocuments);
        await Assert.ThrowsAsync<EdgeStoreException>(() => store.ReplaceAsync(Of(Edge("WO-1", "I-1")), ct));
        await Assert.ThrowsAsync<EdgeStoreException>(async () => await store.ReadAsync(ct).ToListAsync(ct));
    }

    /// <summary>A store compared with the edges a pass would give now — counts of what agrees and what does not, nothing written.</summary>
    [Fact]
    public async Task A_store_compared_with_the_edges_a_pass_would_give_counts_what_differs_and_writes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var formbase = new FakeFormbase();
        var store = new FormbaseEdgeStore("g-plant", formbase.Client);
        await store.ReplaceAsync(Of(Edge("WO-1", "I-1"), Edge("WO-2", "I-2"), Edge("WO-3", "I-3")), ct);
        var appended = formbase.Stream.Count;

        var same = await store.CompareAsync(Of(Edge("WO-1", "I-1"), Edge("WO-2", "I-2"), Edge("WO-3", "I-3")), ct);
        var drifted = await store.CompareAsync(Of(Edge("WO-1", "I-1"), Edge("WO-2", "I-9"), Edge("WO-4", "I-4")), ct);

        Assert.True(same.Agrees);
        Assert.Equal(new EdgeComparison(Matching: 1, Missing: 1, Differing: 1, Extra: 1, SkippedDocuments: 0), drifted);
        Assert.False(drifted.Agrees);
        Assert.Equal(appended, formbase.Stream.Count);
        Assert.Equal(new EdgeComparison(0, 2, 0, 0, 0), await new FormbaseEdgeStore("g-plant", new FakeFormbase().Client).CompareAsync(Of(Edge("WO-1", "I-1"), Edge("WO-2", "I-2")), ct));
    }

    /// <summary>A projection that skipped documents does not agree, whatever else matches: it holds edges it cannot show.</summary>
    [Fact]
    public async Task A_store_whose_projection_skipped_documents_does_not_agree()
    {
        var ct = TestContext.Current.CancellationToken;
        var formbase = new FakeFormbase();
        await new FormbaseEdgeStore("g-plant", formbase.Client).ReplaceAsync(Of(Edge("WO-1", "I-1")), ct);
        formbase.Edges.Skipped = 2;

        var comparison = await new FormbaseEdgeStore("g-plant", formbase.Client).CompareAsync(Of(Edge("WO-1", "I-1")), ct);

        Assert.Equal(new EdgeComparison(1, 0, 0, 0, 2), comparison);
        Assert.False(comparison.Agrees);
    }

    [Fact]
    public async Task A_form_type_declared_with_another_shape_is_not_written_over()
    {
        var formbase = new FakeFormbase
        {
            Declaration = new JsonObject
            {
                ["tableName"] = "saem_edges",
                ["declarationVersion"] = 1,
                ["fields"] = new JsonArray(new JsonObject { ["name"] = "from_iri", ["type"] = "text", ["nullable"] = false }, new JsonObject { ["name"] = "body", ["type"] = "jsonb", ["nullable"] = true }),
            },
        };

        await Assert.ThrowsAsync<EdgeStoreException>(() => new FormbaseEdgeStore("g-plant", formbase.Client).ReplaceAsync(Of(Edge("WO-1", "I-1")), TestContext.Current.CancellationToken));
        Assert.Empty(formbase.Stream);
    }

    private static string Iri(string workOrder) => $"https://example.org/WorkOrder/{workOrder}";

    private static readonly IReadOnlySet<string> Whole = new HashSet<string>();

    private static readonly IReadOnlyDictionary<string, string> None = new Dictionary<string, string>();

    private static async IAsyncEnumerable<EdgeRow> Rows(params EdgeRow[] rows)
    {
        foreach (var row in rows)
        {
            await Task.Yield();
            yield return row;
        }
    }

    private static EdgeRow Leading(string from, string to) => new("orders_item", Iri(from), Edge(from, to));

    private static EdgeRow LeadingNowhere(string from) => new("orders_item", Iri(from), null);

    /// <summary>
    /// Two rows that are one entity contradict the declaration that its key names one row: which of them the entity leads through,
    /// nothing says. The pass keeps no edge for that entity, writes the rest, and says which entity it was.
    /// </summary>
    [Fact]
    public async Task An_entity_two_rows_are_gets_no_edge_and_the_rest_of_the_pass_is_written()
    {
        var ct = TestContext.Current.CancellationToken;
        var formbase = new FakeFormbase();
        var store = new FormbaseEdgeStore("g-plant", formbase.Client);

        var write = await store.ReplaceAsync(Of(Edge("WO-2", "I-3"), Edge("WO-1", "I-1"), Edge("WO-9", "I-9"), Edge("WO-1", "I-2")), ct);

        Assert.Equal((2, 0, 0, 1), (write.Written, write.Unchanged, write.Retired, write.Contradictory));
        Assert.Equal([new EdgeContradiction("orders_item", Iri("WO-1"))], write.Contradictions);
        Assert.Equal([Edge("WO-2", "I-3"), Edge("WO-9", "I-9")], await store.ReadAsync(ct).ToListAsync(ct));
        Assert.NotNull(await store.AsOfAsync(ct));
    }

    /// <summary>An edge the store held for an entity that two rows now are is no longer what the sources say: it is retired, not left standing.</summary>
    [Fact]
    public async Task An_edge_held_for_an_entity_two_rows_now_are_is_retired()
    {
        var ct = TestContext.Current.CancellationToken;
        var formbase = new FakeFormbase();
        var store = new FormbaseEdgeStore("g-plant", formbase.Client);
        await store.ReplaceAsync(Of(Edge("WO-1", "I-1"), Edge("WO-2", "I-3")), ct);

        var write = await store.ReplaceAsync(Of(Edge("WO-1", "I-1"), Edge("WO-1", "I-1"), Edge("WO-2", "I-3")), ct);
        var again = await store.ReplaceAsync(Of(Edge("WO-1", "I-1"), Edge("WO-1", "I-1"), Edge("WO-2", "I-3")), ct);

        Assert.Equal((0, 1, 1, 1), (write.Written, write.Unchanged, write.Retired, write.Contradictory));
        Assert.Equal([Edge("WO-2", "I-3")], await store.ReadAsync(ct).ToListAsync(ct));
        // Nothing is filed and retired over again each pass: the store already holds no edge for it.
        Assert.Equal((0, 1, 0, 1), (again.Written, again.Unchanged, again.Retired, again.Contradictory));
    }

    /// <summary>Two rows are one entity whether or not each leads anywhere: a row with the relation's field empty counts.</summary>
    [Fact]
    public async Task A_row_that_leads_nowhere_and_one_that_leads_somewhere_under_one_key_contradict_too()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new FormbaseEdgeStore("g-plant", new FakeFormbase().Client);

        var write = await store.MergeAsync(Rows(Leading("WO-1", "I-1"), LeadingNowhere("WO-1"), Leading("WO-2", "I-3")), Whole, None, None, ct);

        Assert.Equal((1, 1, 3), (write.Written, write.Contradictory, write.RowsRead));
        Assert.Equal([Edge("WO-2", "I-3")], await store.ReadAsync(ct).ToListAsync(ct));
    }

    /// <summary>The entities are named up to a bound; all of them are counted.</summary>
    [Fact]
    public async Task The_entities_two_rows_are_are_counted_whole_and_named_up_to_a_bound()
    {
        var many = Enumerable.Range(0, FormbaseEdgeStore.ContradictionsCited + 5).SelectMany(i => new[] { Edge($"WO-{i:000}", "I-1"), Edge($"WO-{i:000}", "I-2") }).ToArray();

        var write = await new FormbaseEdgeStore("g-plant", new FakeFormbase().Client).ReplaceAsync(Of(many), TestContext.Current.CancellationToken);

        Assert.Equal(FormbaseEdgeStore.ContradictionsCited + 5, write.Contradictory);
        Assert.Equal(FormbaseEdgeStore.ContradictionsCited, write.Contradictions.Count);
        Assert.Equal(Iri("WO-000"), write.Contradictions[0].From);
    }

    /// <summary>
    /// A comparison finds the same entities and says so instead of failing. What a pass would make the store hold has no edge for
    /// them, so a store a pass just wrote agrees — and one that still holds an edge for such an entity holds one no longer given.
    /// </summary>
    [Fact]
    public async Task A_comparison_reports_an_entity_two_rows_are_and_agrees_with_what_a_pass_wrote()
    {
        var ct = TestContext.Current.CancellationToken;
        var formbase = new FakeFormbase();
        var store = new FormbaseEdgeStore("g-plant", formbase.Client);
        await store.ReplaceAsync(Of(Edge("WO-1", "I-1"), Edge("WO-2", "I-3")), ct);

        var before = await store.CompareAsync(Rows(Leading("WO-1", "I-1"), LeadingNowhere("WO-1"), Leading("WO-2", "I-3")), ct);
        await store.MergeAsync(Rows(Leading("WO-1", "I-1"), LeadingNowhere("WO-1"), Leading("WO-2", "I-3")), Whole, None, None, ct);
        var after = await store.CompareAsync(Rows(Leading("WO-1", "I-1"), LeadingNowhere("WO-1"), Leading("WO-2", "I-3")), ct);

        Assert.Equal((1, 0, 0, 1, 1), (before.Matching, before.Missing, before.Differing, before.Extra, before.Contradictory));
        Assert.False(before.Agrees);
        Assert.Equal((1, 0, 0, 0, 1), (after.Matching, after.Missing, after.Differing, after.Extra, after.Contradictory));
        Assert.True(after.Agrees);
        Assert.Equal([new EdgeContradiction("orders_item", Iri("WO-1"))], after.Contradictions);
    }

    [Fact]
    public async Task The_namespace_is_sent_on_every_request()
    {
        var formbase = new FakeFormbase();

        await new FormbaseEdgeStore("g-plant", formbase.Client, "g-plant").ReplaceAsync(Of(Edge("WO-1", "I-1")), TestContext.Current.CancellationToken);

        Assert.All(formbase.Requests, r => Assert.Equal("g-plant", r));
    }

    private static async IAsyncEnumerable<MaterializedEdge> Of(params MaterializedEdge[] edges)
    {
        foreach (var edge in edges)
        {
            await Task.Yield();
            yield return edge;
        }
    }

    [Fact]
    public async Task A_pass_files_when_it_began_reading_once_its_edges_are_in()
    {
        var formbase = new FakeFormbase();
        var started = new DateTimeOffset(2026, 10, 25, 3, 0, 0, TimeSpan.Zero);
        var store = new FormbaseEdgeStore("g-plant", formbase.Client, time: new FixedClock(started));
        Assert.Null(await store.AsOfAsync(TestContext.Current.CancellationToken));

        var write = await store.ReplaceAsync(Of(Edge("WO-1", "I-1")), TestContext.Current.CancellationToken);

        Assert.Equal(started, write.ReadFrom);
        Assert.Equal(started, await store.AsOfAsync(TestContext.Current.CancellationToken));
        var pass = Assert.Single(formbase.Passes.Stream);
        Assert.Equal("latest", pass.Key);
        Assert.Equal(["read_from"], pass.Body!.Select(p => p.Key));
        Assert.Equal("saem_edge_passes", (string?)formbase.Passes.Declaration!["tableName"]);
    }

    /// <summary>An edge read from a copy is as of when the copy had caught up, not of when the pass read it: the oldest such time is the pass's.</summary>
    [Fact]
    public async Task A_pass_over_a_copy_is_as_of_the_time_the_copy_is_current_to()
    {
        var formbase = new FakeFormbase();
        var started = new DateTimeOffset(2026, 12, 17, 3, 0, 0, TimeSpan.Zero);
        var store = new FormbaseEdgeStore("g-plant", formbase.Client, time: new FixedClock(started));
        var edges = new[] { Edge("WO-1", "I-1"), Edge("WO-2", "I-1"), Edge("WO-3", "I-1") };
        DateTimeOffset?[] asOf = [null, started.AddMinutes(-9), started.AddMinutes(-2)];

        var write = await store.MergeAsync(
            Rows(edges.Zip(asOf, (edge, at) => new EdgeRow(edge.Relation, edge.From, edge) { AsOf = at })),
            new HashSet<string>(), new Dictionary<string, string>(), new Dictionary<string, string>(), TestContext.Current.CancellationToken);

        Assert.Equal(started.AddMinutes(-9), write.ReadFrom);
        Assert.Equal(started.AddMinutes(-9), await store.AsOfAsync(TestContext.Current.CancellationToken));

        static async IAsyncEnumerable<EdgeRow> Rows(IEnumerable<EdgeRow> rows)
        {
            foreach (var row in rows)
            {
                await Task.Yield();
                yield return row;
            }
        }
    }

    [Fact]
    public async Task A_pass_that_fails_leaves_the_time_of_the_last_one_that_did_not()
    {
        var formbase = new FakeFormbase();
        var first = new DateTimeOffset(2026, 10, 25, 3, 0, 0, TimeSpan.Zero);
        await new FormbaseEdgeStore("g-plant", formbase.Client, time: new FixedClock(first)).ReplaceAsync(Of(Edge("WO-1", "I-1")), TestContext.Current.CancellationToken);

        var failing = new FormbaseEdgeStore("g-plant", formbase.Client, time: new FixedClock(first.AddHours(1)));
        await Assert.ThrowsAsync<IOException>(() => failing.ReplaceAsync(Unreadable(Edge("WO-1", "I-1")), TestContext.Current.CancellationToken));

        Assert.Equal(first, await failing.AsOfAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>A source that fails after the edges it gave.</summary>
    private static async IAsyncEnumerable<MaterializedEdge> Unreadable(params MaterializedEdge[] edges)
    {
        foreach (var edge in edges)
        {
            await Task.Yield();
            yield return edge;
        }

        throw new IOException("the source went away");
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
