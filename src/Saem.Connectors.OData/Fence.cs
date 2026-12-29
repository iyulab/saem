using System.Globalization;
using Saem.Query;
using SourceConnector;

namespace Saem.Connectors.OData;

/// <summary>
/// Writes a fence as a filter the service compares. A service's own comparing is trusted for one thing only: that nothing inside is left
/// out. So bounds are drawn wider than asked where numbers are rounded or a day depends on an offset, text is bounded rather than
/// asked for (a read for a value ends where the service says it does; one with a bound goes on until a page is empty), and a column whose type
/// does not promise that is not compared at all.
/// </summary>
internal static class Fence
{
    /// <summary>Outside of these a service's own numbers or dates may end, and a bound would be refused.</summary>
    private const decimal Farthest = int.MaxValue;
    private static readonly DateOnly Earliest = new(1900, 1, 1);
    private static readonly DateOnly Latest = new(9000, 1, 1);

    /// <summary>The filter for <paramref name="within"/> on <paramref name="set"/>; null when the service cannot be asked to leave anything out.</summary>
    public static SourceFilter? Of(RowBounds within, SourceSet set)
    {
        switch (within)
        {
            case RowBounds.All all:
                return Every([.. all.Parts.Select(p => Of(p, set))]);
            case RowBounds.Any any:
                var ways = any.Parts.Select(p => Of(p, set)).ToList();
                return ways.Contains(null) ? null : SourceFilter.Any([.. ways.OfType<SourceFilter>()]);
            case RowBounds.Empty(var column) when set.Columns.ContainsKey(column):
                return SourceCondition.Empty(column);
            case RowBounds.Same(var column, var text) when set.Columns.TryGetValue(column, out var held):
                return held.Type == SourceType.Text ? Every([SourceCondition.AtLeast(column, text), SourceCondition.AtMost(column, text)])
                    : held.Type == SourceType.WholeNumber && int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole) ? Between(column, whole, whole)
                    : null;
            // A binary fraction may hold what is no number at all, which is outside of every bound the service knows.
            case RowBounds.Numbers(var column, var from, var to) when set.Columns.TryGetValue(column, out var held)
                && (held.Type == SourceType.WholeNumber || held is { Type: SourceType.Number, DeclaredType: "Edm.Decimal" }):
                return Between(column, from is { } low ? decimal.Floor(low) : null, to is { } high ? decimal.Ceiling(high) : null);
            case RowBounds.Days(var column, var from, var to) when set.Columns.TryGetValue(column, out var held) && held.Type is SourceType.Date or SourceType.Timestamp:
                var (first, last) = (Known(from), Known(to));
                return held.Type == SourceType.Date
                    ? Every([first is { } f ? SourceCondition.AtLeast(column, Written(f)) : null, last is { } l ? SourceCondition.AtMost(column, Written(l)) : null])
                    : Every([first is { } begin ? SourceCondition.AtLeast(column, Midnight(begin.AddDays(-1))) : null, last is { } end ? SourceCondition.Less(column, Midnight(end.AddDays(2))) : null]);
            default:
                return null;
        }
    }

    private static SourceFilter? Every(SourceFilter?[] parts) =>
        parts.OfType<SourceFilter>().ToList() is { Count: > 0 } known ? known.Count == 1 ? known[0] : SourceFilter.All([.. known]) : null;

    private static SourceFilter? Between(string column, decimal? from, decimal? to) => Every([
        from is { } low && Math.Abs(low) < Farthest ? SourceCondition.AtLeast(column, low.ToString("0", CultureInfo.InvariantCulture)) : null,
        to is { } high && Math.Abs(high) < Farthest ? SourceCondition.AtMost(column, high.ToString("0", CultureInfo.InvariantCulture)) : null,
    ]);

    private static DateOnly? Known(DateOnly? day) => day is { } d && d >= Earliest && d <= Latest ? d : null;

    private static string Written(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateTimeOffset Midnight(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
}
