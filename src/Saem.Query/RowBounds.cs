using Saem.Contracts;

namespace Saem.Query;

/// <summary>
/// A fence around the rows a condition may be met by, drawn so that a source can leave out what is outside it. It decides nothing:
/// every row that comes is still tested by saem. So a source may give more than what is inside, and never less.
/// </summary>
public abstract record RowBounds
{
    private RowBounds()
    {
    }

    /// <summary>The column holds <paramref name="Text"/>, to the letter.</summary>
    public sealed record Same(string Column, string Text) : RowBounds;

    /// <summary>The column holds a number from <paramref name="From"/> to <paramref name="To"/>, both included, or something that is no number; null is no bound.</summary>
    public sealed record Numbers(string Column, decimal? From, decimal? To) : RowBounds;

    /// <summary>
    /// The column holds a date, or a moment that whoever wrote it wrote on a day, from <paramref name="From"/> to <paramref name="To"/>, both included, or something
    /// that is no date; null is no bound. A moment kept as a point in time is written on one day or the next, by the offset it was written with.
    /// </summary>
    public sealed record Days(string Column, DateOnly? From, DateOnly? To) : RowBounds;

    /// <summary>The column holds nothing.</summary>
    public sealed record Empty(string Column) : RowBounds;

    /// <summary>The row is inside every one of <paramref name="Parts"/>.</summary>
    public sealed record All(IReadOnlyList<RowBounds> Parts) : RowBounds;

    /// <summary>The row is inside at least one of <paramref name="Parts"/>.</summary>
    public sealed record Any(IReadOnlyList<RowBounds> Parts) : RowBounds;
}

/// <summary>A session whose source can leave out the rows outside a fence, so that a listing with a condition need not bring a whole table.</summary>
public interface INarrowedSource
{
    /// <summary>
    /// As <see cref="ISourceSession.ScanAsync"/>, every row inside <paramref name="within"/> and, where the source cannot tell or cannot
    /// be asked, others too — all of them, if need be.
    /// </summary>
    IAsyncEnumerable<SourceRow> ScanWithinAsync(
        string table,
        KeyParts keyColumns,
        IReadOnlyList<string> columns,
        RowBounds within,
        CancellationToken cancellationToken = default);
}
