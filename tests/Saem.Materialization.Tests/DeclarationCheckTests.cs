using System.Text.Json;
using Saem.Contracts;
using Saem.Ontology;
using Saem.Query;
using Xunit;

namespace Saem.Materialization.Tests;

/// <summary>
/// The declarations checked against the sources as one account — what only the sources can say: whether a
/// declared table is there, whether a key names one row, whether a number key spells an integer, whether the
/// record columns are filled, and how many of a relation's values name an entity the account can read.
/// </summary>
public sealed class DeclarationCheckTests
{
    private static readonly Ontology.Ontology Plant = Ontology.Ontology.Create(
    [
        new EntityTypeDeclaration("WorkOrder", "mes", "work_orders", "wo_no", new Dictionary<string, string> { ["item"] = "item_code" }),
        new EntityTypeDeclaration("Item", "erp", "items", "item_no", new Dictionary<string, string> { ["name"] = "item_name" }) { KeyKind = KeyKind.Number },
        new EntityTypeDeclaration("Inspection", "forms", "inspections", "insp_no", new Dictionary<string, string> { ["order"] = "wo_no" }, Record: ["fb_doc_id"]),
        new RelationDeclaration("orders_item", "WorkOrder", "item", "Item"),
        new RelationDeclaration("inspects", "Inspection", "order", "WorkOrder"),
    ]);

    private static SourceRow Row(string key, params (string Column, object? Value)[] values) =>
        new(key, values.ToDictionary(v => v.Column, v => JsonSerializer.SerializeToElement(v.Value)));

    [Fact]
    public async Task Declarations_the_sources_bear_out_have_no_violation_and_report_their_counts()
    {
        var sessions = new Tables(new()
        {
            ["mes/work_orders"] = [Row("WO-1", ("item_code", "0100")), Row("WO-2", ("item_code", null))],
            ["erp/items"] = [Row("100", ("item_name", "Bracket"))],
            ["forms/inspections"] = [Row("IN-1", ("wo_no", "WO-1"), ("fb_doc_id", "d-1"))],
        });

        var report = await new DeclarationCheck(Plant).RunAsync(sessions, TestContext.Current.CancellationToken);

        Assert.Empty(report.Violations);
        var resolved = Assert.Single(report.Findings, f => f.Relation == "orders_item");
        Assert.Equal("resolved", resolved.Kind);
        Assert.Contains("1 of 1 value(s) of 'item' name a 'Item'", resolved.What, StringComparison.Ordinal);
        Assert.Equal(3, sessions.Closed);
    }

    [Fact]
    public async Task What_the_sources_do_not_bear_out_is_reported_citing_the_records()
    {
        var sessions = new Tables(new()
        {
            ["mes/work_orders"] = [Row("WO-1", ("item_code", "100")), Row("WO-1", ("item_code", "7")), Row("WO-3", ("item_code", "9"))],
            ["erp/items"] = [Row("100", ("item_name", "Bracket")), Row("A-7", ("item_name", "Gasket"))],
            ["forms/inspections"] = [Row("IN-1", ("wo_no", "WO-1"), ("fb_doc_id", null))],
        });

        var report = await new DeclarationCheck(Plant).RunAsync(sessions, TestContext.Current.CancellationToken);

        var violations = report.Violations.ToDictionary(f => (f.Type, f.Relation, f.Kind));
        Assert.Equal(["WO-1"], violations[("WorkOrder", null, "duplicateKey")].Records);
        Assert.Equal(["A-7"], violations[("Item", null, "notInteger")].Records);
        Assert.Equal(["IN-1"], violations[("Inspection", null, "emptyRecord")].Records);
        var unresolved = violations[("WorkOrder", "orders_item", "unresolved")];
        Assert.Equal(2, unresolved.Count);
        Assert.Equal(["WO-1", "WO-3"], unresolved.Records);
        Assert.Equal(4, report.Violations.Count);
    }

    /// <summary>A table the account cannot read is a finding about that table; the other tables are still checked.</summary>
    [Fact]
    public async Task A_table_that_cannot_be_read_is_a_finding_and_the_rest_are_still_checked()
    {
        var sessions = new Tables(new()
        {
            ["erp/items"] = [Row("100", ("item_name", "Bracket"))],
            ["forms/inspections"] = [],
        }, failing: "mes/work_orders");

        var report = await new DeclarationCheck(Plant).RunAsync(sessions, TestContext.Current.CancellationToken);

        var unreadable = Assert.Single(report.Violations);
        Assert.Equal(("WorkOrder", "unreadable"), (unreadable.Type, unreadable.Kind));
        Assert.Contains("'mes'.'work_orders' could not be read", unreadable.What, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Findings, f => f.Relation == "orders_item");
        Assert.Contains(report.Findings, f => f.Type == "Item" && f.Kind == "read");
    }

