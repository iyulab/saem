using Saem.Contracts;

namespace Saem.Ontology;

/// <summary>Whether a change to the declarations can break what was built on them.</summary>
public enum ChangeKind
{
    /// <summary>Adds vocabulary: every call that worked before works the same, and gives the same answer.</summary>
    Additive,

    /// <summary>
    /// Takes vocabulary away or changes what it means: a call that worked before may now be refused as unknown, or
    /// answer from another table, column or key — an agent that learned the old vocabulary is wrong without being told.
    /// </summary>
    Breaking,
}

/// <summary>One change between two sets of declarations.</summary>
/// <param name="Kind">Whether it can break what was built on the earlier set.</param>
/// <param name="Declaration">The declaration it is in, as <c>kind name</c> — <c>entityType WorkOrder</c>, <c>relation orders_item</c>.</param>
/// <param name="Change">What changed, in a sentence.</param>
public sealed record OntologyChange(ChangeKind Kind, string Declaration, string Change);

/// <summary>
/// Sorts the difference between two sets of declarations into changes that add vocabulary and changes that can break
/// what was built on the earlier set. Only what the declarations say is compared, mechanically; a
/// declaration renamed reads as one removed and one added, since nothing says the two are one. Which changes a
/// deployment lets through is its own rule — this says which they are.
/// </summary>
public static class OntologyChanges
{
    /// <summary>The changes from <paramref name="before"/> to <paramref name="after"/>: breaking ones first, each kind in declaration order.</summary>
    public static IReadOnlyList<OntologyChange> Between(Ontology before, Ontology after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        var changes = new List<OntologyChange>();
        Compare(changes, "entityType", before.EntityTypes, after.EntityTypes, EntityType);
        Compare(changes, "relation", before.Relations, after.Relations, Relation);
        Compare(changes, "identity", before.Identities, after.Identities, Identity);
        Compare(changes, "linkage", before.Linkages, after.Linkages, Linkage);
        Compare(changes, "grouping", before.Groupings, after.Groupings, Grouping);
        return [.. changes.OrderByDescending(c => c.Kind)];
    }

    private static void Compare<T>(
        List<OntologyChange> changes,
        string kind,
        IReadOnlyDictionary<string, T> before,
        IReadOnlyDictionary<string, T> after,
        Action<Action<ChangeKind, string>, T, T> compare)
    {
        foreach (var name in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            var declaration = $"{kind} {name}";
            void Add(ChangeKind change, string what) => changes.Add(new OntologyChange(change, declaration, what));
            switch (before.TryGetValue(name, out var was), after.TryGetValue(name, out var now))
            {
                case (true, false):
                    Add(ChangeKind.Breaking, "removed");
                    break;
                case (false, true):
                    Add(ChangeKind.Additive, "added");
                    break;
                default:
                    compare(Add, was!, now!);
                    break;
            }
        }
    }

