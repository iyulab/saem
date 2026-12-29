using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Saem.Contracts;
using Saem.Ontology;

namespace Saem.Query;

/// <summary>
/// Decides whether a record meets a listing's condition, on the values its source gave — in one way for every source, since sources
/// differ in how they order text, read dates and compare what is empty. A value that cannot be compared (a date
/// field that holds no date, a value the projection could not put in the table) is neither met nor unmet: the answer is then not known, unless the
/// rest of the condition settles it.
/// </summary>
internal sealed partial class ConditionTest
{
    private readonly RecordsCondition _condition;
    private readonly EntityTypeDeclaration _type;

    /// <summary>Creates the test, or says what the condition has wrong for <paramref name="type"/>; its fields are declared ones.</summary>
    /// <exception cref="UnknownTermException">A comparison the field's declared kind does not allow, or a value that is not of that kind.</exception>
    public ConditionTest(RecordsCondition condition, EntityTypeDeclaration type)
    {
        _condition = condition;
        _type = type;
        var problems = new List<string>();
        foreach (var c in condition.Every().Where(c => c.Field is not null))
        {
            var kind = KindOf(c.Field!);
            if (c.Is is Comparison.Less or Comparison.AtMost or Comparison.Greater or Comparison.AtLeast && kind is not (FieldKind.Number or FieldKind.Date))
            {
                problems.Add($"'{c.Field}' is not declared a number or a date (kinds), so nothing is before or after it; it can be equal, notEqual, empty or notEmpty.");
            }
            else if (c.Value is { } value && (kind is FieldKind.Number && Number(value) is null || kind is FieldKind.Date && Moment.Read(value) is null))
            {
                problems.Add($"The value given for '{c.Field}' is not a {(kind is FieldKind.Number ? "number" : "date (2026-03-01, or a moment in ISO 8601)")}.");
            }
        }

        if (problems.Count > 0)
        {
            throw new UnknownTermException([.. problems.Distinct(StringComparer.Ordinal)]);
        }
    }

    /// <summary>
    /// Whether the condition is met by the record whose fields <paramref name="valueOf"/> gives — null for a field whose value is not known. Null when it cannot be
    /// told, with the fields that keep it from being told in <paramref name="undecided"/>.
    /// </summary>
    public bool? Meets(Func<string, JsonElement?> valueOf, out IReadOnlyList<string> undecided)
    {
        var untold = new List<string>();
        var met = Meets(_condition, valueOf, untold);
        undecided = met is null ? [.. untold.Distinct(StringComparer.Ordinal)] : [];
        return met;
    }

    /// <summary>
    /// A fence no record that meets the condition, or of which it cannot be told, is outside of; null when the condition gives none. It is drawn wide where a
    /// source's own comparing may differ from this one.
    /// </summary>
    public RowBounds? Bounds() => Bounds(_condition);

    private RowBounds? Bounds(RecordsCondition condition)
    {
        if (condition.Field is { } field)
        {
            return Bounds(_type.Fields[field], KindOf(field), condition.Is ?? Comparison.Equal, condition.Value);
        }

        // Of several that must all be met, any one fences; of alternatives, only all of them together do.
        var parts = (condition.All ?? condition.Any)!.Select(Bounds).ToList();
        var known = parts.OfType<RowBounds>().ToList();
        return condition.Any is not null ? known.Count == parts.Count ? new RowBounds.Any(known) : null
            : known.Count > 0 ? new RowBounds.All(known) : null;
    }

    private static RowBounds? Bounds(string column, FieldKind? kind, Comparison comparison, string? asked)
    {
        if (comparison is Comparison.Empty)
        {
            return new RowBounds.Empty(column);
        }

        if (comparison is Comparison.NotEqual or Comparison.NotEmpty)
        {
            return null;
        }

        var (below, above) = (comparison is not (Comparison.Less or Comparison.AtMost), comparison is not (Comparison.Greater or Comparison.AtLeast));
        switch (kind)
        {
            case FieldKind.Number:
                var number = Number(asked!)!.Value;
                return new RowBounds.Numbers(column, below ? number : null, above ? number : null);
            case FieldKind.Date:
                // Of a moment without an offset no moment with one can be told, so it fences nothing.
                return Moment.Read(asked!)!.Value.WrittenOn() is var (first, last)
                    ? new RowBounds.Days(column, below ? first : null, above ? last : null)
                    : null;
            default:
                return new RowBounds.Same(column, asked!);
        }
    }