    /// <summary>A session that failed a read is not reused: the system's next table is read over a fresh session.</summary>
    [Fact]
    public async Task After_a_table_cannot_be_read_its_system_is_read_over_a_fresh_session()
    {
        var sessions = new Tables(new()
        {
            ["mes/work_orders"] = [Row("WO-1", ("item_code", "100"))],
            ["erp/items"] = [Row("100", ("item_name", "Bracket"))],
        }, failing: "forms/inspections");
        var withSecondForms = Ontology.Ontology.Create(
        [
            .. Plant.EntityTypes.Values, .. Plant.Relations.Values,
            new EntityTypeDeclaration("Audit", "forms", "audits", "audit_no", new Dictionary<string, string>()),
        ]);

        await new DeclarationCheck(withSecondForms).RunAsync(sessions, TestContext.Current.CancellationToken);

        Assert.Equal(2, sessions.Opened.Count(s => s == "forms"));
    }

    /// <summary>Sessions over fixed tables, keyed by <c>system/table</c>; a table not given, or the failing one, cannot be read.</summary>
    /// <summary>A row with no change time is one a pass narrowed to changed rows never reads — said, citing it.</summary>
    [Fact]
    public async Task Rows_with_no_change_time_are_reported_since_only_a_whole_pass_reads_them()
    {
        var hinted = Ontology.Ontology.Create([new EntityTypeDeclaration("WorkOrder", "mes", "work_orders", "wo_no", new Dictionary<string, string> { ["item"] = "item_code" }) { ChangedAt = "updated_at" }]);
        var sessions = new Tables(new()
        {
            ["mes/work_orders"] = [Row("WO-1", ("item_code", "100"), ("updated_at", "2026-10-25 01:00:00+00")), Row("WO-2", ("item_code", "7"), ("updated_at", null))],
        });

        var finding = Assert.Single((await new DeclarationCheck(hinted).RunAsync(sessions, TestContext.Current.CancellationToken)).Violations);

        Assert.Equal(("noChangeTime", 1), (finding.Kind, finding.Count));
        Assert.Equal(["WO-2"], finding.Records);
    }

