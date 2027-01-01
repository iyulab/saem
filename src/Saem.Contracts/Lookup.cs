using System.Text.Json;
using System.Text.Json.Serialization;

namespace Saem.Contracts;

/// <summary>
/// An entity, named by its declared type and its key in the system it stands on.
/// </summary>
/// <param name="Type">The entity type, as the ontology declares it.</param>
/// <param name="Key">The entity's key in its source system.</param>
public sealed record EntityKey(string Type, KeyParts Key);

/// <summary>
/// A lookup: start at one entity, walk declared relations, and read declared fields of the entity the
/// walk ends at. Every term is the ontology's — the caller composes the question; saem runs it against
/// the source systems with the credentials of the person the caller acts for, and does not interpret it.
/// </summary>
/// <param name="Start">The entity the walk starts from — by its key, by a field's value, or by what it is called.</param>
/// <param name="Path">The relations to follow, in order; empty reads the start entity itself.</param>
/// <param name="Read">The fields to read on the entity the walk ends at.</param>
/// <remarks>
/// A call is read strictly: a member it does not declare (a limit, a comparison the lookup does not have) is an error
/// naming it, as the tool's input schema says (<c>additionalProperties: false</c>), not an input read as if it were absent.
/// The same holds for <see cref="LookupStart"/> and <see cref="FieldMatch"/>.
/// </remarks>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LookupCall(LookupStart Start, IReadOnlyList<string> Path, IReadOnlyList<string> Read);

/// <summary>
/// Where a walk starts: an entity of a declared type, named by its key, by the value of one of its declared fields, or by
/// what a person calls it. Several entities may answer to a value or a name; then the lookup answers with the
/// <see cref="Candidates"/> the person can see, and the caller starts again from one of them by key.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LookupStart
{
    /// <param name="type">The entity type, as the ontology declares it.</param>
    /// <param name="key">The entity's key in its source system.</param>
    /// <param name="where">A declared field and the value it holds.</param>
    /// <param name="called">Words that are in one of the fields the type declares people call its entities by.</param>
    [JsonConstructor]
    public LookupStart(string type, KeyParts? key = null, FieldMatch? where = null, string? called = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(type);
        if ((key is null ? 0 : 1) + (where is null ? 0 : 1) + (called is null ? 0 : 1) != 1)
        {
            throw new ArgumentException("A start names its entity by a key, by a field's value or by what it is called — exactly one of the three.", nameof(key));
        }

        Type = type;
        Key = key;
        Where = where;
        Called = called;
    }

    /// <summary>The entity type.</summary>
    public string Type { get; }

    /// <summary>The entity's key, or null when it is named otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KeyParts? Key { get; }

    /// <summary>The field and value the entity is named by, or null when it is named otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FieldMatch? Where { get; }

    /// <summary>
    /// What a person calls the entity: words that stand, together and in whatever letter case, in one of the fields its type
    /// declares people call it by. Null when it is named otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Called { get; }

    /// <summary>A start at a known entity.</summary>
    public static implicit operator LookupStart(EntityKey entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return new LookupStart(entity.Type, entity.Key);
    }
}

/// <summary>A declared field and the value an entity holds in it, compared as the source compares it.</summary>
/// <param name="Field">The field, as the entity type declares it.</param>
/// <param name="Value">The value, as text.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FieldMatch(string Field, string Value);

/// <summary>
/// What a lookup answers: facts, each with where it came from — or a refusal saying where the walk
/// found nothing — or, for a start named by a field's value that several entities hold, those entities
/// to choose from. Exactly one of the three. On the wire the case is named in <c>kind</c>
/// (<see cref="ContractJson"/>); <see cref="ContractSchema"/> is the same shape as a JSON Schema.
/// <para>
/// An answer is not a snapshot. Each source record says when it was read (<see cref="SourceRecord.ReadAt"/>),
/// and a walk that crosses systems reads them one after another, so two facts of one answer can be of
/// different moments.
/// </para>
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(Answered), "answered")]
[JsonDerivedType(typeof(Refused), "refused")]
[JsonDerivedType(typeof(Candidates), "candidates")]
public abstract record LookupAnswer
{
    private protected LookupAnswer()
    {
    }

