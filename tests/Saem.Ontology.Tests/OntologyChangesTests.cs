using Saem.Contracts;
using Xunit;

namespace Saem.Ontology.Tests;

/// <summary>
/// The difference between two sets of declarations, sorted mechanically into changes that only add
/// vocabulary and changes that can break what an agent or a store built on the earlier set.
/// </summary>
public sealed class OntologyChangesTests
{
    private static readonly Ontology Before = Ontology.Create(
    [
        OntologyTests.WorkOrder,
        OntologyTests.Item,
        OntologyTests.Supplier,
        OntologyTests.OrdersItem with { Inverse = "ordered_by" },
        OntologyTests.SuppliedBy,
    ]);

    private static IReadOnlyList<string> Changes(params Declaration[] after) =>
        [.. OntologyChanges.Between(Before, Ontology.Create(after)).Select(c => $"{c.Kind} {c.Declaration}: {c.Change}")];

    /// <summary>Which rows a pass reads is no vocabulary — declaring, moving or dropping the change column only adds.</summary>
    [Fact]
    public void Declaring_or_dropping_the_column_rows_change_by_does_not_break()
    {
        var hinted = OntologyTests.WorkOrder with { ChangedAt = "updated_at" };
        var rest = new Declaration[] { OntologyTests.Item, OntologyTests.Supplier, OntologyTests.OrdersItem with { Inverse = "ordered_by" }, OntologyTests.SuppliedBy };

        Assert.Equal(["Additive entityType WorkOrder: tells its changed rows by updated_at"], Changes([hinted, .. rest]));
        Assert.Equal(["Additive entityType WorkOrder: is read whole by every pass"],
            [.. OntologyChanges.Between(Ontology.Create([hinted, .. rest]), Before).Select(c => $"{c.Kind} {c.Declaration}: {c.Change}")]);
    }

    /// <summary>One more field people call a thing by takes no start away; one fewer can leave a name that found it finding nothing.</summary>
    [Fact]
    public void Calling_a_type_by_a_field_adds_and_no_longer_calling_it_so_breaks()
    {
        var called = OntologyTests.Item with { Called = ["name"] };
        var rest = new Declaration[] { OntologyTests.WorkOrder, OntologyTests.Supplier, OntologyTests.OrdersItem with { Inverse = "ordered_by" }, OntologyTests.SuppliedBy };

        Assert.Equal(["Additive entityType Item: is called by name"], Changes([called, .. rest]));
        Assert.Equal(["Breaking entityType Item: is no longer called by any field"],
            [.. OntologyChanges.Between(Ontology.Create([called, .. rest]), Before).Select(c => $"{c.Kind} {c.Declaration}: {c.Change}")]);
    }

