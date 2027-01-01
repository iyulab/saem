using Saem.Contracts;
using Saem.Materialization.Cli;
using Saem.Ontology;
using Saem.Query;
using Xunit;

namespace Saem.Materialization.Tests;

/// <summary><c>saem-materialize draft</c>: a first ontology file from what a source says it holds.</summary>
public sealed class DraftRunTests
{
    private static readonly DescribedTable Stocks = new("Stocks", ["Code"],
    [
        new("Code", ColumnHolds.Text), new("OnHand", ColumnHolds.Number), new("CheckedAt", ColumnHolds.Date), new("Picture", ColumnHolds.Other),
    ]);

    [Fact]
    public async Task A_table_becomes_a_type_with_its_key_its_columns_and_what_they_hold()
    {
        var (draft, said) = await DraftOf(new Described(Stocks), null);

        var type = Assert.Single(draft.EntityTypes.Values);
        Assert.Equal(("Stocks", "app", "Stocks", "Code"), (type.Name, type.System, type.Table, Assert.Single(type.Key!)));
        Assert.Equal([("checkedAt", "CheckedAt"), ("code", "Code"), ("onHand", "OnHand")], type.Fields.Select(f => (f.Key, f.Value)).Order());
        Assert.Equal([("checkedAt", FieldKind.Date), ("onHand", FieldKind.Number)], type.Kinds!.Select(k => (k.Key, k.Value)).Order());
        Assert.Contains("left out Picture", said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_draft_is_a_file_the_catalog_reads_back()
    {
        var (draft, _) = await DraftOf(new Described(Stocks, new("Lines", ["Order", "No"], [new("Order", ColumnHolds.Text), new("No", ColumnHolds.Number)])), null);

        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, OntologyFile.ToIndentedJson([.. draft.EntityTypes.Values]), TestContext.Current.CancellationToken);
            Assert.Equal(draft.Version, (await new FileOntologyCatalog(path).GetAsync(TestContext.Current.CancellationToken)).Version);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task A_table_without_a_key_is_left_out_and_said()
    {
        var (draft, said) = await DraftOf(new Described(Stocks, new("Totals", [], [new("Sum", ColumnHolds.Number)])), null);

        Assert.Equal(["Stocks"], draft.EntityTypes.Keys);
        Assert.Contains("left out Totals", said, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("no", "No")]
    [InlineData("No", "no")]
    public async Task Columns_that_differ_by_case_alone_keep_their_spelling(string first, string second)
    {
        var (draft, _) = await DraftOf(new Described(new DescribedTable("T", [first], [new(first, ColumnHolds.Text), new(second, ColumnHolds.Text)])), null);

        Assert.Equal(["No", "no"], draft.EntityTypes["T"].Fields.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Only_the_tables_named_are_described_where_the_source_lists_none()
    {
        var source = new Described(Stocks) { Lists = false };

        Assert.Equal(["Stocks"], (await DraftOf(source, ["Stocks"])).Draft.EntityTypes.Keys);
        Assert.Contains("--tables", (await Assert.ThrowsAsync<MaterializeUsageException>(() => DraftOf(source, null))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_source_that_does_not_say_what_it_holds_and_a_system_that_is_not_there_are_refused()
    {
        var silent = new Dictionary<string, SourceOpener> { ["mes"] = _ => ValueTask.FromResult<ISourceSession>(new Silent()) };

        Assert.Contains("'mes'", (await Assert.ThrowsAsync<MaterializeUsageException>(() => DraftRun.RunAsync(silent, "mes", null, TextWriter.Null, TestContext.Current.CancellationToken))).Message, StringComparison.Ordinal);
        Assert.Contains("mes", (await Assert.ThrowsAsync<MaterializeUsageException>(() => DraftRun.RunAsync(silent, "app", null, TextWriter.Null, TestContext.Current.CancellationToken))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_command_line_names_the_sources_the_system_and_the_file()
    {
        var (sources, system, file, tables) = DraftRun.Parse(["--sources", "s.json", "--system", "app", "--out", "o.json", "--tables", "A, B"]);

        Assert.Equal(("s.json", "app", "o.json"), (sources, system, file));
        Assert.Equal(["A", "B"], tables);
        Assert.Throws<MaterializeUsageException>(() => DraftRun.Parse(["--sources", "s.json", "--system", "app"]));
        Assert.Throws<MaterializeUsageException>(() => DraftRun.Parse(["--sources", "s.json", "--sources", "t.json", "--system", "app", "--out", "o.json"]));
    }

    private static async Task<(Ontology.Ontology Draft, string Said)> DraftOf(Described source, IReadOnlyList<string>? tables)
    {
        var said = new StringWriter();
        var openers = new Dictionary<string, SourceOpener> { ["app"] = _ => ValueTask.FromResult<ISourceSession>(source) };
        return (await DraftRun.RunAsync(openers, "app", tables, said, TestContext.Current.CancellationToken), said.ToString());
    }

    private class Silent : ISourceSession
    {
        public ValueTask<IReadOnlyList<SourceRow>> ReadAsync(string table, KeyParts keyColumns, KeyParts key, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<SourceRow>> FindAsync(string table, KeyParts keyColumns, KeyParts compared, KeyParts value, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<SourceRow> ScanAsync(string table, KeyParts keyColumns, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Described(params DescribedTable[] tables) : Silent, ISelfDescribingSource
    {
        public bool Lists { get; init; } = true;

        public ValueTask<IReadOnlyList<string>?> ListTablesAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<string>?>(Lists ? [.. tables.Select(t => t.Name)] : null);

        public ValueTask<DescribedTable> DescribeTableAsync(string table, CancellationToken cancellationToken = default) => ValueTask.FromResult(tables.Single(t => t.Name == table));
    }
}