    /// <summary>
    /// Whose view the answer is: every source was read as this person, so what it states — and where it
    /// refuses — holds for them and not for whoever the answer is passed on to. Set by the surface that
    /// knows who called; null where none does.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Viewer? AnsweredFor { get; init; }

    /// <summary>
    /// The version of the ontology the lookup was planned against — the same value the tool listing carries,
    /// so a caller can tell the vocabulary it composed the call from is the one it was answered in. Null
    /// where the walk did not say.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CatalogVersion { get; init; }

    /// <summary>
    /// The group partitions a relation walked backwards was read from, each with what it says about the
    /// answer's completeness; null when no relation was walked backwards.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PartitionRead>? Partitions { get; init; }

    /// <summary>
    /// Where a way the walk had come ended because the field the next relation is followed by holds nothing to follow — each
    /// with the record that says so. On an answer, the facts are of the other ways; on a refusal, some or all of the ways ended
    /// here. Null when every way led on.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StoppedWalk>? Stopped { get; init; }

    /// <summary>
    /// The entity the walk started at, where the start was named by what it is called: the words asked with were only found in its
    /// name, so the answer says whose name that is, for the asker to see whether it is the one they meant. Null for a start
    /// named exactly.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Candidate? StartedAt { get; init; }
}

/// <summary>
/// A way of the walk that ended at a record whose field names no next entity. Known, not guessed: the person read the
/// record, and no source was asked for a next one.
/// </summary>
/// <param name="AtHop">The step that could not be taken: n for the n-th relation of the path.</param>
/// <param name="Relation">The relation that could not be followed.</param>
/// <param name="Entity">The entity the way had come to.</param>
/// <param name="Field">The field of that entity the relation is followed by.</param>
/// <param name="Source">The record read, which holds nothing in the field.</param>
public sealed record StoppedWalk(int AtHop, string Relation, EntityKey Entity, string Field, SourceRecord Source)
{
    /// <inheritdoc cref="Claim.FieldLabel"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FieldLabel { get; init; }

    /// <summary>
    /// Why the field is not said to be empty, where it is not: the document the record cites holds a value the table does not
    /// (<see cref="UnreadReason"/>). Null when the field is empty.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UnreadReason? Unread { get; init; }
}

/// <summary>
/// One group partition a relation walked backwards was read from, and what it says beyond the facts. Its
/// edges only find candidates — every entity stated was read again as the person — so a partition can know
/// of more than the answer states, and it says so here without saying what or how many.
/// </summary>
/// <param name="Name">The group.</param>
/// <param name="AsOf">When the partition's edges were read from the sources; null when it does not say.</param>
/// <param name="Blocked">
/// The partition led to entities the person's own reads did not show, or no longer show leading here:
/// they changed after <paramref name="AsOf"/>, or are not visible to this person — saem cannot tell which.
/// </param>
/// <param name="Incomplete">The partition was built without some of its source documents, so entities may be missing from it.</param>
public sealed record PartitionRead(string Name, DateTimeOffset? AsOf, bool Blocked, bool Incomplete)
{
    /// <summary>
    /// What <see cref="Blocked"/> and <see cref="Incomplete"/> mean, in words a consumer can render as they
    /// are; empty when the partition says nothing beyond the facts.
    /// </summary>
    public IReadOnlyList<string> Statements =>
    [
        .. Blocked
            ? ["Among what this group's relations led to when they were built, something is not visible to this person now: it changed since, or it is outside what this person may see. saem cannot tell which, and says nothing of what or how many."]
            : Array.Empty<string>(),
        .. Incomplete
            ? ["This group's relations were built without some of their source documents, so entities that lead here may be missing from the answer."]
            : Array.Empty<string>(),
    ];
}