    private bool? Meets(RecordsCondition condition, Func<string, JsonElement?> valueOf, List<string> untold)
    {
        if (condition.Field is { } field)
        {
            var met = valueOf(field) is { } value ? Compare(field, condition.Is ?? Comparison.Equal, value, condition.Value) : null;
            if (met is null)
            {
                untold.Add(field);
            }

            return met;
        }

        // One that settles it settles it, whatever cannot be told beside it.
        var settling = condition.Any is not null;
        var parts = (condition.All ?? condition.Any)!.Select(c => Meets(c, valueOf, untold)).ToList();
        return parts.Contains(settling) ? settling : parts.Contains(null) ? null : !settling;
    }

    private bool? Compare(string field, Comparison comparison, JsonElement held, string? asked)
    {
        var empty = LookupWalk.IsEmpty(held);
        if (comparison is Comparison.Empty or Comparison.NotEmpty)
        {
            return empty == (comparison is Comparison.Empty);
        }

        if (empty)
        {
            return false;
        }

        var text = held.ValueKind == JsonValueKind.String ? held.GetString()! : held.GetRawText();
        var order = KindOf(field) switch
        {
            FieldKind.Number => Number(text) is { } number ? number.CompareTo(Number(asked!)!.Value) : (int?)null,
            FieldKind.Date => Moment.Read(text)?.CompareTo(Moment.Read(asked!)!.Value),
            _ => string.Equals(text, asked, StringComparison.Ordinal) ? 0 : 1,
        };
        return order is not { } o ? null : comparison switch
        {
            Comparison.Equal => o == 0,
            Comparison.NotEqual => o != 0,
            Comparison.Less => o < 0,
            Comparison.AtMost => o <= 0,
            Comparison.Greater => o > 0,
            _ => o >= 0,
        };
    }

    private FieldKind? KindOf(string field) => _type.Kinds?.TryGetValue(field, out var kind) == true ? kind : null;

    private static decimal? Number(string text) =>
        decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>A date, or a moment with or without the offset it was written with.</summary>
    private readonly partial record struct Moment(DateTime Written, TimeSpan? Offset, bool WholeDay)
    {
        public static Moment? Read(string text)
        {
            if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                return new Moment(day.ToDateTime(TimeOnly.MinValue), null, WholeDay: true);
            }

            if (!Iso().IsMatch(text) || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var moment))
            {
                return null;
            }

            return new Moment(moment.DateTime, WithOffset().IsMatch(text) ? moment.Offset : null, WholeDay: false);
        }

        /// <summary>
        /// The order of the two; null when it is not known. A day is compared with the day the other was written on, wherever that was;
        /// two moments by the clock both were read off, which a moment with an offset and one without do not share.
        /// </summary>
        public int? CompareTo(Moment other) =>
            WholeDay || other.WholeDay ? Written.Date.CompareTo(other.Written.Date)
            : Offset is { } mine && other.Offset is { } its ? (Written - mine).CompareTo(other.Written - its)
            : Offset is null && other.Offset is null ? Written.CompareTo(other.Written)
            : null;

        /// <summary>The days on which what falls at this day or moment may have been written, wherever that was; null when that is not known.</summary>
        public (DateOnly First, DateOnly Last)? WrittenOn()
        {
            var day = DateOnly.FromDateTime(Offset is { } offset ? Written - offset : Written);
            return WholeDay ? (day, day) : Offset is not null ? (day.AddDays(-1), day.AddDays(1)) : null;
        }

        [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}", RegexOptions.CultureInvariant)]
        private static partial Regex Iso();

        [GeneratedRegex(@"(Z|[+-]\d{2}(:?\d{2})?)$", RegexOptions.CultureInvariant)]
        private static partial Regex WithOffset();
    }
}
