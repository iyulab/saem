using Saem.Contracts;
using Saem.Ontology;
using Xunit;

namespace Saem.Materialization.Tests;

/// <summary>
/// A group's store says whose it is: a pass, a comparison or a lookup set up with another group's store is refused before it
/// reads or changes what the store holds.
/// </summary>
public class GroupMarkTests
{
    private static readonly Ontology.Ontology Plant = Ontology.Ontology.Create(
    [
        new EntityTypeDeclaration("Item", "mes", "item", "id", new Dictionary<string, string> { ["name"] = "name" }),
        new IdentityDeclaration("same_item", "Item", "Item", IdentityDecision.Automatic) { Match = [new FieldPair("name", "name")] },
    ]);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MaterializedEdge Edge(string order, string item) =>
        new($"https://example.org/WorkOrder/{order}", "orders_item", $"https://example.org/Item/{item}", new SourceRecord("mes", "work_order", order));

    private static async IAsyncEnumerable<T> Of<T>(params T[] given)
    {
        foreach (var one in given)
        {
            await Task.Yield();
            yield return one;
        }
    }

    private static PersonJudgment Judgment() =>
        new("same_item", "https://example.org/Item/1", "https://example.org/Item/2", true, "p-1", DateTimeOffset.UnixEpoch);

    /// <summary>Takes the mark away, as a store written before stores were marked has none.</summary>
    private static void Unmark(FakeFormbase formbase)
    {
        var mark = formbase.Type(GroupMark.FormType);
        mark.Declaration = null;
        mark.Stream.Clear();
        mark.Project();
    }

    [Fact]
    public async Task A_pass_of_another_group_is_refused_and_the_edges_stand()
    {
        var formbase = new FakeFormbase();
        await new FormbaseEdgeStore("g-plant", formbase.Client).ReplaceAsync(Of(Edge("WO-1", "I-1")), Ct);

        var refused = await Assert.ThrowsAsync<EdgeStoreException>(() => new FormbaseEdgeStore("g-office", formbase.Client).ReplaceAsync(Of(Edge("WO-9", "I-9")), Ct));

        Assert.Contains("'g-plant'", refused.Message, StringComparison.Ordinal);
        Assert.Contains("'g-office'", refused.Message, StringComparison.Ordinal);
        Assert.Equal([Edge("WO-1", "I-1")], await new FormbaseEdgeStore("g-plant", formbase.Client).ReadAsync(Ct).ToListAsync(Ct));
        Assert.Equal(1, (await new FormbaseEdgeStore("g-plant", formbase.Client).ReplaceAsync(Of(Edge("WO-1", "I-1")), Ct)).Unchanged);
    }

    /// <summary>The first marked pass over a store that already holds something cannot tell whose it is: taking it would retire another group's edges.</summary>
    [Fact]
    public async Task A_store_that_holds_edges_and_names_no_group_is_not_taken_by_a_pass()
    {
        var formbase = new FakeFormbase();
        await new FormbaseEdgeStore("g-plant", formbase.Client).ReplaceAsync(Of(Edge("WO-1", "I-1")), Ct);
        Unmark(formbase);

        var refused = await Assert.ThrowsAsync<EdgeStoreException>(() => new FormbaseEdgeStore("g-office", formbase.Client).ReplaceAsync(Of(Edge("WO-9", "I-9")), Ct));

        Assert.Contains("saem-materialize claim", refused.Message, StringComparison.Ordinal);
        Assert.Equal("https://example.org/Item/I-1", (string?)Assert.Single(formbase.Edges.Rows).Body!["to_iri"]);
        Assert.Empty(formbase.Type(GroupMark.FormType).Rows);
    }

    /// <summary>A person's judgments are the one thing in a store no pass can rebuild, so they alone make it somebody's.</summary>
    [Fact]
    public async Task A_store_that_holds_only_a_judgment_and_names_no_group_is_not_taken_by_a_pass()
    {
        var formbase = new FakeFormbase();
        await new FormbaseIdentityStore("g-plant", formbase.Client).JudgeAsync(Plant, Judgment(), Ct);
        Unmark(formbase);

        await Assert.ThrowsAsync<EdgeStoreException>(() => new FormbaseEdgeStore("g-office", formbase.Client).ReplaceAsync(Of(Edge("WO-9", "I-9")), Ct));
    }

    [Fact]
    public async Task Every_write_and_read_of_another_groups_identities_is_refused()
    {
        var formbase = new FakeFormbase();
        await new FormbaseIdentityStore("g-plant", formbase.Client).JudgeAsync(Plant, Judgment(), Ct);
        var office = new FormbaseIdentityStore("g-office", formbase.Client);

        await Assert.ThrowsAsync<IdentityStoreException>(() => office.ReplaceAsync(Plant, Of<IdentityCluster>(), Ct));
        await Assert.ThrowsAsync<IdentityStoreException>(() => office.JudgeAsync(Plant, Judgment(), Ct));
        await Assert.ThrowsAsync<IdentityStoreException>(() => office.CompareAsync(Plant, Of<IdentityCluster>(), Ct));
        await Assert.ThrowsAsync<IdentityStoreException>(() => office.CandidatesAsync(Plant, Ct));
        await Assert.ThrowsAsync<IdentityStoreException>(() => office.FitsAsync(Ct));
        await Assert.ThrowsAsync<IdentityStoreException>(() => office.ReadAsync(Ct));
        await Assert.ThrowsAsync<IdentityStoreException>(() => office.SameAsAsync("same_item", "https://example.org/Item/1", Ct));
        Assert.Single(formbase.Type("identity_grounds").Rows);
    }