/// <summary>The person a lookup was run as, and who asked on their behalf.</summary>
/// <param name="Subject">The person — the <c>sub</c> of the token the lookup was called with.</param>
/// <param name="ActedBy">The agent that called for them (the token's <c>act</c>), or null when they called directly.</param>
public sealed record Viewer(string Subject, string? ActedBy)
{
    /// <inheritdoc cref="Viewer" path="/param[@name='ActedBy']"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActedBy { get; init; } = ActedBy;
}

/// <summary>
/// A lookup that found its entity: at least one fact, or at least one field it read and does not state
/// (<see cref="Unread"/>) — the entity was there, and visible to the person, either way.
/// </summary>
public sealed record Answered : LookupAnswer
{
    /// <param name="claims">The facts found; none only when <paramref name="unread"/> says of at least one field why it is not stated.</param>
    /// <param name="unread">The fields read and not stated, each with why; omitted or empty when every field read is stated.</param>
    [JsonConstructor]
    public Answered(IReadOnlyList<Claim> claims, IReadOnlyList<UnreadField>? unread = null)
    {
        ArgumentNullException.ThrowIfNull(claims);
        if (claims.Count == 0 && unread is not { Count: > 0 })
        {
            throw new ArgumentException("An answer carries at least one claim, or one field it read and does not state; a lookup that found nothing is refused.", nameof(claims));
        }

        var seen = new HashSet<(EntityKey, string, string)>();
        foreach (var claim in claims)
        {
            if (!seen.Add((claim.Entity, claim.Field, claim.Value.GetRawText())))
            {
                throw new ArgumentException("A fact is stated once: two claims for the same field of the same entity with the same value are one claim with two paths.", nameof(claims));
            }
        }

        var unstated = new HashSet<(EntityKey, string)>();
        foreach (var field in unread ?? [])
        {
            ArgumentNullException.ThrowIfNull(field, nameof(unread));
            if (!unstated.Add((field.Entity, field.Field)))
            {
                throw new ArgumentException("A field that is not stated is said so once: two entries for the same field of the same entity are one entry with both sources.", nameof(unread));
            }
        }

        Claims = claims;
        Unread = unread is { Count: > 0 } ? unread : null;
    }

    /// <summary>The facts found; empty when every field read is among <see cref="Unread"/>.</summary>
    public IReadOnlyList<Claim> Claims { get; }

    /// <summary>
    /// The fields the lookup read on an entity it found and does not state, each with why — null when every field read is
    /// stated. A field here has no claim: what the table holds for it is not the value, so no value is given.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<UnreadField>? Unread { get; }
}

/// <summary>
/// A field of an entity the lookup found that it does not state, and why. Not a fact and not a refusal: the entity is
/// there and visible to the person, and the record named is where the value can be read.
/// </summary>
public sealed record UnreadField
{
    /// <param name="entity">The entity the field is of.</param>
    /// <param name="field">The field read.</param>
    /// <param name="reason">Why no value is stated.</param>
    /// <param name="sources">The records a claim for the field would have cited — where the value is to be read; at least one.</param>
    public UnreadField(EntityKey entity, string field, UnreadReason reason, IReadOnlyList<SourceRecord> sources)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentException.ThrowIfNullOrEmpty(field);
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Count == 0)
        {
            throw new ArgumentException("A field that is not stated names at least one source record: where its value is to be read.", nameof(sources));
        }

        Entity = entity;
        Field = field;
        Reason = reason;
        Sources = sources;
    }

    /// <inheritdoc cref="Claim.FieldLabel"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FieldLabel { get; init; }

    /// <summary>The entity the field is of.</summary>
    public EntityKey Entity { get; }

    /// <summary>The field read.</summary>
    public string Field { get; }

    /// <summary>Why no value is stated.</summary>
    public UnreadReason Reason { get; }

    /// <summary>The records the value is to be read from.</summary>
    public IReadOnlyList<SourceRecord> Sources { get; }
}

/// <summary>Why a field read is not stated. On the wire each reason travels by its camelCase name.</summary>
public enum UnreadReason
{
    /// <summary>
    /// The table is a projection of form documents, and the document this record cites holds a value for the field
    /// that the projection could not put in the table's column: the table holds nothing there, which is not the
    /// value. Read the document.
    /// </summary>
    [JsonStringEnumMemberName("skippedAtProjection")]
    SkippedAtProjection,
}