    /// <summary>
    /// A change checked against the same sources before it is put in force. Declaring the item key as
    /// text, not as the number it spells, leaves a work order's «0100» naming no item — worse, and said so by count.
    /// </summary>
    [Fact]
    public async Task A_change_checked_against_the_same_sources_says_what_it_makes_worse()
    {
        var sessions = new Tables(new()
        {
            ["mes/work_orders"] = [Row("WO-1", ("item_code", "0100")), Row("WO-2", ("item_code", "100"))],
            ["erp/items"] = [Row("100", ("item_name", "Bracket"))],
            ["forms/inspections"] = [],
        });
        var textKeyed = Ontology.Ontology.Create(
        [
            .. Plant.EntityTypes.Values.Select(t => t.Name == "Item" ? t with { KeyKind = null } : t),
            .. Plant.Relations.Values,
        ]);

        var before = await new DeclarationCheck(Plant).RunAsync(sessions, TestContext.Current.CancellationToken);
        var after = await new DeclarationCheck(textKeyed).RunAsync(sessions, TestContext.Current.CancellationToken);
        var differences = after.Against(before);

        Assert.Equal(
            [new CheckDifference("WorkOrder", "orders_item", "resolved", 0, null), new CheckDifference("WorkOrder", "orders_item", "unresolved", null, 1)],
            differences);
        Assert.Equal([false, true], differences.Select(d => d.IsWorse));
        Assert.Empty(before.Against(before));
        Assert.DoesNotContain(before.Against(after), d => d.IsWorse);

        var output = new StringWriter();
        var openers = new Dictionary<string, SourceOpener> { ["mes"] = ct => sessions.OpenAsync("mes", ct), ["erp"] = ct => sessions.OpenAsync("erp", ct), ["forms"] = ct => sessions.OpenAsync("forms", ct) };
        Assert.False(await Cli.CheckRun.RunAsync(textKeyed, openers, output, TestContext.Current.CancellationToken, before: Plant));
        Assert.Contains("  WORSE WorkOrder.orders_item [unresolved] - -> 1", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("1 finding(s) are worse with the change.", output.ToString(), StringComparison.Ordinal);

        // The same as JSON, for the admin API: findings, and what the change makes worse.
        using var file = new MemoryStream();
        var at = new DateTimeOffset(2026, 10, 25, 3, 0, 0, TimeSpan.Zero);
        await Cli.CheckRun.RunAsync(textKeyed, openers, TextWriter.Null, TestContext.Current.CancellationToken, before: Plant, report: file, time: new FixedTime(at));
        using var json = JsonDocument.Parse(file.ToArray());
        var root = json.RootElement;
        Assert.Equal(at, root.GetProperty("checkedAt").GetDateTimeOffset());
        Assert.Equal(textKeyed.Version, root.GetProperty("catalogVersion").GetString());
        Assert.False(root.GetProperty("holds").GetBoolean());
        var unresolved = Assert.Single(root.GetProperty("findings").EnumerateArray(), f => f.GetProperty("kind").GetString() == "unresolved");
        Assert.True(unresolved.GetProperty("violation").GetBoolean());
        Assert.Equal(["WO-1"], unresolved.GetProperty("records").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal(Plant.Version, root.GetProperty("against").GetProperty("catalogVersion").GetString());
        Assert.Equal(1, root.GetProperty("against").GetProperty("worse").GetInt32());
        var worse = Assert.Single(root.GetProperty("against").GetProperty("differences").EnumerateArray(), d => d.GetProperty("worse").GetBoolean());
        Assert.Equal(JsonValueKind.Null, worse.GetProperty("before").ValueKind);
    }

    [Fact]
    public async Task A_table_the_source_applies_no_row_security_to_is_noted_and_is_no_violation()
    {
        var sessions = new Tables(new()
        {
            ["mes/work_orders"] = [Row("WO-1", ("item_code", "0100"))],
            ["erp/items"] = [Row("100", ("item_name", "Bracket"))],
            ["forms/inspections"] = [Row("IN-1", ("wo_no", "WO-1"), ("fb_doc_id", "d-1"))],
        }, rowSecurityOff: ["mes/work_orders"]);

        var report = await new DeclarationCheck(Plant).RunAsync(sessions, TestContext.Current.CancellationToken);

        Assert.Empty(report.Violations);
        var note = Assert.Single(report.Findings, f => f.Kind == "openTable");
        Assert.Equal("WorkOrder", note.Type);
        Assert.Contains("'mes'.'work_orders'", note.What, StringComparison.Ordinal);
    }

    /// <summary>A type called by a field, on a source that only compares whole values: said before a person's words find nothing, and no violation.</summary>
    [Fact]
    public async Task A_name_declared_on_a_source_that_cannot_look_for_words_is_noted()
    {
        var sessions = new Tables(new() { ["erp/items"] = [Row("100", ("item_name", "Bracket"))] });
        var named = Ontology.Ontology.Create([new EntityTypeDeclaration("Item", "erp", "items", "item_code", new Dictionary<string, string> { ["name"] = "item_name" }) { Called = ["name"] }]);

        var report = await new DeclarationCheck(named).RunAsync(sessions, TestContext.Current.CancellationToken);

        Assert.Empty(report.Violations);
        Assert.Contains("'erp' only compares whole values", Assert.Single(report.Findings, f => f.Kind == "unsearched").What, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_source_that_cannot_say_leaves_no_note()
    {
        var sessions = new Tables(new()
        {
            ["mes/work_orders"] = [Row("WO-1", ("item_code", "0100"))],
            ["erp/items"] = [Row("100", ("item_name", "Bracket"))],
            ["forms/inspections"] = [Row("IN-1", ("wo_no", "WO-1"), ("fb_doc_id", "d-1"))],
        });

        var report = await new DeclarationCheck(Plant).RunAsync(sessions, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(report.Findings, f => f.Kind == "openTable");
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Tables(Dictionary<string, List<SourceRow>> tables, string? failing = null, HashSet<string>? rowSecurityOff = null) : ISourceSessions
    {
        public int Closed { get; private set; }

        internal HashSet<string> RowSecurityOffTables => rowSecurityOff ?? [];

        public List<string> Opened { get; } = [];

        private IEnumerable<SourceRow> Scan(string table, IReadOnlyList<string> columns) =>
            table == failing || !tables.TryGetValue(table, out var rows)
                ? throw new InvalidOperationException($"relation \"{table}\" does not exist")
                : rows.Select(r => new SourceRow(r.Key, columns.ToDictionary(c => c, c => r.Values.TryGetValue(c, out var v) ? v : JsonSerializer.SerializeToElement<object?>(null))));

        public ValueTask<ISourceSession> OpenAsync(string system, CancellationToken cancellationToken = default)
        {
            Opened.Add(system);
            return ValueTask.FromResult<ISourceSession>(rowSecurityOff is null ? new Session(this, system) : new SecuredSession(this, system));
        }

        private sealed class SecuredSession(Tables owner, string system) : Session(owner, system), IRowSecurity
        {
            private readonly Tables _tables = owner;
            private readonly string _system = system;

            public ValueTask<bool?> IsEnabledAsync(string table, CancellationToken cancellationToken = default) =>
                ValueTask.FromResult<bool?>(!_tables.RowSecurityOffTables.Contains($"{_system}/{table}"));
        }

        private class Session(Tables owner, string system) : ISourceSession
        {
            public ValueTask<IReadOnlyList<SourceRow>> ReadAsync(string table, KeyParts keyColumn, KeyParts key, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException("A check scans.");

            public ValueTask<IReadOnlyList<SourceRow>> FindAsync(string table, KeyParts keyColumn, KeyParts column, KeyParts value, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException("A check scans.");

            public IAsyncEnumerable<SourceRow> ScanAsync(string table, KeyParts keyColumn, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
                owner.Scan($"{system}/{table}", columns).ToAsyncEnumerable();

            public ValueTask DisposeAsync()
            {
                owner.Closed++;
                return ValueTask.CompletedTask;
            }
        }
    }
}
