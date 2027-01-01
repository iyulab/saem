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

    /// <summary>Where a copy's rows came from is in no answer.</summary>
    [Fact]
    public void Saying_what_a_type_is_a_copy_of_does_not_break()
    {
        var copied = OntologyTests.WorkOrder with { CopyOf = new SourceTable("plan", "Orders") };
        var rest = new Declaration[] { OntologyTests.Item, OntologyTests.Supplier, OntologyTests.OrdersItem with { Inverse = "ordered_by" }, OntologyTests.SuppliedBy };

        Assert.Equal(["Additive entityType WorkOrder: is a copy of plan.Orders"], Changes([copied, .. rest]));
        Assert.Equal(["Additive entityType WorkOrder: no longer says what it is a copy of"],
            [.. OntologyChanges.Between(Ontology.Create([copied, .. rest]), Before).Select(c => $"{c.Kind} {c.Declaration}: {c.Change}")]);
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

    private static readonly EntityTypeDeclaration Line = new("Line", "mes", "lines", "no", new Dictionary<string, string> { ["order"] = "order", ["quantity"] = "qty", ["unit"] = "unit", ["state"] = "state", ["note"] = "note" })
    {
        Kinds = new Dictionary<string, FieldKind> { ["quantity"] = FieldKind.Number, ["note"] = FieldKind.FreeText },
    };

    private static readonly EntityTypeDeclaration Order = new("Order", "mes", "orders", "no", new Dictionary<string, string> { ["unit"] = "unit" });

    private static readonly RelationDeclaration LineOf = new("line_of", "Line", "order", "Order", "lines");

    private static Dictionary<string, IReadOnlyDictionary<string, string>> Codes(string field, params (string Code, string Meaning)[] codes) =>
        new Dictionary<string, IReadOnlyDictionary<string, string>> { [field] = codes.ToDictionary(c => c.Code, c => c.Meaning) };

    private static Dictionary<string, UnitDeclaration> Units(string field, UnitDeclaration unit) => new() { [field] = unit };

    /// <summary>What an answer says beside a value — its code's meaning, its unit — and what a part is of: saying more adds, saying otherwise breaks.</summary>
    [Fact]
    public void Meanings_units_and_parts_add_when_declared_and_break_when_said_otherwise()
    {
        static IReadOnlyList<string> Said(Declaration[] before, Declaration[] after) =>
            [.. OntologyChanges.Between(Ontology.Create(before), Ontology.Create(after)).Select(c => $"{c.Kind} {c.Declaration}: {c.Change}")];
        Declaration[] bare = [Line, Order, LineOf];
        Declaration[] told =
        [
            Line with { Codes = Codes("state", ("D", "doing"), ("F", "finished")), Units = Units("quantity", new() { Field = "unit" }) },
            Order,
            LineOf with { Part = true, Order = "quantity" },
        ];

        Assert.Equal(
            [
                "Additive entityType Line: field state says what D means: doing",
                "Additive entityType Line: field state says what F means: finished",
                "Additive entityType Line: field quantity is counted in what unit says",
                "Additive relation line_of: makes a Line a part of its Order",
                "Additive relation line_of: puts the parts in the order of quantity",
            ],
            Said(bare, told));
        Assert.Equal(
            [
                "Breaking entityType Line: field state says D means started instead of doing",
                "Breaking entityType Line: field state no longer says what F means",
                "Breaking entityType Line: field quantity is counted in what unit says through line_of instead of what unit says",
                "Breaking relation line_of: no longer puts the parts in order",
            ],
            Said(told, [Line with { Codes = Codes("state", ("D", "started")), Units = Units("quantity", new() { Through = "line_of", Field = "unit" }) }, Order, LineOf with { Part = true }]));
        Assert.All(Said(told, bare), change => Assert.StartsWith("Breaking", change, StringComparison.Ordinal));
    }

    /// <summary>What people call a thing is said beside the vocabulary: no call and no answer turns on it, so saying it, saying it otherwise and taking it back all add.</summary>
    [Fact]
    public void Labels_and_descriptions_never_break()
    {
        static IReadOnlyList<string> Said(Declaration[] before, Declaration[] after) =>
            [.. OntologyChanges.Between(Ontology.Create(before), Ontology.Create(after)).Select(c => $"{c.Kind} {c.Declaration}: {c.Change}")];
        Declaration[] bare = [Line, Order, LineOf];
        Declaration[] told =
        [
            Line with { Label = "Order line", Description = "One item on an order", FieldLabels = Words("quantity", "Ordered"), FieldDescriptions = Words("quantity", "Not what was received") },
            Order,
            LineOf with { Label = "of the order", Description = "The order a line is on" },
        ];

        Assert.Equal(
            [
                "Additive entityType Line: is labelled Order line",
                "Additive entityType Line: is described as: One item on an order",
                "Additive entityType Line: field quantity is labelled Ordered",
                "Additive entityType Line: field quantity is described as: Not what was received",
                "Additive relation line_of: is labelled of the order",
                "Additive relation line_of: is described as: The order a line is on",
            ],
            Said(bare, told));
        Assert.Equal(["Additive entityType Line: is labelled Row instead of Order line"], Said(told, [((EntityTypeDeclaration)told[0]) with { Label = "Row" }, .. told[1..]]));
        Assert.Equal(6, Said(told, bare).Count);
        Assert.All(Said(told, bare), change => Assert.StartsWith("Additive", change, StringComparison.Ordinal));
    }

    private static Dictionary<string, string> Words(string field, string text) => new() { [field] = text };

    public static TheoryData<string, Declaration, Declaration> Inconsistent => new()
    {
        { "Entity type 'Line' declares a label that is empty", Line with { Label = " " }, LineOf },
        { "Entity type 'Line' declares a description that is empty or not one line", Line with { Description = "One\ntwo" }, LineOf },
        { "the label of 'colour', which is not one of its fields", Line with { FieldLabels = Words("colour", "Colour") }, LineOf },
        { "a description of 'state' that is empty or not one line", Line with { FieldDescriptions = Words("state", "One\u2028two") }, LineOf },
        { "Relation 'line_of' declares a label that is empty", Line, LineOf with { Label = "" } },
        { "codes of 'colour' mean, which is not one of its fields", Line with { Codes = Codes("colour", ("R", "red")) }, LineOf },
        { "lists no code for 'state'", Line with { Codes = Codes("state") }, LineOf },
        { "a code with no meaning", Line with { Codes = Codes("state", ("D", " ")) }, LineOf },
        { "holds free text or a date, not a code", Line with { Codes = Codes("note", ("D", "doing")) }, LineOf },
        { "unit of 'weight', which is not one of its fields", Line with { Units = Units("weight", new() { Is = "kg" }) }, LineOf },
        { "something other than a number", Line with { Units = Units("note", new() { Is = "kg" }) }, LineOf },
        { "neither as one unit (is) nor as a field", Line with { Units = Units("quantity", new()) }, LineOf },
        { "neither as one unit (is) nor as a field", Line with { Units = Units("quantity", new() { Is = "kg", Field = "unit" }) }, LineOf },
        { "neither as one unit (is) nor as a field", Line with { Units = Units("quantity", new() { Is = "kg", Through = "line_of" }) }, LineOf },
        { "not another of its fields", Line with { Units = Units("quantity", new() { Field = "quantity" }) }, LineOf },
        { "not a relation from 'Line'", Line with { Units = Units("quantity", new() { Field = "unit", Through = "lines" }) }, LineOf },
        { "from 'colour' of 'Order', which is not one of its fields", Line with { Units = Units("quantity", new() { Field = "colour", Through = "line_of" }) }, LineOf },
        { "an order is the order of a whole's parts", Line, LineOf with { Order = "quantity" } },
        { "orders 'Line' by 'place', which is not one of its fields", Line, LineOf with { Part = true, Order = "place" } },
    };

    /// <summary>What cannot be said of a field is refused with the rest of the catalog, before a lookup would fail on it.</summary>
    [Theory]
    [MemberData(nameof(Inconsistent))]
    public void A_meaning_a_unit_or_an_order_the_declarations_do_not_hold_is_refused(string problem, Declaration line, Declaration lineOf) =>
        Assert.Contains(problem, Assert.Throws<OntologyDeclarationException>(() => Ontology.Create([line, Order, lineOf])).Message, StringComparison.Ordinal);

    /// <summary>A catalog that uses none of this is the same catalog it was: its version, which answers and stores carry, does not move.</summary>
    [Fact]
    public void A_catalog_that_declares_none_of_it_writes_none_of_it()
    {
        var written = System.Text.Json.JsonSerializer.Serialize<IReadOnlyList<Declaration>>([Line, LineOf], OntologyJson.Default.IReadOnlyListDeclaration);

        Assert.DoesNotContain("codes", written, StringComparison.Ordinal);
        Assert.DoesNotContain("units", written, StringComparison.Ordinal);
        Assert.DoesNotContain("part", written, StringComparison.Ordinal);
        Assert.DoesNotContain("label", written, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("description", written, StringComparison.OrdinalIgnoreCase);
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

        // Which pairs are scored decides what is found; the order a block names its fields in does not.
        Ontology Blocked(params FieldPair[] block) => Ontology.Create([rule with { Compare = [.. rule.Compare, .. other.Compare], Blocks = [block] }]);
        Assert.Empty(OntologyChanges.Between(Blocked(new("name", "name"), new("item", "item")), Blocked(new("item", "item"), new("name", "name"))));
        Assert.Equal(ChangeKind.Breaking, Assert.Single(OntologyChanges.Between(Blocked(new("name", "name"), new("item", "item")), Blocked(new FieldPair("name", "name")))).Kind);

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
