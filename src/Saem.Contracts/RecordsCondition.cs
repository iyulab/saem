using System.Text.Json;
using System.Text.Json.Serialization;

namespace Saem.Contracts;

/// <summary>How a condition compares what a record holds with the value it gives. On the wire each travels by its camelCase name.</summary>
public enum Comparison
{
    /// <summary>The field holds the value.</summary>
    [JsonStringEnumMemberName("equal")]
    Equal,

    /// <summary>The field holds another value. An empty field holds none, so it does not meet this.</summary>
    [JsonStringEnumMemberName("notEqual")]
    NotEqual,

    /// <summary>The number is smaller, or the date earlier.</summary>
    [JsonStringEnumMemberName("less")]
    Less,

    /// <summary>The number is no greater, or the date no later.</summary>
    [JsonStringEnumMemberName("atMost")]
    AtMost,

    /// <summary>The number is greater, or the date later.</summary>
    [JsonStringEnumMemberName("greater")]
    Greater,

    /// <summary>The number is no smaller, or the date no earlier.</summary>
    [JsonStringEnumMemberName("atLeast")]
    AtLeast,

    /// <summary>The field holds nothing; no value is given.</summary>
    [JsonStringEnumMemberName("empty")]
    Empty,

    /// <summary>The field holds something; no value is given.</summary>
    [JsonStringEnumMemberName("notEmpty")]
    NotEmpty,
}

/// <summary>
/// Which records a listing holds: one comparison of one field (<see cref="Field"/>, <see cref="Is"/>, <see cref="Value"/>), or several
/// conditions that all (<see cref="All"/>) or of which any (<see cref="Any"/>) must be met. Exactly one of the three.
/// </summary>
/// <remarks>
/// A field and a value alone, with nothing around them, are compared by the source, as a lookup's start is. Every other condition is decided by
/// saem on the value the source gave, the same way whatever the source: a field declared <c>number</c> as a number, one
/// declared <c>date</c> as a date, any other as its text, to the letter.
/// </remarks>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecordsCondition
{
    /// <summary>The field compared, as the entity type declares it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Field { get; init; }

    /// <summary>How it is compared; omitted, <see cref="Comparison.Equal"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Comparison? Is { get; init; }

    /// <summary>The value, as text. A date is <c>2026-03-01</c> — the whole day, as the record writes its date — or a moment in ISO 8601.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Value { get; init; }

    /// <summary>Conditions that must all be met.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RecordsCondition>? All { get; init; }

    /// <summary>Conditions of which one must be met.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RecordsCondition>? Any { get; init; }

    /// <summary>The field that holds the value.</summary>
    public static RecordsCondition Holds(string field, string value) => new() { Field = field, Value = value };

    /// <summary>Whether this is a field and a value alone, which the source compares.</summary>
    [JsonIgnore]
    public bool IsMatch => Field is not null && Is is null;

    /// <summary>This condition and every one inside it.</summary>
    public IEnumerable<RecordsCondition> Every() => (All ?? Any ?? []).SelectMany(c => c.Every()).Prepend(this);
}
