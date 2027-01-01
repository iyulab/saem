using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Saem.Contracts;

namespace Saem.Ontology;

/// <summary>
/// One declaration of the ontology: an entity type, a relation, an identity, a linkage rule or a grouping. Each is a
/// document of its own, so that the same declarations can later be held one document apiece wherever the ontology is
/// kept — the shape does not change with the place. On the wire the kind travels in <c>kind</c>.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(EntityTypeDeclaration), "entityType")]
[JsonDerivedType(typeof(RelationDeclaration), "relation")]
[JsonDerivedType(typeof(IdentityDeclaration), "identity")]
[JsonDerivedType(typeof(LinkageDeclaration), "linkage")]
[JsonDerivedType(typeof(GroupingDeclaration), "grouping")]
public abstract record Declaration
{
    private protected Declaration()
    {
    }

    /// <summary>The declared name, unique among its kind — and a grouping's also among the entity types.</summary>
    public abstract string Name { get; }
}

/// <summary>
/// An entity type and the source table it stands on: which system, which table, which column — or columns together — keys an
/// entity, and which columns are its fields.
/// </summary>
/// <param name="Name">The type's name — what a lookup starts from and a claim is about.</param>
/// <param name="System">The source system, as the deployment names it.</param>
/// <param name="Table">The table (or equivalent) in that system.</param>
/// <param name="Key">
/// The column whose value is an entity's key; where only several columns together name an entity, each of them, in the order a key
/// gives their values.
/// </param>
/// <param name="Fields">The type's fields, each mapped to the column that holds it.</param>
/// <param name="Record">
/// The columns whose values name the source record a row is — what an answer's source cites — joined
/// with <c>/</c> when there are several. Omitted, the key names it, joined the same way. Declared where the two differ: a
/// table whose rows are copies of records kept elsewhere (a form's projected rows name the document
/// they were projected from) is keyed by what an entity is, and cited by what was read.
/// </param>
public sealed record EntityTypeDeclaration(
    string Name,
    string System,
    string Table,
    KeyParts Key,
    IReadOnlyDictionary<string, string> Fields,
    IReadOnlyList<string>? Record = null) : Declaration
{
    /// <inheritdoc />
    [JsonPropertyOrder(-1)]
    public override string Name { get; } = Name;

    /// <inheritdoc cref="EntityTypeDeclaration" path="/param[@name='Record']"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Record { get; init; } = Record;

    /// <summary>What people call this kind of thing, in the words of the organisation. <see cref="Name"/> stays what a call says; omitted, nothing is said of it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Label { get; init; }

    /// <summary>What an entity of this type is, in one line — what tells it from the types a reader could take for it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    /// <summary>What people call the fields, by field name — for the fields that declare it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? FieldLabels { get; init; }

    /// <summary>What the fields hold, in one line each, by field name — for the fields that declare it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? FieldDescriptions { get; init; }

    /// <summary>
    /// What kind of value the key is, which decides when two spellings name the same entity. Omitted, text:
    /// two keys are the same only when they are the same text. A key of several columns may give each column's kind, in their order;
    /// one kind is that of them all.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KeyKinds? KeyKind { get; init; }

    /// <summary>
    /// What kind of value each field holds, by field name — for the fields that declare one. Omitted, a field's
    /// kind is not declared.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, FieldKind>? Kinds { get; init; }

    /// <summary>
    /// The fields people call an entity by — a product's name, an order's number — in the order they are to be shown. A lookup may
    /// start from words found in one of them, and where several entities answer it shows them, so a person can pick one. Omitted,
    /// an entity is started from by its key or a field's exact value only.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Called { get; init; }

    /// <summary>
    /// What the codes a field holds stand for, by field name and then by code as the source writes it (<c>"D": "in production"</c>) —
    /// for the fields that hold codes. A claim keeps the code, which is the source's fact, and says beside it what it stands for.
    /// Omitted, or for a code not listed, nothing is said of what it means.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? Codes { get; init; }

    /// <summary>
    /// What a field's numbers are counted in, by field name — for the fields that count something. Omitted, a claim says nothing of
    /// its unit: a consumer that needs one does not guess it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, UnitDeclaration>? Units { get; init; }

    /// <summary>
    /// The column the source sets when a row changes — an <c>updated_at</c> it keeps itself. Declared, a pass may read
    /// only the rows changed since the last one instead of the whole table; omitted, every pass reads it whole. It says
    /// nothing a lookup answers: no claim cites it, and a pass that reads it never trusts it to see a row deleted.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ChangedAt { get; init; }

    /// <summary>
    /// The table this one is a collected copy of, where the copy is read instead of the system it came from. One table is read one way:
    /// an ontology with another type standing on that table itself is refused, since the two would answer the same question with the
    /// values of two moments. Omitted, nothing is said of where the rows came from.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SourceTable? CopyOf { get; init; }

    /// <summary>
    /// The one spelling of <paramref name="key"/> every comparison of this type's keys uses: a number key is
    /// compared as the integer it spells, so <c>0001</c>, <c>+1</c> and <c>1</c> name one entity; a text key is
    /// itself. A number key that spells no integer is left as written — it names no entity a source holds. Each part of a key
    /// of several is spelled by its own kind.
    /// </summary>
    public KeyParts Normalize(KeyParts key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return KeyKind is null ? key : new KeyParts(key.Select((part, i) => Spelled(part, KindOfKey(i))));
    }

    /// <summary>What kind of value the key's <paramref name="part"/>-th column holds, from 0.</summary>
    public KeyKind KindOfKey(int part) =>
        KeyKind is not { } kinds ? global::Saem.Ontology.KeyKind.Text : kinds.Count == 1 ? kinds[0] : part < kinds.Count ? kinds[part] : global::Saem.Ontology.KeyKind.Text;

    /// <summary>The columns <paramref name="fields"/> stand on, in their order.</summary>
    public KeyParts ColumnsOf(KeyParts fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        return new KeyParts(fields.Select(field => Fields[field]));
    }

    private static string Spelled(string part, KeyKind kind) =>
        kind == global::Saem.Ontology.KeyKind.Number && BigInteger.TryParse(part.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            ? number.ToString(CultureInfo.InvariantCulture)
            : part;
}

/// <summary>A table of a source system, each as the declarations name them.</summary>
/// <param name="System">The source system.</param>
/// <param name="Table">The table (or equivalent) in that system.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SourceTable(string System, string Table);

/// <summary>
/// Where a number's unit is said: always the same one (<see cref="Is"/>); by a field of the same record (<see cref="Field"/>); or by
/// a field of the record a relation leads to (<see cref="Through"/> and <see cref="Field"/>) — what was received is counted in
/// what it was ordered in, and only the order says which.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UnitDeclaration
{
    /// <summary>The unit itself, where it is always the same. Declared instead of <see cref="Field"/>, never with it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Is { get; init; }

    /// <summary>The field that says the unit: of this type, or of the type <see cref="Through"/> leads to.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Field { get; init; }

    /// <summary>The relation, from this type, to the record that says the unit. Omitted, the record itself says it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Through { get; init; }
}

/// <summary>What kind of value an entity type's key is. On the wire each kind travels by its camelCase name.</summary>
public enum KeyKind
{
    /// <summary>Text: two keys are the same only when they are the same text.</summary>
    [JsonStringEnumMemberName("text")]
    Text,

    /// <summary>An integer: two keys are the same when they spell the same number, whatever leading zeros or sign.</summary>
    [JsonStringEnumMemberName("number")]
    Number,
}

/// <summary>
/// What kind of value each column of a key holds: one kind for all of them, or one for each in the key's order. On the wire one is
/// a name and several are an array of names.
/// </summary>
[JsonConverter(typeof(Converter))]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1710", Justification = "The kinds of a key, not a collection of its own.")]
public sealed class KeyKinds : IReadOnlyList<KeyKind>, IEquatable<KeyKinds>
{
    private readonly KeyKind[] _kinds;

    /// <summary>The kinds, in the order of the key's columns.</summary>
    public KeyKinds(params IEnumerable<KeyKind> kinds)
    {
        _kinds = [.. kinds];
        if (_kinds.Length == 0)
        {
            throw new ArgumentException("A key's kinds are one or several.", nameof(kinds));
        }
    }

    /// <inheritdoc />
    public int Count => _kinds.Length;

    /// <inheritdoc />
    public KeyKind this[int index] => _kinds[index];

    /// <summary>One kind, that of every column.</summary>
    public static implicit operator KeyKinds(KeyKind kind) => new(kind);

    /// <inheritdoc />
    public bool Equals(KeyKinds? other) => other is not null && _kinds.AsSpan().SequenceEqual(other._kinds);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as KeyKinds);

    /// <inheritdoc />
    public override int GetHashCode() => _kinds.Aggregate(_kinds.Length, HashCode.Combine);

    /// <inheritdoc />
    public IEnumerator<KeyKind> GetEnumerator() => ((IEnumerable<KeyKind>)_kinds).GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>The kinds' names, in order.</summary>
    public override string ToString() => string.Join(',', _kinds);

    /// <summary>Reads and writes one kind as its name and several as an array of names.</summary>
    public sealed class Converter : JsonConverter<KeyKinds>
    {
        /// <inheritdoc />
        public override KeyKinds Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray)
            {
                return new KeyKinds(One(ref reader));
            }

            var kinds = new List<KeyKind>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                kinds.Add(One(ref reader));
            }

            return kinds.Count == 0 ? throw new JsonException("A key's kinds are one or several.") : new KeyKinds(kinds);
        }

        /// <inheritdoc />
        public override void Write(Utf8JsonWriter writer, KeyKinds value, JsonSerializerOptions options)
        {
            ArgumentNullException.ThrowIfNull(writer);
            ArgumentNullException.ThrowIfNull(value);
            if (value.Count == 1)
            {
                writer.WriteStringValue(NameOf(value[0]));
                return;
            }

            writer.WriteStartArray();
            foreach (var kind in value)
            {
                writer.WriteStringValue(NameOf(kind));
            }

            writer.WriteEndArray();
        }

        private static KeyKind One(ref Utf8JsonReader reader) => (reader.TokenType == JsonTokenType.String ? reader.GetString()?.ToLowerInvariant() : null) switch
        {
            "text" => KeyKind.Text,
            "number" => KeyKind.Number,
            _ => throw new JsonException("A key's kind is text or number."),
        };

        private static string NameOf(KeyKind kind) => kind == KeyKind.Number ? "number" : "text";
    }
}

