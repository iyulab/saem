using System.Text.Json;
using System.Text.Json.Serialization;

namespace Saem.Contracts;

/// <summary>
/// A listing: every record of one declared entity type the person can see, with the named fields. It is for an application
/// that counts, compares or shows records itself, where a lookup is for one entity and what it leads to. saem adds nothing up: what
/// comes back is the records.
/// </summary>
/// <param name="Type">The entity type, as the ontology declares it.</param>
/// <param name="Read">The fields to read of each record; none reads the keys alone.</param>
/// <remarks>Read strictly, as a <see cref="LookupCall"/> is: a member it does not declare is an error, not an input read as if it were absent.</remarks>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecordsCall(string Type, IReadOnlyList<string> Read)
{
    /// <summary>Only the records that meet this; null for all of them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecordsCondition? Where { get; init; }
}

/// <summary>
/// One line of a listing. A listing is sent as it is read, one JSON object to a line: a <see cref="RecordsStart"/>, a
/// <see cref="ListedRecord"/> for each record, and last either <see cref="RecordsEnd"/> or <see cref="RecordsFailed"/>. Only a listing that
/// closes with <see cref="RecordsEnd"/> is whole: one that failed, or that stops without either, is a part, and a
/// number counted from a part is wrong. On the wire the case is named in <c>kind</c>.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(RecordsStart), "start")]
[JsonDerivedType(typeof(ListedRecord), "record")]
[JsonDerivedType(typeof(RecordsEnd), "end")]
[JsonDerivedType(typeof(RecordsFailed), "failed")]
public abstract record RecordsLine
{
    private protected RecordsLine()
    {
    }
}

/// <summary>What holds for every record of the listing: where they stand, whose view it is, and when it was read.</summary>
/// <param name="Type">The entity type listed.</param>
/// <param name="System">The source system the records stand on.</param>
/// <param name="Table">The table they were read from; with each record's <see cref="ListedRecord.Record"/>, the source of every value.</param>
/// <param name="ReadAt">When the reading began.</param>
public sealed record RecordsStart(string Type, string System, string Table, DateTimeOffset ReadAt) : RecordsLine
{
    /// <summary>Whose view the listing is: the source was read as this person, so it holds the records they can see and says nothing of others.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Viewer? AnsweredFor { get; init; }

    /// <summary>The version of the ontology the listing was read by.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CatalogVersion { get; init; }

    /// <summary>
    /// Who the system is declared visible to whole, when the listing was read as one of them: the group — or, where it is declared to
    /// service accounts only, the account that asked. The listing is then every record the system holds. Null where the source decides record by record — there may be records this person is not shown.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VisibleTo { get; init; }

    /// <summary>How far the table is behind the documents it is projected from; null when it is no projection, or a current one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SourceProjection? Projection { get; init; }
}

/// <summary>A record of the listing.</summary>
/// <param name="Key">The entity's key in its source system.</param>
/// <param name="Fields">The asked fields, each as the source holds it; <see cref="JsonValueKind.Null"/> for an empty one. What a code means and what a number is counted in are the ontology's to say.</param>
public sealed record ListedRecord(KeyParts Key, IReadOnlyDictionary<string, JsonElement> Fields) : RecordsLine
{
    /// <summary>The source record the values were read from, where the type declares columns that cite it; null when the key does.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Record { get; init; }

    /// <summary>
    /// The fields that kept the listing's condition from being decided for this record — one whose value could not be compared, or is
    /// not known. The record may or may not be one asked for: a count says so, or leaves it to a person. Null when the condition is met.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Undecided { get; init; }

    /// <summary>
    /// The asked fields that are not empty though no value is given: the document <see cref="Record"/> cites holds one the projection
    /// could not put in the table. They are not among <see cref="Fields"/>. Null when there is none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Unread { get; init; }
}

/// <summary>The listing is whole.</summary>
/// <param name="Records">How many records it holds — to check that none was lost on the way.</param>
public sealed record RecordsEnd(int Records) : RecordsLine
{
    /// <summary>Up to when the listing is current, where the source is a copy collected from another system; null for a source read itself.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? AsOf { get; init; }
}

/// <summary>The listing broke off: what came before this line is a part of it, and not to be counted.</summary>
/// <param name="Reason">What stopped it.</param>
/// <param name="Message">The same in words.</param>
public sealed record RecordsFailed(RecordsFailure Reason, string Message) : RecordsLine;

/// <summary>Why a listing was not given, or broke off.</summary>
public enum RecordsFailure
{
    /// <summary>The request is not a listing the ontology can read: a type or field it does not declare, a value the field cannot hold.</summary>
    [JsonStringEnumMemberName("invalid")]
    Invalid,

    /// <summary>The type has more records than one listing may hold.</summary>
    [JsonStringEnumMemberName("tooMany")]
    TooMany,

    /// <summary>As many listings as the server reads at once are being read; ask again shortly.</summary>
    [JsonStringEnumMemberName("busy")]
    Busy,

    /// <summary>The source system did not answer.</summary>
    [JsonStringEnumMemberName("source")]
    Source,

    /// <summary>The listing was not read in the time one may take.</summary>
    [JsonStringEnumMemberName("deadline")]
    Deadline,

    /// <summary>The source holds two records for one key: the declaration and the data disagree.</summary>
    [JsonStringEnumMemberName("ambiguousKey")]
    AmbiguousKey,

    /// <summary>The server cannot serve the listing as it is set up: no login for the source, or no record being kept of who reads.</summary>
    [JsonStringEnumMemberName("unavailable")]
    Unavailable,
}