    private static void EntityType(Action<ChangeKind, string> add, EntityTypeDeclaration was, EntityTypeDeclaration now)
    {
        if (was.System != now.System || was.Table != now.Table)
        {
            add(ChangeKind.Breaking, $"stands on {now.System}.{now.Table} instead of {was.System}.{was.Table}");
        }

        if (was.Key != now.Key)
        {
            add(ChangeKind.Breaking, $"is keyed by {Together(now.Key)} instead of {Together(was.Key)}");
        }

        if (Kinds(was) != Kinds(now))
        {
            add(ChangeKind.Breaking, $"compares its keys as {Kinds(now)} instead of {Kinds(was)}");
        }

        // Which rows a pass reads is not what a lookup answers: the hint only narrows the reading.
        if (was.ChangedAt != now.ChangedAt)
        {
            add(ChangeKind.Additive, now.ChangedAt is null ? "is read whole by every pass" : $"tells its changed rows by {now.ChangedAt}");
        }

        // Where the rows came from is checked when the ontology is read and is in no answer.
        if (was.CopyOf != now.CopyOf)
        {
            add(ChangeKind.Additive, now.CopyOf is { } origin ? $"is a copy of {origin.System}.{origin.Table}" : "no longer says what it is a copy of");
        }

        if (!(was.Record ?? []).SequenceEqual(now.Record ?? []))
        {
            add(ChangeKind.Breaking, $"cites its records by {Record(now)} instead of {Record(was)}");
        }

        if (!(was.Called ?? []).SequenceEqual(now.Called ?? []))
        {
            // More ways to name a start take none away; a field no longer looked in is a name that finds nothing.
            var lost = (was.Called ?? []).Except(now.Called ?? [], StringComparer.Ordinal).Any();
            add(lost ? ChangeKind.Breaking : ChangeKind.Additive, now.Called is { } called ? $"is called by {string.Join(", ", called)}" : "is no longer called by any field");
        }

        Words(add, "", (was.Label, was.Description), (now.Label, now.Description));
        foreach (var field in was.Fields.Keys.Intersect(now.Fields.Keys).Order(StringComparer.Ordinal))
        {
            Words(add, $"field {field} ",
                (was.FieldLabels?.GetValueOrDefault(field), was.FieldDescriptions?.GetValueOrDefault(field)),
                (now.FieldLabels?.GetValueOrDefault(field), now.FieldDescriptions?.GetValueOrDefault(field)));
        }

        Codes(add, was, now);
        foreach (var field in (was.Units?.Keys ?? []).Union(now.Units?.Keys ?? []).Order(StringComparer.Ordinal))
        {
            var unitWas = was.Units?.GetValueOrDefault(field);
            var unitNow = now.Units?.GetValueOrDefault(field);
            if (unitWas != unitNow)
            {
                add(unitWas is null ? ChangeKind.Additive : ChangeKind.Breaking,
                    unitNow is null ? $"field {field} no longer declares its unit" : $"field {field} is counted in {Unit(unitNow)}{(unitWas is null ? "" : $" instead of {Unit(unitWas)}")}");
            }
        }

        foreach (var field in was.Fields.Keys.Union(now.Fields.Keys).Order(StringComparer.Ordinal))
        {
            switch (was.Fields.TryGetValue(field, out var column), now.Fields.TryGetValue(field, out var moved))
            {
                case (true, false):
                    add(ChangeKind.Breaking, $"field {field} removed");
                    continue;
                case (false, true):
                    add(ChangeKind.Additive, $"field {field} added");
                    continue;
                case (true, true) when column != moved:
                    add(ChangeKind.Breaking, $"field {field} reads column {moved} instead of {column}");
                    break;
            }

            var kindWas = KindOf(was, field);
            var kindNow = KindOf(now, field);
            if (kindWas is not null && kindWas != kindNow)
            {
                // A claim carries its field's kind, so a consumer that holds free text apart can lose the mark.
                add(ChangeKind.Breaking, kindNow is null ? $"field {field} no longer declares its kind" : $"field {field} is {kindNow} instead of {kindWas}");
            }
            else if (kindWas is null && kindNow is not null && was.Fields.ContainsKey(field))
            {
                add(ChangeKind.Additive, $"field {field} declares its kind, {kindNow}");
            }
        }
    }

    /// <summary>What people call a thing is said beside the vocabulary and changes no call and no answer, so saying it otherwise breaks nothing.</summary>
    private static void Words(Action<ChangeKind, string> add, string of, (string? Label, string? Description) was, (string? Label, string? Description) now)
    {
        if (was.Label != now.Label)
        {
            add(ChangeKind.Additive, now.Label is null ? $"{of}no longer has a label" : $"{of}is labelled {now.Label}{(was.Label is null ? "" : $" instead of {was.Label}")}");
        }

        if (was.Description != now.Description)
        {
            add(ChangeKind.Additive, now.Description is null ? $"{of}is no longer described" : $"{of}is described as: {now.Description}");
        }
    }