/// <summary>
/// A relation: from an entity of one type, through one of its fields, to the entity of another type
/// whose key that field holds. The two types may stand on different systems — the relation is the
/// ontology's statement that the value in one system names an entity in the other.
/// </summary>
/// <param name="Name">The relation's name — what a lookup's path follows.</param>
/// <param name="From">The entity type the relation is followed from.</param>
/// <param name="Via">
/// The field of <paramref name="From"/> whose value is the key of the entity it leads to; where <paramref name="To"/> is keyed by several
/// columns, a field for each, in that key's order. A row that leaves any of them empty names no entity.
/// </param>
/// <param name="To">The entity type the relation leads to.</param>
/// <param name="Inverse">
/// The name of the relation walked backwards — from an entity of <paramref name="To"/> to every entity of
/// <paramref name="From"/> that leads to it (<c>owl:inverseOf</c>). Omitted, the relation is walked forwards
/// only. Walking it backwards needs every row of <paramref name="From"/> that names the entity, which no
/// single read answers, so it is answered from the edges materialized for the person's groups.
/// </param>
public sealed record RelationDeclaration(string Name, string From, KeyParts Via, string To, string? Inverse = null) : Declaration
{
    /// <inheritdoc />
    [JsonPropertyOrder(-1)]
    public override string Name { get; } = Name;

