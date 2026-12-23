using Saem.Contracts;
using Saem.Ontology;
using Saem.Query;
using Xunit;

namespace Saem.Tests.Shared;

/// <summary>
/// The questions asked of a source whose steps no single column names — an order line's id and an operation's number do, together:
/// a step by its key, the step a result names, and the results that name a step. The same for every source that can hold the two
/// tables of <see cref="Steps"/> and <see cref="Results"/>.
/// </summary>
internal static class TwoColumnKeyQuestions
{
    /// <summary>The steps: each line has an operation 10, so neither column alone names one.</summary>
    public static readonly (int Line, int Op, string Name)[] Steps = [(7, 10, "cut"), (7, 20, "weld"), (8, 10, "cut")];

    /// <summary>The results: the third says its line and not its operation, so it names no step.</summary>
    public static readonly (string Id, int Line, int? Op, int Good)[] Results = [("R-1", 7, 10, 5), ("R-2", 7, 10, 3), ("R-3", 7, null, 1), ("R-4", 8, 10, 2)];

    public static Ontology.Ontology Ontology(string steps, string results, KeyKinds? kinds = null) => Saem.Ontology.Ontology.Create(
    [
        new EntityTypeDeclaration("Step", "shop", steps, new KeyParts(["line_id", "op_no"]), new Dictionary<string, string> { ["name"] = "name" }) { KeyKind = kinds },
        new EntityTypeDeclaration("Result", "shop", results, "id", new Dictionary<string, string> { ["line"] = "line_id", ["op"] = "op_no", ["good"] = "good" }),
        new RelationDeclaration("of_step", "Result", new KeyParts(["line", "op"]), "Step", Inverse: "has_result"),
    ]);

    /// <summary>Asks each of the questions of the source <paramref name="open"/> opens.</summary>
    public static async Task AskAsync(Ontology.Ontology ontology, SourceOpener open, CancellationToken ct)
    {
        var walker = new LookupWalker(new Fixed(ontology));
        var sessions = new PersonSessions(new Dictionary<string, SourceOpener> { ["shop"] = open });
        Task<LookupAnswer> Ask(LookupStart start, string[] path, params string[] read) => walker.RunAsync(new LookupCall(start, path, read), sessions, ct);

        KeyParts cutting = new(["7", "10"]);
        var asked = Assert.Single(Assert.IsType<Answered>(await Ask(new LookupStart("Step", cutting), [], "name")).Claims);
        Assert.Equal(("cut", new EntityKey("Step", cutting), "7/10"), (asked.Value.GetString(), asked.Entity, asked.Sources[0].Record));

        var pointed = Assert.Single(Assert.IsType<Answered>(await Ask(new LookupStart("Result", "R-1"), ["of_step"], "name")).Claims);
        Assert.Equal(("cut", new EntityKey("Step", cutting)), (pointed.Value.GetString(), pointed.Entity));
        Assert.Equal(new EntityKey("Step", cutting), Assert.Single(Assert.Single(pointed.Paths)).To);

        var named = Assert.IsType<Answered>(await Ask(new LookupStart("Step", cutting), ["has_result"], "good"));
        Assert.Equal([("R-1", "5"), ("R-2", "3")], named.Claims.Select(c => (c.Entity.Key.Text, c.Value.ToString())));

        var unnamed = Assert.IsType<Refused>(await Ask(new LookupStart("Result", "R-3"), ["of_step"], "name"));
        Assert.Equal(RefusalReason.NothingToFollow, unnamed.Refusal.Reason);
        Assert.Equal("op", Assert.Single(unnamed.Stopped!).Field);

        // The order of the two is the key's: turned round, they name no step. Neither does one value that spells both.
        Assert.IsType<Refused>(await Ask(new LookupStart("Step", new KeyParts(["10", "7"])), [], "name"));
        await Assert.ThrowsAsync<UnknownTermException>(() => Ask(new LookupStart("Step", """["7","10"]"""), [], "name"));

        // Several steps are called the same: each is offered by both of its values.
        var offered = Assert.IsType<Candidates>(await Ask(new LookupStart("Step", where: new FieldMatch("name", "cut")), [], "name"));
        Assert.Equal([cutting, new KeyParts(["8", "10"])], offered.Entities.Select(e => e.Entity.Key));

        // A pass over the table reads each step once, in the key's order.
        await using var session = await open(ct);
        var scanned = new List<KeyParts>();
        await foreach (var row in session.ScanAsync(ontology.EntityTypes["Step"].Table, ontology.EntityTypes["Step"].Key, [], ct))
        {
            scanned.Add(row.Key);
        }

        Assert.Equal([cutting, new KeyParts(["7", "20"]), new KeyParts(["8", "10"])], scanned);
    }

    private sealed class Fixed(Ontology.Ontology ontology) : IOntologyCatalog
    {
        public ValueTask<Ontology.Ontology> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(ontology);
    }
}