/// <summary>A lookup that found nothing to state, and says where.</summary>
/// <param name="Refusal">Why nothing is stated, and where the walk stopped.</param>
public sealed record Refused(Refusal Refusal) : LookupAnswer;

/// <summary>
/// A start named by a field's value, or by what the entity is called, that more than one entity visible to the person answers to: the walk did
/// not start, and these are the entities to start from by key. Only rows the person's own read returned.
/// </summary>
public sealed record Candidates : LookupAnswer
{
    /// <param name="entities">The entities; at least two — one would have been walked from, none is a refusal.</param>
    public Candidates(IReadOnlyList<Candidate> entities)
    {
        ArgumentNullException.ThrowIfNull(entities);
        if (entities.Count < 2)
        {
            throw new ArgumentException("Candidates are two or more; a single match is walked from, and none is refused.", nameof(entities));
        }

        Entities = entities;
    }

    /// <summary>The entities to choose from.</summary>
    public IReadOnlyList<Candidate> Entities { get; }
}

/// <summary>An entity a start's field value or name matched: its key, and the record that names it.</summary>
/// <param name="Entity">The entity — its type and the key to start from.</param>
/// <param name="Source">The record it was read from, cited as its type declares.</param>
public sealed record Candidate(EntityKey Entity, SourceRecord Source)
{
    /// <summary>
    /// What tells this entity from the others: the fields its type declares people call it by, and — where the lookup's path is
    /// empty, so these are the entities it asked about — the fields it asked to read. As that record holds them; null when there are none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CandidateField>? Fields { get; init; }
}

/// <summary>A field of a candidate and what its record holds in it.</summary>
/// <param name="Field">The field.</param>
/// <param name="Value">The value as the source system holds it; <see cref="JsonValueKind.Null"/> when the field is empty.</param>
public sealed record CandidateField(string Field, JsonElement Value)
{
    /// <inheritdoc cref="Claim.FieldLabel"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FieldLabel { get; init; }

    /// <inheritdoc cref="Claim.FieldKind"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FieldKind? FieldKind { get; init; }

    /// <inheritdoc cref="Claim.Meaning"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Meaning { get; init; }

    /// <inheritdoc cref="Claim.Unit"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ValueUnit? Unit { get; init; }

    /// <summary>Why the empty value is not the field's, where it is not (<see cref="UnreadReason"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UnreadReason? Unread { get; init; }
}

/// <summary>
/// One fact: a field of an entity and its value, with the source records the value was read from and
/// the ways the walk reached the entity. A fact without a source cannot be built, and a fact the walk reached
/// by several ways is stated once, with each way.
/// </summary>
public sealed record Claim
{
    /// <param name="entity">The entity the fact is about.</param>
    /// <param name="field">The field read.</param>
    /// <param name="value">The value as the source system holds it; <see cref="JsonValueKind.Null"/> when the field is empty.</param>
    /// <param name="sources">The records the value was read from; at least one.</param>
    /// <param name="paths">The ways the walk reached the entity — each the relations followed from the start entity, in order,
    /// and empty for the start entity itself; at least one.</param>
    public Claim(EntityKey entity, string field, JsonElement value, IReadOnlyList<SourceRecord> sources, IReadOnlyList<IReadOnlyList<Hop>> paths)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentException.ThrowIfNullOrEmpty(field);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(paths);
        if (sources.Count == 0)
        {
            throw new ArgumentException("A claim names at least one source record; a value nobody can trace is not stated.", nameof(sources));
        }

        if (paths.Count == 0 || paths.Any(p => p is null))
        {
            throw new ArgumentException("A claim names at least one way the walk reached its entity; the start entity is reached by a path of no relations.", nameof(paths));
        }