    /// <inheritdoc cref="RelationDeclaration" path="/param[@name='Inverse']"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Inverse { get; init; } = Inverse;

    /// <summary>What people call the relation, in the words of the organisation. <see cref="Name"/> stays what a path says; omitted, nothing is said of it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Label { get; init; }

    /// <summary>What it means for one entity to lead to the other, in one line.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    /// <summary>
    /// Whether an entity of <see cref="From"/> is a part of the one it leads to — a line of its order, an operation of its job — and
    /// not only a mention of it. It changes nothing of how the relation is walked; it says what the two are to each other, for whoever
    /// names a part by its whole or counts wholes rather than parts.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Part { get; init; }

    /// <summary>
    /// The field of <see cref="From"/> that puts the parts of one whole in order. Declared, the parts a walk backwards finds are
    /// answered in that order; it takes a relation that is <see cref="Part"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Order { get; init; }
}

/// <summary>
/// An identity: the statement that an entity of one type and an entity of another can be one and the same thing
/// — a customer in the ERP and the same customer in the CRM — and how to tell when they are. Each pair it finds
/// is kept as a canonical id with cross-references and the grounds it was judged on, never as an
/// <c>owl:sameAs</c> chain, whose closure joins things no one judged the same. Both types may be one type, which
/// declares how duplicates inside one table are found.
/// </summary>
/// <param name="Name">The identity's name, unique among identities.</param>
/// <param name="First">One of the two entity types.</param>
/// <param name="Second">The other — or the same type again, for duplicates within one.</param>
/// <param name="Decision">Who settles a pair the identity finds: the rule alone, or a person.</param>
public sealed record IdentityDeclaration(string Name, string First, string Second, IdentityDecision Decision) : Declaration
{
    /// <inheritdoc />
    [JsonPropertyOrder(-1)]
    public override string Name { get; } = Name;

