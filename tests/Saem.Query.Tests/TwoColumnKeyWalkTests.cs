using System.Text.Json;
using Saem.Contracts;
using Saem.Ontology;
using Xunit;

namespace Saem.Query.Tests;

/// <summary>A walk through a group's partition to and from an entity two columns name: the partition holds the text of a key, the walk its parts.</summary>
public class TwoColumnKeyWalkTests
{
    private static readonly KeyParts Cutting = new(["7", "10"]);

    private static readonly Ontology.Ontology Shop = Ontology.Ontology.Create(
    [
        new EntityTypeDeclaration("Line", "shop", "lines", "id", new Dictionary<string, string> { ["item"] = "item" }),
        new EntityTypeDeclaration("Step", "shop", "steps", new KeyParts(["line_id", "op_no"]), new Dictionary<string, string> { ["line"] = "line_id", ["name"] = "name" }) { KeyKind = KeyKind.Number },
        new EntityTypeDeclaration("Result", "shop", "results", "id", new Dictionary<string, string> { ["line"] = "line_id", ["op"] = "op_no", ["good"] = "good" }),
        new RelationDeclaration("step_of", "Step", "line", "Line", Inverse: "has_step"),
        new RelationDeclaration("of_step", "Result", new KeyParts(["line", "op"]), "Step", Inverse: "has_result"),
    ]);

    private static Task<LookupAnswer> Run(Partition partition, LookupStart start, string[] path, string read) =>
        new LookupWalker(new Fixed(Shop)).RunAsync(new LookupCall(start, path, [read]), new PersonSessions(new Dictionary<string, SourceOpener> { ["shop"] = _ => ValueTask.FromResult<ISourceSession>(new Session()) }), partition, TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_step_backwards_through_a_partition_reaches_and_leaves_by_both_parts()
    {
        var partition = new Partition { [("step_of", "7")] = ["""["7","10"]"""], [("of_step", """["7","10"]""")] = ["R-1"] };

        var answered = Assert.IsType<Answered>(await Run(partition, new LookupStart("Line", "7"), ["has_step", "has_result"], "good"));

        var claim = Assert.Single(answered.Claims);
        Assert.Equal("5", claim.Value.ToString());
        Assert.Equal([new EntityKey("Line", "7"), new EntityKey("Step", Cutting)], Assert.Single(claim.Paths).Select(h => h.From));
        Assert.False(Assert.Single(answered.Partitions!).Blocked);
    }

    /// <summary>What the partition kept while the type was keyed otherwise names no entity of it now: nothing is read for it, and the partition says something is not visible.</summary>
    [Fact]
    public async Task A_key_kept_before_the_type_was_keyed_by_two_names_nothing()
    {
        var refused = Assert.IsType<Refused>(await Run(new Partition { [("step_of", "7")] = ["S-1"] }, new LookupStart("Line", "7"), ["has_step"], "name"));

        Assert.Equal(RefusalReason.NoVisibleResult, refused.Refusal.Reason);
        Assert.True(Assert.Single(refused.Partitions!).Blocked);
    }

    private sealed class Fixed(Ontology.Ontology ontology) : IOntologyCatalog
    {
        public ValueTask<Ontology.Ontology> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(ontology);
    }

    private sealed class Partition : Dictionary<(string Relation, string To), string[]>, IMaterializedRelations
    {
        public IReadOnlyList<string> Partitions => ["g-shop"];

        public ValueTask<PartitionEdges> LeadingToAsync(string partition, RelationDeclaration relation, string toKey, int limit, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new PartitionEdges(this.GetValueOrDefault((relation.Name, toKey)) ?? [], Incomplete: false));

        public ValueTask<PartitionEdges> SameAsAsync(string partition, IdentityDeclaration identity, string type, string key, int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<DateTimeOffset?> AsOfAsync(string partition, CancellationToken cancellationToken = default) => ValueTask.FromResult<DateTimeOffset?>(null);
    }

    private sealed class Session : ISourceSession
    {
        private static readonly Dictionary<string, (KeyParts Key, Dictionary<string, object?> Values)[]> Tables = new()
        {
            ["steps"] = [(Cutting, new() { ["line_id"] = 7, ["op_no"] = 10, ["name"] = "cut" })],
            ["results"] = [("R-1", new() { ["line_id"] = 7, ["op_no"] = 10, ["good"] = 5 })],
        };

        public ValueTask<IReadOnlyList<SourceRow>> ReadAsync(string table, KeyParts keyColumns, KeyParts key, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<SourceRow>>([.. Tables[table].Where(r => r.Key == key).Select(r => new SourceRow(r.Key, columns.ToDictionary(c => c, c => JsonSerializer.SerializeToElement(r.Values[c]))))]);

        public ValueTask<IReadOnlyList<SourceRow>> FindAsync(string table, KeyParts keyColumns, KeyParts compared, KeyParts value, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<SourceRow> ScanAsync(string table, KeyParts keyColumns, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
