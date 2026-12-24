using System.Text.Json;
using Saem.Contracts;
using Saem.Ontology;
using Xunit;

namespace Saem.Query.Tests;

/// <summary>What a listing says of each record and of itself, beyond the rows.</summary>
public class RecordsReaderTests
{
    private static readonly DateTimeOffset CopiedAt = new(2026, 12, 1, 3, 0, 0, TimeSpan.Zero);

    private static readonly EntityTypeDeclaration Inspection =
        new("Inspection", "forms", "inspections", "no", new Dictionary<string, string> { ["finding"] = "finding_col", ["score"] = "score_col" }, ["doc"]);

    private static SourceRow Row(string no, string? finding, int? score, string doc) => new(no, new Dictionary<string, JsonElement>
    {
        ["finding_col"] = JsonSerializer.SerializeToElement(finding),
        ["score_col"] = JsonSerializer.SerializeToElement(score),
        ["doc"] = JsonSerializer.SerializeToElement(doc),
    });

    private static async Task<List<RecordsLine>> ListAsync(IProjectionStates? projections, string? group, params SourceRow[] rows)
    {
        var reader = new RecordsReader(new Fixed(Ontology.Ontology.Create([Inspection])), projections: projections);
        var sessions = new PersonSessions(
            new Dictionary<string, SourceOpener> { ["forms"] = _ => ValueTask.FromResult<ISourceSession>(new Copy(rows)) },
            group is null ? null : new Dictionary<string, string> { ["forms"] = group });
        return await reader.ReadAsync(new RecordsCall("Inspection", ["finding", "score", "score"]), sessions, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>A field the projection could not put in the table is named, not given as empty: an application would count it among the empty ones.</summary>
    [Fact]
    public async Task A_value_the_projection_left_out_is_unread_and_an_empty_one_is_null()
    {
        var lines = await ListAsync(new Skipping(), null, Row("1", "scratch", null, "doc-a"), Row("2", null, null, "doc-b"));

        Assert.Equal(SourceProjection.Stale, Assert.IsType<RecordsStart>(lines[0]).Projection);
        var (first, second) = (Assert.IsType<ListedRecord>(lines[1]), Assert.IsType<ListedRecord>(lines[2]));
        Assert.Equal(("doc-a", "doc-b"), (first.Record, second.Record));
        Assert.Equal(["score"], first.Unread);
        Assert.Equal(["finding"], first.Fields.Keys);
        Assert.Null(second.Unread);
        Assert.Equal([JsonValueKind.Null, JsonValueKind.Null], second.Fields.Values.Select(v => v.ValueKind));
    }

    [Fact]
    public async Task A_copy_is_listed_with_the_time_it_is_current_up_to_and_a_whole_view_with_its_group()
    {
        var lines = await ListAsync(null, "plant", Row("1", "scratch", 3, "doc-a"));

        Assert.Equal("plant", Assert.IsType<RecordsStart>(lines[0]).VisibleTo);
        Assert.Equal((1, CopiedAt), (Assert.IsType<RecordsEnd>(lines[^1]).Records, Assert.IsType<RecordsEnd>(lines[^1]).AsOf));
    }

    private sealed class Fixed(Ontology.Ontology ontology) : IOntologyCatalog
    {
        public ValueTask<Ontology.Ontology> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(ontology);
    }

    private sealed class Skipping : IProjectionStates
    {
        public ValueTask<TableProjection> StateOfAsync(string system, string table, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new TableProjection(SourceProjection.Stale, new SkippedFields([("doc-a", "score_col")])));
    }

    private sealed class Copy(SourceRow[] rows) : ISourceSession, ICopiedSource
    {
        public DateTimeOffset? AsOf(string table) => CopiedAt;

        public ValueTask<IReadOnlyList<SourceRow>> ReadAsync(string table, KeyParts keyColumns, KeyParts key, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<SourceRow>> FindAsync(string table, KeyParts keyColumns, KeyParts compared, KeyParts value, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<SourceRow> ScanAsync(string table, KeyParts keyColumns, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) => rows.ToAsyncEnumerable();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