    /// <summary>A claim says what its code means, so a meaning taken back or put otherwise changes what an answer says; one more code adds.</summary>
    private static void Codes(Action<ChangeKind, string> add, EntityTypeDeclaration was, EntityTypeDeclaration now)
    {
        foreach (var field in (was.Codes?.Keys ?? []).Union(now.Codes?.Keys ?? []).Order(StringComparer.Ordinal))
        {
            var before = was.Codes?.GetValueOrDefault(field) ?? new Dictionary<string, string>();
            var after = now.Codes?.GetValueOrDefault(field) ?? new Dictionary<string, string>();
            foreach (var code in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
            {
                switch (before.TryGetValue(code, out var meant), after.TryGetValue(code, out var means))
                {
                    case (true, false):
                        add(ChangeKind.Breaking, $"field {field} no longer says what {code} means");
                        break;
                    case (false, true):
                        add(ChangeKind.Additive, $"field {field} says what {code} means: {means}");
                        break;
                    case (true, true) when meant != means:
                        add(ChangeKind.Breaking, $"field {field} says {code} means {means} instead of {meant}");
                        break;
                }
            }
        }
    }

    private static string Unit(UnitDeclaration unit) =>
        unit.Is ?? (unit.Through is { } through ? $"what {unit.Field} says through {through}" : $"what {unit.Field} says");

    private static void Relation(Action<ChangeKind, string> add, RelationDeclaration was, RelationDeclaration now)
    {
        if (was.From != now.From || was.Via != now.Via || was.To != now.To)
        {
            add(ChangeKind.Breaking, $"leads from {now.From}.{Together(now.Via)} to {now.To} instead of from {was.From}.{Together(was.Via)} to {was.To}");
        }

        switch (was.Inverse, now.Inverse)
        {
            case (null, { } added):
                add(ChangeKind.Additive, $"may be walked backwards as {added}");
                break;
            case ({ } removed, null):
                add(ChangeKind.Breaking, $"may no longer be walked backwards as {removed}");
                break;
            case ({ } old, { } renamed) when old != renamed:
                add(ChangeKind.Breaking, $"is walked backwards as {renamed} instead of {old}");
                break;
        }

        Words(add, "", (was.Label, was.Description), (now.Label, now.Description));
        if (was.Part != now.Part)
        {
            add(now.Part ? ChangeKind.Additive : ChangeKind.Breaking, now.Part ? $"makes a {now.From} a part of its {now.To}" : $"no longer makes a {now.From} a part of its {now.To}");
        }

        if (was.Order != now.Order)
        {
            add(was.Order is null ? ChangeKind.Additive : ChangeKind.Breaking, now.Order is null ? "no longer puts the parts in order" : $"puts the parts in the order of {now.Order}");
        }
    }

    private static void Identity(Action<ChangeKind, string> add, IdentityDeclaration was, IdentityDeclaration now)
    {
        // What an identity finds is recomputed whole from its declaration, so any change can join or part things.
        if (was.First != now.First || was.Second != now.Second || was.Decision != now.Decision || was.Linkage != now.Linkage
            || !(was.Match ?? []).SequenceEqual(now.Match ?? []))
        {
            add(ChangeKind.Breaking, "tells what is one thing otherwise");
        }
    }

    private static void Linkage(Action<ChangeKind, string> add, LinkageDeclaration was, LinkageDeclaration now)
    {
        // Every identity that names the rule is scored by it, so any change can join or part what they find.
        if (!was.Compare.SequenceEqual(now.Compare, LinkageComparisons.Instance)
            || was.MatchThreshold != now.MatchThreshold || was.NonMatchThreshold != now.NonMatchThreshold
            || (was.Blocks is null) != (now.Blocks is null)
            || !(was.Blocks ?? []).Select(b => b.ToHashSet()).SequenceEqual((now.Blocks ?? []).Select(b => b.ToHashSet()), HashSet<FieldPair>.CreateSetComparer()))
        {
            add(ChangeKind.Breaking, "scores what is one thing otherwise");
        }
    }

    /// <summary>Two comparisons are the same when they compare the same fields the same way — thresholds by value.</summary>
    private sealed class LinkageComparisons : IEqualityComparer<LinkageComparison>
    {
        public static readonly LinkageComparisons Instance = new();

        public bool Equals(LinkageComparison? x, LinkageComparison? y) =>
            x is not null && y is not null && x.First == y.First && x.Second == y.Second && x.Method == y.Method
            && (x.Thresholds ?? []).SequenceEqual(y.Thresholds ?? []);

        public int GetHashCode(LinkageComparison obj) => HashCode.Combine(obj.First, obj.Second, obj.Method);
    }

    private static void Grouping(Action<ChangeKind, string> add, GroupingDeclaration was, GroupingDeclaration now)
    {
        var before = was.Members.ToDictionary(m => m.Type, m => m.By, StringComparer.Ordinal);
        var after = now.Members.ToDictionary(m => m.Type, m => m.By, StringComparer.Ordinal);
        foreach (var type in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            switch (before.TryGetValue(type, out var by), after.TryGetValue(type, out var regrouped))
            {
                case (true, false):
                    add(ChangeKind.Breaking, $"no longer has {type} as a member");
                    break;
                case (false, true):
                    add(ChangeKind.Additive, $"has {type} as a member, by {regrouped}");
                    break;
                case (true, true) when by != regrouped:
                    add(ChangeKind.Breaking, $"groups {type} by {regrouped} instead of {by}");
                    break;
            }
        }
    }

    private static FieldKind? KindOf(EntityTypeDeclaration type, string field) =>
        type.Kinds is { } kinds && kinds.TryGetValue(field, out var kind) ? kind : null;

    /// <summary>What a type's keys are compared as: said once where every column is compared alike.</summary>
    private static string Kinds(EntityTypeDeclaration type)
    {
        var kinds = type.Key.Select((_, i) => type.KindOfKey(i) == KeyKind.Number ? "numbers" : "text").ToList();
        return kinds.Distinct(StringComparer.Ordinal).Count() == 1 ? kinds[0] : string.Join(" and ", kinds);
    }

    private static string Together(KeyParts names) => string.Join('+', names);

    private static string Record(EntityTypeDeclaration type) => type.Record is { } columns ? string.Join('/', columns) : "its key";
}