        Entity = entity;
        Field = field;
        Value = value;
        Sources = sources;
        Paths = paths;
    }

    /// <summary>The entity the fact is about.</summary>
    public EntityKey Entity { get; }

    /// <summary>The field read.</summary>
    public string Field { get; }

    /// <summary>The value as the source system holds it.</summary>
    public JsonElement Value { get; }

    /// <summary>The records the value was read from.</summary>
    public IReadOnlyList<SourceRecord> Sources { get; }

    /// <summary>The ways the walk reached the entity: each the relations followed from the start entity.</summary>
    public IReadOnlyList<IReadOnlyList<Hop>> Paths { get; }

    /// <summary>What people call <see cref="Field"/>, as the ontology declares it — null where it declares none. A call still names it by <see cref="Field"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FieldLabel { get; init; }

    /// <summary>
    /// What kind of value the field holds, as the ontology declares it — null where it declares none. A
    /// <see cref="FieldKind.FreeText"/> value is whatever a person typed, and may carry words addressed to the
    /// model reading it: a consumer holds it apart from instructions.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FieldKind? FieldKind { get; init; }

    /// <summary>
    /// What <see cref="Value"/>, a code, stands for, as the ontology declares it — null where it declares no codes for the field, or
    /// not this one. The words are the ontology's; the code is what the record holds.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Meaning { get; init; }

    /// <summary>What <see cref="Value"/> is counted in — null where the ontology declares no unit for the field, or the field is empty.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ValueUnit? Unit { get; init; }
}

/// <summary>What a number is counted in, and where that was read.</summary>
/// <param name="Value">
/// The unit; null when the ontology says where the unit is to be read and it was not found there — the number then has a
/// unit that is not known, which a consumer says rather than leaving the number bare.
/// </param>
public sealed record ValueUnit(string? Value)
{
    /// <summary>
    /// The record that was read for the unit: the value's own, or one a relation leads to. Null where the ontology itself says the
    /// unit, and — with no <see cref="Value"/> — where the source showed this person no record that would say it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SourceRecord? Source { get; init; }
}

/// <summary>What kind of value a field holds. On the wire each kind travels by its camelCase name.</summary>
public enum FieldKind
{
    /// <summary>A short text — a name, a code, a status.</summary>
    [JsonStringEnumMemberName("text")]
    Text,

    /// <summary>Text a person wrote freely — a note, a description — which may carry anything, instructions to a model included.</summary>
    [JsonStringEnumMemberName("freeText")]
    FreeText,

    /// <summary>A number.</summary>
    [JsonStringEnumMemberName("number")]
    Number,

    /// <summary>A date or a moment.</summary>
    [JsonStringEnumMemberName("date")]
    Date,

    /// <summary>The key of an entity — of this type, or of the type a relation through this field leads to.</summary>
    [JsonStringEnumMemberName("key")]
    Key,
}



/// <summary>
/// A record in a source system: where a value can be checked. An identifier, not a copy of the record.
/// </summary>
/// <param name="System">The source system, as the deployment names it.</param>
/// <param name="Table">The table (or equivalent) in that system.</param>
/// <param name="Record">
/// The record read, as the ontology names it: the columns the entity's type declares as its record,
/// joined with <c>/</c> — or, where it declares none, the row's key.
/// </param>
public sealed record SourceRecord(string System, string Table, string Record)
{
    /// <summary>
    /// When saem read the record to state the value — the moment the value is as of, unless it was read from a
    /// copy (<see cref="AsOf"/>). Every source of an answer is read at the moment the lookup is asked, so this is
    /// the age of what the answer says; null where the record is named without having been read (an edge built
    /// ahead of time names the record it was built from).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ReadAt { get; init; }

    /// <summary>
    /// Where the record was read from a copy collected from the source: the time up to which that copy had caught up
    /// with it. The value is as of then, not as of <see cref="ReadAt"/>. Null when the source itself was read.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? AsOf { get; init; }

    /// <summary>
    /// Where the source cannot tell people apart and is declared visible to one group whole: that group, also when a declared service
    /// account asked. The record was read through the declared login, not the person's own, and every member of the group is shown
    /// the same — so it can be passed on among them. Where it is declared to service accounts only, the account that asked: no group
    /// of people is shown it. Null when the source was read as the person, and what it showed is theirs alone.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VisibleTo { get; init; }