    /// <summary>
    /// The fields whose values must all be equal for two entities to be one — a deterministic match. Declared
    /// instead of <see cref="Linkage"/>, never with it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<FieldPair>? Match { get; init; }

    /// <summary>
    /// The name of the linkage rule (<see cref="LinkageDeclaration"/>) that scores two entities as one — a probabilistic
    /// match, for records no shared key joins. Declared instead of <see cref="Match"/>, never with it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Linkage { get; init; }
}

/// <summary>A field of an identity's first type and the field of its second type that must hold the same value.</summary>
/// <param name="First">The field of <see cref="IdentityDeclaration.First"/>.</param>
/// <param name="Second">The field of <see cref="IdentityDeclaration.Second"/>.</param>
public sealed record FieldPair(string First, string Second);

/// <summary>
/// A linkage rule: how two entities that share no key are scored as one thing — the fields compared, each by a method
/// and the similarities at which its values agree, and the scores at which a pair is one thing or two (Fellegi–Sunter).
/// It is the ontology's statement of what "the same" means for those records, so it is declared, versioned and
/// reviewed like any other; an identity names it (<see cref="IdentityDeclaration.Linkage"/>). The rule names no type —
/// one rule serves every identity whose two types carry its fields, the first field of each pair on the identity's
/// first type. How much each field's agreement weighs is not declared: it is fitted to the records a group sees.
/// </summary>
/// <param name="Name">The rule's name, unique among linkage rules.</param>
/// <param name="Compare">The pairs of fields compared, each with how; at least one.</param>
public sealed record LinkageDeclaration(string Name, IReadOnlyList<LinkageComparison> Compare) : Declaration
{
    /// <inheritdoc />
    [JsonPropertyOrder(-1)]
    public override string Name { get; } = Name;

