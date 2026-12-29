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

    private static readonly EntityTypeDeclaration Job = new("Job", "forms", "jobs", "no", new Dictionary<string, string> { ["state"] = "state", ["done"] = "done", ["hours"] = "hours" })
    {
        Kinds = new Dictionary<string, FieldKind> { ["done"] = FieldKind.Date, ["hours"] = FieldKind.Number },
    };

    private static SourceRow Done(string no, object? done, object? hours = null, string state = "D") => new(no, new Dictionary<string, JsonElement>
    {
        ["state"] = JsonSerializer.SerializeToElement(state),
        ["done"] = JsonSerializer.SerializeToElement(done),
        ["hours"] = JsonSerializer.SerializeToElement(hours),
    });

    private static async Task<List<ListedRecord>> JobsAsync(RecordsCondition where, int max, params SourceRow[] rows)
    {
        var reader = new RecordsReader(new Fixed(Ontology.Ontology.Create([Job])), maxRecords: max);
        var sessions = new PersonSessions(new Dictionary<string, SourceOpener> { ["forms"] = _ => ValueTask.FromResult<ISourceSession>(new Copy(rows)) }, null);
        return [.. (await reader.ReadAsync(new RecordsCall("Job", []) { Where = where }, sessions, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken)).OfType<ListedRecord>()];
    }

    private static RecordsCondition Is(string field, Comparison comparison, string? value = null) => new() { Field = field, Is = comparison, Value = value };

    /// <summary>A period, of dates however each record writes them: the day a record names is the day it falls on, and an empty date is in no period.</summary>
    [Fact]
    public async Task A_period_holds_the_records_whose_day_is_in_it()
    {
        SourceRow[] rows = [Done("1", "2026-02-28T23:59:59"), Done("2", "2026-03-01"), Done("3", "2026-03-31T23:30:00+09:00"), Done("4", "2026-04-01T00:00:00Z"), Done("5", null), Done("6", "2026-03-15 08:00:00", state: "R")];

        var march = await JobsAsync(new() { All = [Is("done", Comparison.AtLeast, "2026-03-01"), Is("done", Comparison.AtMost, "2026-03-31"), Is("state", Comparison.Equal, "D")] }, 2, rows);
        var openOrRecent = await JobsAsync(new() { Any = [Is("done", Comparison.Empty), Is("done", Comparison.AtLeast, "2026-04-01")] }, 100, rows);

        Assert.Equal(["2", "3"], march.Select(r => r.Key.Text));
        Assert.All(march, r => Assert.Empty(r.Fields));
        Assert.Equal(["4", "5"], openOrRecent.Select(r => r.Key.Text));
    }

    [Theory]
    [InlineData(Comparison.Equal, "10", "3,4")]
    [InlineData(Comparison.NotEqual, "10", "1,2")]
    [InlineData(Comparison.Less, "10", "1,2")]
    [InlineData(Comparison.AtMost, "9.5", "1,2")]
    [InlineData(Comparison.Greater, "9", "2,3,4")]
    [InlineData(Comparison.AtLeast, "1e1", "3,4")]
    [InlineData(Comparison.NotEmpty, null, "1,2,3,4")]
    public async Task A_number_is_compared_as_a_number_and_an_empty_one_is_neither_equal_nor_another(Comparison comparison, string? value, string expected)
    {
        var met = await JobsAsync(Is("hours", comparison, value), 100, Done("1", null, 9), Done("2", null, 9.5), Done("3", null, 10.0m), Done("4", null, "10.00"), Done("5", null));

        Assert.Equal(expected, string.Join(',', met.Select(r => r.Key.Text)));
    }

    /// <summary>A value that cannot be compared is not taken for one that does not meet the condition: the record is listed, and says which field kept it from being told.</summary>
    [Fact]
    public async Task A_record_whose_value_cannot_be_compared_is_listed_as_undecided_unless_the_rest_settles_it()
    {
        SourceRow[] rows = [Done("1", "next week"), Done("2", "next week", state: "R"), Done("3", "2026-03-02T10:00:00+09:00"), Done("4", "2026-03-02T10:00:00")];

        var day = await JobsAsync(new() { All = [Is("state", Comparison.Equal, "D"), Is("done", Comparison.Equal, "2026-03-02")] }, 100, rows);
        var moment = await JobsAsync(Is("done", Comparison.Less, "2026-03-02T02:00:00Z"), 100, rows);

        Assert.Equal([("1", "done"), ("3", null), ("4", null)], day.Select(r => (r.Key.Text, r.Undecided?.Single())));
        Assert.Equal([("1", "done"), ("2", "done"), ("3", null), ("4", "done")], moment.Select(r => (r.Key.Text, r.Undecided?.Single())));
    }

    [Theory]
    [InlineData("state", Comparison.Less, "D")]
    [InlineData("done", Comparison.AtLeast, "March")]
    [InlineData("hours", Comparison.Equal, "ten")]
    [InlineData("nothing", Comparison.Empty, null)]
    public async Task A_condition_the_fields_kind_does_not_allow_is_refused_before_a_source_is_read(string field, Comparison comparison, string? value) =>
        await Assert.ThrowsAsync<UnknownTermException>(() => JobsAsync(Is(field, comparison, value), 100));

    /// <summary>What the projection left out is not empty: whether it meets the condition is not known.</summary>
    [Fact]
    public async Task A_value_the_projection_left_out_leaves_the_condition_undecided()
    {
        var reader = new RecordsReader(new Fixed(Ontology.Ontology.Create([Inspection])), projections: new Skipping());
        var sessions = new PersonSessions(new Dictionary<string, SourceOpener> { ["forms"] = _ => ValueTask.FromResult<ISourceSession>(new Copy([Row("1", "scratch", null, "doc-a"), Row("2", null, null, "doc-b")])) }, null);

        var lines = await reader.ReadAsync(new RecordsCall("Inspection", []) { Where = Is("score", Comparison.Empty) }, sessions, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal([("1", "score"), ("2", null)], lines.OfType<ListedRecord>().Select(r => (r.Key.Text, r.Undecided?.Single())));
    }

    /// <summary>What the projection left out looks empty to the source, so a source that can leave rows out is not asked to.</summary>
    [Fact]
    public async Task A_projections_table_is_read_whole_and_another_only_where_the_condition_may_be_met()
    {
        var jobs = new Fenced([Done("1", null)]);
        var records = new Fenced([Row("1", null, null, "doc-a")]);
        var reader = new RecordsReader(new Fixed(Ontology.Ontology.Create([Inspection, Job with { System = "plan" }])), projections: new Skipping());
        var sessions = new PersonSessions(new Dictionary<string, SourceOpener> { ["forms"] = _ => ValueTask.FromResult<ISourceSession>(records), ["plan"] = _ => ValueTask.FromResult<ISourceSession>(jobs) }, null);
        async Task ListAsync(string type, RecordsCondition where) => await reader.ReadAsync(new RecordsCall(type, []) { Where = where }, sessions, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        await ListAsync("Inspection", Is("score", Comparison.Empty));
        await ListAsync("Job", new() { All = [Is("done", Comparison.Less, "2026-03-02T01:00:00+09:00"), Is("state", Comparison.NotEqual, "D")] });

        Assert.Empty(records.Within);
        Assert.Equal(new RowBounds.Days("done", null, new DateOnly(2026, 3, 2)), Assert.Single(Assert.IsType<RowBounds.All>(Assert.Single(jobs.Within)).Parts));
    }

    private sealed class Fenced(SourceRow[] rows) : ISourceSession, INarrowedSource
    {
        public List<RowBounds> Within { get; } = [];

        public ValueTask<IReadOnlyList<SourceRow>> ReadAsync(string table, KeyParts keyColumns, KeyParts key, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<SourceRow>> FindAsync(string table, KeyParts keyColumns, KeyParts compared, KeyParts value, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<SourceRow> ScanAsync(string table, KeyParts keyColumns, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) => rows.ToAsyncEnumerable();

        public IAsyncEnumerable<SourceRow> ScanWithinAsync(string table, KeyParts keyColumns, IReadOnlyList<string> columns, RowBounds within, CancellationToken cancellationToken = default)
        {
            Within.Add(within);
            return rows.ToAsyncEnumerable();
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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