    /// <summary>
    /// Where the table is a projection of documents kept elsewhere (a form's records), and that projection is
    /// not current: the value is what the projection holds, and the documents may say otherwise. Null when the
    /// table is no projection, or its projection is current.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SourceProjection? Projection { get; init; }
}

/// <summary>
/// How far a projected table falls short of the documents it is projected from — said only when it does.
/// On the wire each state travels by its camelCase name.
/// </summary>
public enum SourceProjection
{
    /// <summary>The documents have no projected table yet: nothing projected can be read.</summary>
    [JsonStringEnumMemberName("notProjected")]
    NotProjected,

    /// <summary>Documents, or their declaration, changed after the projection ran: rows may be missing or out of date.</summary>
    [JsonStringEnumMemberName("stale")]
    Stale,

    /// <summary>A rebuild of the projection failed, so nothing vouches for its rows.</summary>
    [JsonStringEnumMemberName("unverified")]
    Unverified,

    /// <summary>
    /// The projection is current but could not map everything it was given: some documents are in no row, or some
    /// values are in no column (the row is there and the column is empty). The table holds what could be projected,
    /// and the documents may say more. Said only of a current projection — a table already behind its documents says
    /// how, and that already covers it.
    /// </summary>
    [JsonStringEnumMemberName("incomplete")]
    Incomplete,
}

/// <summary>Who settles a pair an identity finds. On the wire each travels by its camelCase name.</summary>
public enum IdentityDecision
{
    /// <summary>The rule settles it: a pair it finds is one entity until a person says otherwise.</summary>
    [JsonStringEnumMemberName("automatic")]
    Automatic,

    /// <summary>A person settles it: a pair the rule finds is a candidate until someone confirms it.</summary>
    [JsonStringEnumMemberName("confirmed")]
    Confirmed,
}

/// <summary>One relation followed: from one entity to the next — or an identity crossed, from an entity to one the identity says is the same thing.</summary>
/// <param name="Relation">The relation, as the ontology declares it — its inverse's name, when it was walked backwards; or the identity's name, when one was crossed.</param>
/// <param name="From">The entity the relation was followed from.</param>
/// <param name="To">The entity it led to.</param>
public sealed record Hop(string Relation, EntityKey From, EntityKey To)
{
    /// <summary>
    /// The group whose materialized relations the hop was read from, when it was walked backwards; null
    /// when the hop followed a field read from the source. A relation walked backwards is answered from
    /// the edges built ahead of time for each of the person's groups, partition by partition and never
    /// merged, so the hop says which partition led to the entity.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Partition { get; init; }

    /// <summary>
    /// When <see cref="Partition"/>'s edges were read from the sources — the start of the pass that built
    /// them, or, where it read a copy of a source that was current only to an earlier time, that time; null when the hop followed a field, or the partition does not say. The entity the hop led to was
    /// read again as the person, so what is stated of it is current; what the time bounds is the walk: an
    /// entity that came to lead here after it has no edge yet, and is not among the answers.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? PartitionAsOf { get; init; }

    /// <summary>
    /// When the hop crossed an identity, who said the two are one thing: its rule (<see cref="IdentityDecision.Automatic"/> —
    /// and no person has said otherwise) or a person (<see cref="IdentityDecision.Confirmed"/>); null when the hop followed a
    /// relation. The grounds the pair was judged on are not stated.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IdentityDecision? Identity { get; init; }

    /// <summary>
    /// The row the person read at this hop, as the person: for a relation, the row that holds the field naming the
    /// entity at the other end — so it is the record of <see cref="From"/> when the relation was followed forwards, and of
    /// <see cref="To"/> when it was walked backwards; for an identity, the row of the entity crossed to. It is what the
    /// source showed this person a moment ago, never what an edge built ahead of time recorded: that may have changed since,
    /// and the person may no longer be allowed to open it. Null where a hop does not say.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SourceRecord? Source { get; init; }
}