    /// <summary>
    /// The score — a log-likelihood ratio — at or above which a pair is one thing. Omitted, the scorer's own default.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? MatchThreshold { get; init; }

    /// <summary>
    /// The score at or below which a pair is two things. Between the two thresholds a pair is undecided: an identity a
    /// person settles puts it to that person; one the rule settles leaves the two apart. Omitted, the scorer's default.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? NonMatchThreshold { get; init; }

    /// <summary>
    /// Which pairs are scored at all, for types too large to compare every row of one with every row of the other. Each
    /// block is a set of the rule's compared field pairs, and two entities are scored when for at least one block every
    /// pair it names holds the same value on both, case and surrounding space aside. Blocks are alternatives: what one
    /// misses — a misspelt name — another can catch. A pair no block reaches is never scored and nothing says so,
    /// so a block is a statement about the records: two that are one thing hold the same value there. Omitted, every pair is.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<IReadOnlyList<FieldPair>>? Blocks { get; init; }
}

/// <summary>A field of an identity's first type compared with a field of its second type, and how.</summary>
/// <param name="First">The field of the identity's first type.</param>
/// <param name="Second">The field of the identity's second type.</param>
/// <param name="Method">How two values are compared. Omitted, they must be equal.</param>
/// <param name="Thresholds">
/// For a similarity method, the similarities at or above which two values agree, highest first, each within [0, 1]:
/// one is agree or disagree, several give a near miss its own weight. Omitted for <see cref="LinkageMethod.Exact"/>,
/// which has none; for Jaro-Winkler and Monge-Elkan omitted means the scorer's default; token Jaccard needs one.
/// </param>
public sealed record LinkageComparison(
    string First,
    string Second,
    LinkageMethod Method = LinkageMethod.Exact,
    IReadOnlyList<double>? Thresholds = null)
{
    /// <inheritdoc cref="LinkageComparison" path="/param[@name='Thresholds']"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<double>? Thresholds { get; init; } = Thresholds;
}

/// <summary>How a linkage rule compares two values of a field. On the wire each method travels by its camelCase name.</summary>
public enum LinkageMethod
{
    /// <summary>The values, case and surrounding space aside, are equal.</summary>
    [JsonStringEnumMemberName("exact")]
    Exact,

    /// <summary>Jaro-Winkler similarity over the whole value — for a name or a code that varies by a letter.</summary>
    [JsonStringEnumMemberName("jaroWinkler")]
    JaroWinkler,

    /// <summary>The share of distinct words the values have in common — for a title whose words are added or moved.</summary>
    [JsonStringEnumMemberName("tokenJaccard")]
    TokenJaccard,

    /// <summary>Each word matched to its closest counterpart by Jaro-Winkler — word order and a misspelt word count for little.</summary>
    [JsonStringEnumMemberName("mongeElkan")]
    MongeElkan,
}

/// <summary>
/// A grouping: a line, a fleet, a team — a thing that is nothing but its members. A group is the set of members
/// whose field holds the same value, and that value is the group's key; the members are entities the sources
/// hold, the group is computed from them. A grouping has no fields of its own and the shape leaves no place for
/// one: a fact about a group is a fact some source must hold, or saem would be authoring an entity of its own.
/// </summary>
/// <param name="Name">The grouping's name, unique among groupings and entity types alike.</param>
/// <param name="Members">The entity types whose entities are its members, each with the field naming its group.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GroupingDeclaration(string Name, IReadOnlyList<GroupMembership> Members) : Declaration
{
    /// <inheritdoc />
    [JsonPropertyOrder(-1)]
    public override string Name { get; } = Name;
}

/// <summary>One member type of a grouping: an entity belongs to the group its field <paramref name="By"/> names.</summary>
/// <param name="Type">The member entity type.</param>
/// <param name="By">The field of <paramref name="Type"/> whose value is the key of the member's group.</param>
public sealed record GroupMembership(string Type, string By);