    [Fact]
    public async Task Every_read_of_another_groups_edges_is_refused()
    {
        var formbase = new FakeFormbase();
        await new FormbaseEdgeStore("g-plant", formbase.Client).ReplaceAsync(Of(Edge("WO-1", "I-1")), Ct);
        var office = new FormbaseEdgeStore("g-office", formbase.Client);

        await Assert.ThrowsAsync<EdgeStoreException>(() => office.CompareAsync(Of(Edge("WO-1", "I-1")), Ct));
        await Assert.ThrowsAsync<EdgeStoreException>(() => office.LeadingToAsync("orders_item", "https://example.org/Item/I-1", 10, Ct));
        await Assert.ThrowsAsync<EdgeStoreException>(() => office.AsOfAsync(Ct));
        await Assert.ThrowsAsync<EdgeStoreException>(() => office.WatermarksAsync(Ct));
        await Assert.ThrowsAsync<EdgeStoreException>(() => office.DeclarationsAsync(Ct));
        await Assert.ThrowsAsync<EdgeStoreException>(async () => await office.ReadAsync(Ct).ToListAsync(Ct));
    }

    /// <summary>A store written before stores were marked keeps answering: what a lookup reads there is read again as the person.</summary>
    [Fact]
    public async Task A_store_that_names_no_group_is_still_read_and_is_asked_again_once_marked()
    {
        var formbase = new FakeFormbase();
        await new FormbaseEdgeStore("g-plant", formbase.Client).ReplaceAsync(Of(Edge("WO-1", "I-1")), Ct);
        Unmark(formbase);
        var office = new FormbaseEdgeStore("g-office", formbase.Client);

        Assert.Single((await office.LeadingToAsync("orders_item", "https://example.org/Item/I-1", 10, Ct)).Edges);
        await new GroupMark("g-plant", formbase.Client).ClaimAsync(null, Ct);

        await Assert.ThrowsAsync<EdgeStoreException>(() => office.LeadingToAsync("orders_item", "https://example.org/Item/I-1", 10, Ct));
    }

    [Fact]
    public async Task A_claimed_store_takes_its_groups_passes_and_keeps_what_it_held()
    {
        var formbase = new FakeFormbase();
        await new FormbaseEdgeStore("g-plant", formbase.Client).ReplaceAsync(Of(Edge("WO-1", "I-1")), Ct);
        Unmark(formbase);

        Assert.Null(await new GroupMark("g-plant", formbase.Client).ClaimAsync(null, Ct));

        Assert.Equal(1, (await new FormbaseEdgeStore("g-plant", formbase.Client).ReplaceAsync(Of(Edge("WO-1", "I-1")), Ct)).Unchanged);
    }

    /// <summary>A group renamed at the issuer keeps its store, judgments included — by naming the group it was, never by silence.</summary>
    [Fact]
    public async Task A_store_of_another_group_is_claimed_only_by_naming_that_group()
    {
        var formbase = new FakeFormbase();
        await new FormbaseEdgeStore("g-plant", formbase.Client).ReplaceAsync(Of(Edge("WO-1", "I-1")), Ct);
        var renamed = new GroupMark("g-factory", formbase.Client);

        await Assert.ThrowsAsync<GroupMarkException>(() => renamed.ClaimAsync(null, Ct));
        await Assert.ThrowsAsync<GroupMarkException>(() => renamed.ClaimAsync("g-office", Ct));
        Assert.Equal("g-plant", await renamed.ClaimAsync("g-plant", Ct));

        Assert.Single(await new FormbaseEdgeStore("g-factory", formbase.Client).ReadAsync(Ct).ToListAsync(Ct));
        await Assert.ThrowsAsync<EdgeStoreException>(() => new FormbaseEdgeStore("g-plant", formbase.Client).AsOfAsync(Ct));
    }

    /// <summary>The mark goes in before the first edge, so a first pass that fails leaves a store its own group can finish.</summary>
    [Fact]
    public async Task A_first_pass_that_fails_leaves_the_store_marked_as_its_groups()
    {
        var formbase = new FakeFormbase();
        var store = new FormbaseEdgeStore("g-plant", formbase.Client);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReplaceAsync(Failing(), Ct));

        Assert.Equal("g-plant", (string?)Assert.Single(formbase.Type(GroupMark.FormType).Rows).Body!["group_name"]);
        Assert.Equal(1, (await store.ReplaceAsync(Of(Edge("WO-1", "I-1")), Ct)).Written);
    }

    private static async IAsyncEnumerable<MaterializedEdge> Failing()
    {
        await Task.Yield();
        yield return Edge("WO-1", "I-1");
        throw new InvalidOperationException("the source went away");
    }
}
