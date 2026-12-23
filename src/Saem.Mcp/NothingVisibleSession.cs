using System.Runtime.CompilerServices;
using Saem.Contracts;
using Saem.Query;

namespace Saem.Mcp;

/// <summary>
/// What a declared source (<see cref="SourceOptions.Declared"/>) shows a person outside the group it is declared for:
/// nothing — no row, by key, by field or whole. Nothing is read from the source. A lookup that reaches it is refused as one
/// is when a source shows a person no row of theirs, which says no more than that.
/// </summary>
internal sealed class NothingVisibleSession : ISourceSession, ISearchedSource
{
    private static readonly NothingVisibleSession Instance = new();

    /// <summary>Opens the session; there is nothing to open.</summary>
    public static SourceOpener Open { get; } = _ => ValueTask.FromResult<ISourceSession>(Instance);

    public ValueTask<IReadOnlyList<SourceRow>> ReadAsync(string table, KeyParts keyColumns, KeyParts key, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<SourceRow>>([]);

    public ValueTask<IReadOnlyList<SourceRow>> FindAsync(string table, KeyParts keyColumns, KeyParts compared, KeyParts value, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<SourceRow>>([]);

    public ValueTask<IReadOnlyList<SourceRow>> SearchAsync(string table, KeyParts keyColumns, string column, string words, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<SourceRow>>([]);

    public async IAsyncEnumerable<SourceRow> ScanAsync(string table, KeyParts keyColumns, IReadOnlyList<string> columns, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield break;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