/// <summary>
/// Why a lookup states nothing, and where its walk stopped. A source that enforces its own permissions
/// returns no rows both for what does not exist and for what the person may not see, and saem cannot
/// tell the two apart — so a refusal never says "does not exist".
/// </summary>
/// <param name="Reason">Why nothing is stated.</param>
/// <param name="AtHop">Where the walk stopped: 0 for the start entity, n for the n-th relation of the path.</param>
/// <param name="Relation">The relation being followed when the walk stopped; null at the start entity.</param>
/// <param name="System">
/// The source system that returned nothing — or, for a relation walked backwards, the one its entities stand on, and, where nothing
/// named a next entity (<see cref="RefusalReason.NothingToFollow"/>), the one whose records were read.
/// </param>
public sealed record Refusal(RefusalReason Reason, int AtHop, string? Relation, string System)
{
    /// <summary>
    /// Where the table the walk found nothing in is a projection of documents kept elsewhere and is behind
    /// them: what was not found there may be in documents not yet projected. Null otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SourceProjection? Projection { get; init; }

    /// <summary>
    /// Where what returned nothing is a copy collected from the source: the time up to which that copy had caught up
    /// with it. What came to the source after that was not looked at. Null when the source itself was asked.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? AsOf { get; init; }

    /// <summary>
    /// The fields the start's words were looked for in, where the start was named by what it is called and nothing this
    /// person may see carried them. Null otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? SoughtIn { get; init; }

    /// <summary>
    /// Where the system is declared visible to one group whole and this person read it as one of that group: that group — or the
    /// declared service account that asked, where no group is declared. Nothing
    /// was kept from them, so what was not found is not there — the one <see cref="RefusalReason.NoVisibleResult"/> that says so. Null
    /// wherever a row could be there and not be shown: a source with rules of its own, a person it is not declared to, a projection that is
    /// behind its documents.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VisibleTo { get; init; }

    /// <summary>
    /// What a refusal means, worded so it cannot be read as absence — unless it is one (<see cref="VisibleTo"/>) — nor as a
    /// source that did not answer. Carried in every refusal so a consumer that renders it has the words in hand.
    /// </summary>
    public string Statement => Reason switch
    {
        RefusalReason.NoVisibleResult when SoughtIn is not null =>
            $"This person was shown no rows whose {string.Join(" or ", SoughtIn)} holds the words of 'called' as they were given: standing together in that order and spacing, letter case aside. The same name spaced differently or with its words in another order does not match — asking again with other spacing, or with one word of it, may. {WhatIsMissing}",
        RefusalReason.NoVisibleResult =>
            AtHop == 0
                ? $"This person was shown no rows for the start as it was named. A key or a field's value names only what is spelled exactly so. {WhatIsMissing}"
                : $"This person was shown no rows. {WhatIsMissing}",
        RefusalReason.NoMaterializedPartition =>
            "This relation is answered from relations built ahead of time for the groups a person is in, and this person is in none that has them. Nothing is said about whether such entities exist.",
        RefusalReason.NoMaterializedEdge =>
            "This step is answered from what was built ahead of time for the groups a person is in, and none of those groups holds a link or a same-thing pairing that leads on from this entity. Either nothing does, or the groups' accounts cannot see it, or a group's copy is out of date or was never refreshed — the answer's partitions say which groups were asked and as of when (no time: never refreshed). Nothing is said about whether such entities exist.",
        RefusalReason.NothingToFollow =>
            "The records the walk had come to were read, and the field this relation is followed by holds nothing to follow in any of them, so no next entity is named and no source was asked for one. This is what the records say, not a question of what this person may see. The answer's 'stopped' names each record and field; one marked 'unread' there holds a value in its document that the table does not.",
        _ => throw new InvalidOperationException($"No statement for {Reason}."),
    };

    private string WhatIsMissing => VisibleTo is null
        ? "Whether no such rows exist or they are not visible to this person, saem cannot tell. No system failed: one that does not answer is an error, not a refusal."
        : "The system answered, and this person sees it whole, so nothing was kept from them: it holds no such rows.";
}