    /// <summary>What a type is called by is looked for in text it has: a field it does not declare, one said twice, none, or a number is refused.</summary>
    [Theory]
    [InlineData("nickname", "not one of its fields")]
    [InlineData("name,name", "one field twice")]
    [InlineData("", "called by no field")]
    [InlineData("weight", "holds a number or a date")]
    public void A_type_is_called_by_its_own_text_fields(string called, string problem)
    {
        var type = new EntityTypeDeclaration("Thing", "mes", "things", "no", new Dictionary<string, string> { ["name"] = "name", ["weight"] = "weight" })
        {
            Kinds = new Dictionary<string, FieldKind> { ["weight"] = FieldKind.Number },
            Called = called.Split(',', StringSplitOptions.RemoveEmptyEntries),
        };

        Assert.Contains(problem, Assert.Throws<OntologyDeclarationException>(() => Ontology.Create([type])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_same_declarations_in_another_order_are_no_change()
    {
        Assert.Empty(Changes(OntologyTests.SuppliedBy, OntologyTests.OrdersItem with { Inverse = "ordered_by" }, OntologyTests.Supplier, OntologyTests.Item, OntologyTests.WorkOrder));
    }

    [Fact]
    public void New_types_relations_fields_inverses_and_kinds_only_add()
    {
        var workOrder = OntologyTests.WorkOrder with
        {
            Fields = new Dictionary<string, string>(OntologyTests.WorkOrder.Fields) { ["due"] = "due_date" },
            Kinds = new Dictionary<string, FieldKind> { ["quantity"] = FieldKind.Number },
        };

        Assert.Equal(
            [
                "Additive entityType Plant: added",
                "Additive entityType WorkOrder: field due added",
                "Additive entityType WorkOrder: field quantity declares its kind, Number",
                "Additive relation supplied_by: may be walked backwards as supplies",
            ],
            Changes(
                workOrder,
                OntologyTests.Item,
                OntologyTests.Supplier,
                new EntityTypeDeclaration("Plant", "erp", "plants", "plant_no", new Dictionary<string, string>()),
                OntologyTests.OrdersItem with { Inverse = "ordered_by" },
                OntologyTests.SuppliedBy with { Inverse = "supplies" }));
    }

    [Fact]
    public void Removing_moving_or_rekeying_vocabulary_breaks_and_comes_first()
    {
        var item = new EntityTypeDeclaration("Item", "erp", "items_v2", "sku", new Dictionary<string, string> { ["name"] = "item_title" })
        {
            KeyKind = KeyKind.Number,
            Record = ["doc_id"],
        };

        Assert.Equal(
            [
                "Breaking entityType Item: stands on erp.items_v2 instead of erp.items",
                "Breaking entityType Item: is keyed by sku instead of item_code",
                "Breaking entityType Item: compares its keys as numbers instead of text",
                "Breaking entityType Item: cites its records by doc_id instead of its key",
                "Breaking entityType Item: field name reads column item_title instead of item_name",
                "Breaking entityType Item: field supplier removed",
                "Breaking entityType Supplier: removed",
                "Breaking relation orders_item: may no longer be walked backwards as ordered_by",
                "Breaking relation supplied_by: removed",
                "Additive entityType Vendor: added",
            ],
            Changes(
                OntologyTests.WorkOrder,
                item,
                new EntityTypeDeclaration("Vendor", "erp", "suppliers", "supplier_id", new Dictionary<string, string> { ["name"] = "supplier_name" }),
                OntologyTests.OrdersItem));
    }

    [Fact]
    public void An_identity_changed_in_any_way_and_a_grouping_losing_or_regrouping_a_member_break()
    {
        var identity = new IdentityDeclaration("same", "WorkOrder", "WorkOrder", IdentityDecision.Automatic) { Match = [new FieldPair("item", "item")] };
        var grouping = new GroupingDeclaration("Batch", [new GroupMembership("WorkOrder", "item")]);
        var before = Ontology.Create([.. Before.EntityTypes.Values, .. Before.Relations.Values, identity, grouping]);
        var after = Ontology.Create(
        [
            .. Before.EntityTypes.Values,
            .. Before.Relations.Values,
            identity with { Decision = IdentityDecision.Confirmed },
            new GroupingDeclaration("Batch", [new GroupMembership("WorkOrder", "quantity"), new GroupMembership("Item", "name")]),
        ]);

        Assert.Equal(
            [
                new OntologyChange(ChangeKind.Breaking, "identity same", "tells what is one thing otherwise"),
                new OntologyChange(ChangeKind.Breaking, "grouping Batch", "groups WorkOrder by quantity instead of item"),
                new OntologyChange(ChangeKind.Additive, "grouping Batch", "has Item as a member, by name"),
            ],
            OntologyChanges.Between(before, after));
    }

    [Fact]
    public void A_linkage_rule_added_only_adds_but_one_changed_or_removed_breaks()
    {
        var rule = new LinkageDeclaration("names", [new LinkageComparison("name", "name", LinkageMethod.JaroWinkler, [0.9])]);
        var other = new LinkageDeclaration("codes", [new LinkageComparison("item", "item")]);
        var before = Ontology.Create([.. Before.EntityTypes.Values, .. Before.Relations.Values, rule, other]);

        // The same thresholds written as another list are the same rule.
        Assert.Empty(OntologyChanges.Between(before, Ontology.Create(
            [.. Before.EntityTypes.Values, .. Before.Relations.Values, rule with { Compare = [new LinkageComparison("name", "name", LinkageMethod.JaroWinkler, [0.9])] }, other])));

        Assert.Equal(
            [
                new OntologyChange(ChangeKind.Breaking, "linkage codes", "removed"),
                new OntologyChange(ChangeKind.Breaking, "linkage names", "scores what is one thing otherwise"),
                new OntologyChange(ChangeKind.Additive, "linkage titles", "added"),
            ],
            OntologyChanges.Between(before, Ontology.Create(
            [
                .. Before.EntityTypes.Values,
                .. Before.Relations.Values,
                rule with { NonMatchThreshold = -3 },
                new LinkageDeclaration("titles", [new LinkageComparison("name", "name", LinkageMethod.TokenJaccard, [0.5])]),
            ])));
    }
}
