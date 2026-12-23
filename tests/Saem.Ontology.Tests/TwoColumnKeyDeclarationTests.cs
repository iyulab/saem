using Saem.Contracts;
using Xunit;

namespace Saem.Ontology.Tests;

/// <summary>A type several columns together name, and the relations that lead to it by a field for each.</summary>
public class TwoColumnKeyDeclarationTests
{
    private static readonly Dictionary<string, string> Fields = new() { ["line"] = "line_id", ["op"] = "op_no", ["name"] = "name" };

    private static EntityTypeDeclaration Step(KeyParts key, KeyKinds? kinds = null) => new("Step", "shop", "steps", key, Fields) { KeyKind = kinds };

    private static RelationDeclaration OfStep(KeyParts via) => new("of_step", "Result", via, "Step");

    private static readonly EntityTypeDeclaration Result = new("Result", "shop", "results", "id", Fields);

    private static readonly KeyParts Both = new(["line_id", "op_no"]);

    private static readonly KeyParts Via = new(["line", "op"]);

    private static async Task<Ontology> FromFileAsync(string json)
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, json, TestContext.Current.CancellationToken);
            return await new FileOntologyCatalog(file).GetAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task A_key_and_the_fields_that_lead_to_it_are_declared_as_arrays()
    {
        var ontology = await FromFileAsync("""
            [
              { "kind": "entityType", "name": "Step", "system": "shop", "table": "steps", "key": ["line_id", "op_no"], "keyKind": ["number", "text"], "fields": { "name": "name" } },
              { "kind": "entityType", "name": "Result", "system": "shop", "table": "results", "key": "id", "keyKind": "number", "fields": { "line": "line_id", "op": "op_no" } },
              { "kind": "relation", "name": "of_step", "from": "Result", "via": ["line", "op"], "to": "Step" }
            ]
            """);

        var step = ontology.EntityTypes["Step"];
        Assert.Equal(Both, step.Key);
        Assert.Equal(Via, ontology.Relations["of_step"].Via);

        // Each part is spelled by its own kind; one kind is every part's.
        Assert.Equal(new KeyParts(["7", "010"]), step.Normalize(new KeyParts(["007", "010"])));
        Assert.Equal(new KeyParts(["7", "10"]), Step(Both, KeyKind.Number).Normalize(new KeyParts(["007", "010"])));
        Assert.Equal("7", ontology.EntityTypes["Result"].Normalize("007"));
    }

    [Fact]
    public void What_does_not_fit_the_key_is_refused()
    {
        static IReadOnlyList<string> Problems(params Declaration[] declarations) => Assert.Throws<OntologyDeclarationException>(() => Ontology.Create(declarations)).Problems;

        Assert.Contains("'of_step' follows the field 'line', and 'Step' is keyed by the columns 'line_id', 'op_no'", Assert.Single(Problems(Step(Both), Result, OfStep("line"))), StringComparison.Ordinal);
        Assert.Contains("'of_step' follows the fields 'line', 'op', and 'Step' is keyed by the column 'line_id'", Assert.Single(Problems(Step("line_id"), Result, OfStep(Via))), StringComparison.Ordinal);
        Assert.Contains("through 'operation', which is not one of its fields", Assert.Single(Problems(Step(Both), Result, OfStep(new KeyParts(["line", "operation"])))), StringComparison.Ordinal);
        Assert.Contains("keyed by one column twice", Assert.Single(Problems(Step(new KeyParts(["line_id", "line_id"])))), StringComparison.Ordinal);
        Assert.Contains("key empty", Assert.Single(Problems(Step(new KeyParts(["line_id", " "])))), StringComparison.Ordinal);
        Assert.Contains("gives 2 kinds for a key of 1", Assert.Single(Problems(Step("line_id", new KeyKinds(KeyKind.Number, KeyKind.Text)))), StringComparison.Ordinal);
    }

    [Fact]
    public void A_start_gives_as_many_values_as_the_key_has_columns()
    {
        var ontology = Ontology.Create([Step(Both), Result, OfStep(Via)]);
        string Refused(string type, KeyParts key) => Assert.Single(Assert.Throws<UnknownTermException>(() => ontology.Plan(new LookupCall(new LookupStart(type, key), [], ["name"]))).Problems);

        Assert.Equal("Step", ontology.Plan(new LookupCall(new LookupStart("Step", new KeyParts(["7", "10"])), [], ["name"])).End.Name);
        Assert.Equal("The start gives one value as the key, and a 'Step' is named by 2 together: give them as an array, in the order line_id, op_no.", Refused("Step", "7"));
        Assert.Equal("The start gives 2 values as the key, and a 'Result' is named by one: give it as a string.", Refused("Result", new KeyParts(["7", "10"])));
    }

    /// <summary>Another column, or the same two in another order, names other entities by the same values.</summary>
    [Fact]
    public void A_change_of_the_columns_or_of_their_order_breaks_what_leans_on_the_key()
    {
        static string[] Changes(Declaration[] was, Declaration[] now) => [.. OntologyChanges.Between(Ontology.Create(was), Ontology.Create(now)).Select(c => $"{c.Kind}: {c.Change}")];
        Declaration[] before = [Step("line_id"), Result, OfStep("line")];
        Declaration[] both = [Step(Both), Result, OfStep(Via)];

        Assert.Equal(["Breaking: leads from Result.line+op to Step instead of from Result.line to Step", "Breaking: is keyed by line_id+op_no instead of line_id"], Changes(before, both).OrderDescending(StringComparer.Ordinal));
        Assert.Equal(["Breaking: is keyed by op_no+line_id instead of line_id+op_no"], Changes(both, [Step(new KeyParts(["op_no", "line_id"])), Result, OfStep(Via)]));
        Assert.Equal(["Breaking: compares its keys as numbers and text instead of text"], Changes(both, [Step(Both, new KeyKinds(KeyKind.Number, KeyKind.Text)), Result, OfStep(Via)]));
        Assert.Empty(Changes(both, [Step(Both, KeyKind.Text), Result, OfStep(Via)]));
    }
}