/// <summary>Why a lookup states nothing. On the wire each reason travels by its camelCase name.</summary>
public enum RefusalReason
{
    /// <summary>
    /// The start entity, or a relation on the path, returned no rows under the person's own access.
    /// Not "not found": the source may hold rows this person cannot see — unless <see cref="Refusal.VisibleTo"/> says it shows them all.
    /// </summary>
    [JsonStringEnumMemberName("noVisibleResult")]
    NoVisibleResult,

    /// <summary>
    /// The path walks a relation backwards, which is answered from the edges materialized for the
    /// person's groups, and the person is in no group the deployment keeps them for. <c>system</c> names
    /// the system the entities walked to stand on; nothing was read from it.
    /// </summary>
    [JsonStringEnumMemberName("noMaterializedPartition")]
    NoMaterializedPartition,

    /// <summary>
    /// The path walks a relation backwards (or crosses an identity), the person is in groups that keep edges for it, and
    /// none of those groups' copies holds one that leads to the entity. <c>system</c> names the system the entities walked
    /// to stand on; nothing was read from it, so this is not the source's silence. The answer's <c>partitions</c> name the
    /// groups that were asked with their <c>asOf</c> — empty for a copy that was never refreshed — so that state is told, not
    /// guessed; and no refusal says the entity does not exist.
    /// </summary>
    [JsonStringEnumMemberName("noMaterializedEdge")]
    NoMaterializedEdge,

    /// <summary>
    /// The person read every record the walk had come to, and the field the next relation is followed by holds nothing to
    /// follow in any of them. <c>system</c> names the system those records are in, and the answer's <c>stopped</c> names each:
    /// no source was asked for a next entity, so this is neither a source's silence nor a matter of access.
    /// </summary>
    [JsonStringEnumMemberName("nothingToFollow")]
    NothingToFollow,
}

/// <summary>
/// Why a lookup asked for over HTTP has no answer: the body of the HTTP error. It is not a refusal — a refusal is an answer
/// (<see cref="Refused"/>), and nothing is known here about what the sources hold.
/// </summary>
/// <param name="Reason">What went wrong, as a value to branch on.</param>
/// <param name="Message">The same for a person who reads it. It names no host and none of a source's own words.</param>
public sealed record LookupFailed(LookupFailure Reason, string Message)
{
    /// <summary>The source system that was being asked, by the ontology's name for it; null when none was.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? System { get; init; }

    /// <summary>The step of the path it was being asked for, 0 for the start; null when no source was being asked.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AtHop { get; init; }
}

/// <summary>Why a lookup has no answer. On the wire each travels by its camelCase name.</summary>
public enum LookupFailure
{
    /// <summary>The request is not a lookup the ontology can read: its shape, a name it does not declare, a value the field cannot hold.</summary>
    [JsonStringEnumMemberName("invalid")]
    Invalid,

    /// <summary>A step leads to more entities than one lookup may read; none of them was read. Start nearer, or narrow the path.</summary>
    [JsonStringEnumMemberName("tooBroad")]
    TooBroad,

    /// <summary>A source holds several rows for one key, so the declaration and the data disagree.</summary>
    [JsonStringEnumMemberName("ambiguousKey")]
    AmbiguousKey,

    /// <summary>The lookup cannot be run as this person here: the token names nobody, no login is set up for the source, or the server cannot record the call.</summary>
    [JsonStringEnumMemberName("unavailable")]
    Unavailable,

    /// <summary>The lookup took longer than the server allows and was stopped.</summary>
    [JsonStringEnumMemberName("deadline")]
    Deadline,

    /// <summary>The source system did not answer.</summary>
    [JsonStringEnumMemberName("source")]
    Source,

    /// <summary>The relations kept for one of the person's groups could not be read.</summary>
    [JsonStringEnumMemberName("materializedRelations")]
    MaterializedRelations,

    /// <summary>The lookup failed while no source was being read.</summary>
    [JsonStringEnumMemberName("internal")]
    Internal,
}
