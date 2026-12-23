using MySqlConnector;
using Saem.Connectors.Postgres;
using Saem.Contracts;
using Saem.Ontology;
using Saem.Query;
using Saem.Tests.Shared;
using Xunit;

namespace Saem.Connectors.MySql.Tests.Live;

/// <summary>
/// The adapter against the rig's erp source in its password-login profile, and the lookup that
/// crosses both of the rig's systems: a work order in mes (PostgreSQL, row-level security) names an
/// item in erp (MySQL, views over an access table), which names its supplier. Supplier S-2's name is a
/// canary only alice may see; bob may not see work order WO-3 at all.
/// <para>
/// The logins are password logins each source treats as the person, the interim the profile documents:
/// this shows each session reads as the person, not that the person's token reached the source.
/// </para>
/// </summary>
public class MySqlSourceLiveTests
{
    private const string Canary = "CANARY-91c4-supplier-two";

    private static readonly MySqlSource Erp = new(Required("SAEM_RIG_ERP"));
    private static readonly PostgresSource Mes = new(Required("SAEM_RIG_MES"));

    private static string Required(string variable) => Environment.GetEnvironmentVariable(variable)
        ?? throw new InvalidOperationException($"{variable} names one of the rig's sources (tests/rig/compose.password-login.yaml).");

    private static string Secret(string person) => $"rig-{person}-local-only";

    private static PersonSessions SessionsOf(string person) => new(new Dictionary<string, SourceOpener>
    {
        ["mes"] = Mes.As($"{person}_pw", _ => ValueTask.FromResult(Secret(person))),
        ["erp"] = Erp.As($"{person}_pw", _ => ValueTask.FromResult(Secret(person))),
    });

    private static readonly LookupWalker Walker = new(new Fixed(Ontology.Ontology.Create(
    [
        new EntityTypeDeclaration("WorkOrder", "mes", "work_orders", "wo_no", new Dictionary<string, string> { ["item"] = "item_code", ["quantity"] = "qty" }),
        new EntityTypeDeclaration("Item", "erp", "visible_items", "item_code", new Dictionary<string, string> { ["name"] = "item_name", ["supplier"] = "supplier_id" }),
        new EntityTypeDeclaration("Supplier", "erp", "visible_suppliers", "supplier_id", new Dictionary<string, string> { ["name"] = "supplier_name" }),
        new RelationDeclaration("orders_item", "WorkOrder", "item", "Item"),
        new RelationDeclaration("supplied_by", "Item", "supplier", "Supplier"),
    ])));

    /// <summary>
    /// An entity two integer columns name together — also declared as numbers, whose rows a step backwards finds only because the
    /// source says each column holds integers. The tables are made for the test by the rig's root and dropped after it.
    /// </summary>
    [Fact]
    public async Task An_entity_two_columns_name_is_asked_for_led_to_and_led_from()
    {
        var ct = TestContext.Current.CancellationToken;
        var suffix = $"{Guid.NewGuid():N}"[..8];
        var (steps, results) = ($"steps_{suffix}", $"results_{suffix}");
        await using var root = new MySqlConnection(new MySqlConnectionStringBuilder(Required("SAEM_RIG_ERP")) { UserID = "root", Password = "rig-superuser-local-only", Pooling = false }.ConnectionString);
        await root.OpenAsync(ct);
        try
        {
            await Execute(root, $"CREATE TABLE {steps} (line_id int, op_no int, name varchar(20), PRIMARY KEY (line_id, op_no))", ct);
            await Execute(root, $"CREATE TABLE {results} (id varchar(10) PRIMARY KEY, line_id int, op_no int, good int)", ct);
            await Execute(root, $"INSERT INTO {steps} VALUES {string.Join(", ", TwoColumnKeyQuestions.Steps.Select(s => $"({s.Line}, {s.Op}, '{s.Name}')"))}", ct);
            await Execute(root, $"INSERT INTO {results} VALUES {string.Join(", ", TwoColumnKeyQuestions.Results.Select(r => $"('{r.Id}', {r.Line}, {r.Op?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "NULL"}, {r.Good})"))}", ct);
            await Execute(root, $"GRANT SELECT ON {steps} TO 'alice_pw'@'%'", ct);
            await Execute(root, $"GRANT SELECT ON {results} TO 'alice_pw'@'%'", ct);

            var alice = Erp.As("alice_pw", _ => ValueTask.FromResult(Secret("alice")));
            await TwoColumnKeyQuestions.AskAsync(TwoColumnKeyQuestions.Ontology(steps, results), alice, ct);
            await TwoColumnKeyQuestions.AskAsync(TwoColumnKeyQuestions.Ontology(steps, results, KeyKind.Number), alice, ct);
        }
        finally
        {
            await Execute(root, $"DROP TABLE IF EXISTS {steps}, {results}", CancellationToken.None);
        }
    }

    /// <summary>
    /// On the source: the latest change comes back as MySQL spells a datetime, and the rows at or after it are read
    /// with that text compared as the column's own type — an empty change time is never among them. The table is made for
    /// the test by the rig's root and dropped after it.
    /// </summary>
    [Fact]
    public async Task The_rows_changed_at_or_after_the_latest_change_are_read_by_the_columns_own_type()
    {
        var ct = TestContext.Current.CancellationToken;
        var table = $"sd08_items_{Guid.NewGuid():N}"[..19];
        await using var root = new MySqlConnection(new MySqlConnectionStringBuilder(Required("SAEM_RIG_ERP")) { UserID = "root", Password = "rig-superuser-local-only", Pooling = false }.ConnectionString);
        await root.OpenAsync(ct);
        await Execute(root, $"CREATE TABLE {table} (item_code varchar(10) PRIMARY KEY, item_name varchar(40), updated_at datetime(6) NULL)", ct);
        try
        {
            await Execute(root, $"INSERT INTO {table} VALUES ('I-1', 'Bracket', '2026-10-25 09:00:00'), ('I-2', 'Gasket', '2026-10-25 10:30:00.250000'), ('I-3', 'Valve', '2026-10-24 23:00:00'), ('I-4', 'Seal', NULL)", ct);
            await Execute(root, $"GRANT SELECT ON {table} TO 'alice_pw'@'%'", ct);
            await using var alice = await Erp.As("alice_pw", _ => ValueTask.FromResult(Secret("alice")))(ct);
            var changes = Assert.IsAssignableFrom<IChangedRows>(alice);

            var latest = await changes.LatestChangeAsync(table, "updated_at", ct);
            var rows = new List<string>();
            await foreach (var row in changes.ScanChangedAsync(table, "item_code", ["item_name"], "updated_at", "2026-10-25 09:00:00", ct))
            {
                rows.Add(row.Key.Text);
            }

            Assert.Equal("2026-10-25 10:30:00.250000", latest);
            Assert.Equal(["I-1", "I-2"], rows);
        }
        finally
        {
            await Execute(root, $"DROP TABLE {table}", CancellationToken.None);
        }
    }

    /// <summary>
    /// Text that is not a date, compared with a date, datetime or timestamp column, is refused by the source before any row
    /// is looked at. The adapter says which column and that the value is the thing to correct — by key and by field alike —
    /// where a number or a time column given the same text simply has no such row.
    /// </summary>
    [Fact]
    public async Task A_value_a_date_column_cannot_hold_is_said_to_be_uncomparable_and_a_number_column_just_names_no_row()
    {
        var ct = TestContext.Current.CancellationToken;
        var table = $"days_{Guid.NewGuid():N}"[..19];
        await using var root = new MySqlConnection(new MySqlConnectionStringBuilder(Required("SAEM_RIG_ERP")) { UserID = "root", Password = "rig-superuser-local-only", Pooling = false }.ConnectionString);
        await root.OpenAsync(ct);
        await Execute(root, $"CREATE TABLE {table} (day date PRIMARY KEY, seen datetime NOT NULL, stamped timestamp NOT NULL, at time NOT NULL, n int NOT NULL)", ct);
        try
        {
            await Execute(root, $"INSERT INTO {table} VALUES ('2026-01-02', '2026-01-02 03:04:05', '2026-01-02 03:04:05', '03:04:05', 7)", ct);
            await Execute(root, $"GRANT SELECT ON {table} TO 'alice_pw'@'%'", ct);
            await using var alice = await Erp.As("alice_pw", _ => ValueTask.FromResult(Secret("alice")))(ct);

            var byKey = await Assert.ThrowsAsync<UncomparableValueException>(async () => await alice.ReadAsync(table, "day", "soon", ["n"], ct));
            var byField = await Assert.ThrowsAsync<UncomparableValueException>(async () => await alice.FindAsync(table, "day", "seen", "2026-13-45", ["n"], 10, ct));

            var byStamp = await Assert.ThrowsAsync<UncomparableValueException>(async () => await alice.FindAsync(table, "day", "stamped", "soon", ["n"], 10, ct));

            Assert.Equal("day", byKey.Column);
            Assert.Equal("seen", byField.Column);
            Assert.Equal("stamped", byStamp.Column);
            Assert.DoesNotContain("soon", byKey.ToString());
            Assert.Empty(await alice.FindAsync(table, "day", "n", "seven", ["n"], 10, ct));
            Assert.True(await ((IIntegerColumns)alice).HoldsIntegersAsync(table, "n", ct));
            Assert.False(await ((IIntegerColumns)alice).HoldsIntegersAsync(table, "day", ct));
            Assert.Empty(await alice.FindAsync(table, "day", "at", "soon", ["n"], 10, ct));
            Assert.Equal("2026-01-02", Assert.Single(await alice.ReadAsync(table, "day", "2026-01-02", ["n"], ct)).Key);
        }
        finally
        {
            await Execute(root, $"DROP TABLE {table}", CancellationToken.None);
        }
    }

    private static async Task Execute(MySqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new MySqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    [Fact]
    public async Task Each_person_reads_what_the_source_lets_them()
    {
        var ct = TestContext.Current.CancellationToken;

        await using (var alice = await Erp.As("alice_pw", _ => ValueTask.FromResult(Secret("alice")))(ct))
        {
            var row = Assert.Single(await alice.ReadAsync("visible_suppliers", "supplier_id", "S-2", ["supplier_name"], ct));
            Assert.Equal(Canary, row.Values["supplier_name"].GetString());
        }

        await using var bob = await Erp.As("bob_pw", _ => ValueTask.FromResult(Secret("bob")))(ct);
        Assert.Empty(await bob.ReadAsync("visible_suppliers", "supplier_id", "S-2", ["supplier_name"], ct));
        Assert.Equal("Hanbit Parts", Assert.Single(await bob.ReadAsync("visible_suppliers", "supplier_id", "S-1", ["supplier_name"], ct)).Values["supplier_name"].GetString());
    }

    /// <summary>A find by a field reads the rows that hold the value under the person's own rules.</summary>
    [Fact]
    public async Task A_find_by_a_field_reads_only_the_rows_the_person_may_see()
    {
        var ct = TestContext.Current.CancellationToken;

        await using (var alice = await Erp.As("alice_pw", _ => ValueTask.FromResult(Secret("alice")))(ct))
        {
            Assert.Equal(["S-2"], (await alice.FindAsync("visible_suppliers", "supplier_id", "supplier_name", Canary, ["supplier_name"], 10, ct)).Select(r => r.Key));
        }

        await using var bob = await Erp.As("bob_pw", _ => ValueTask.FromResult(Secret("bob")))(ct);
        Assert.Empty(await bob.FindAsync("visible_suppliers", "supplier_id", "supplier_name", Canary, ["supplier_name"], 10, ct));
        Assert.Equal(["S-1"], (await bob.FindAsync("visible_suppliers", "supplier_id", "supplier_name", "Hanbit Parts", [], 10, ct)).Select(r => r.Key));

        // Words inside a field, letter case aside; a pattern's characters are themselves, and what bob may not see is not found by its name.
        Assert.Equal(["S-1"], (await ((ISearchedSource)bob).SearchAsync("visible_suppliers", "supplier_id", "supplier_name", "hanbit", [], 10, ct)).Select(r => r.Key));
        Assert.Empty(await ((ISearchedSource)bob).SearchAsync("visible_suppliers", "supplier_id", "supplier_name", "Han%", [], 10, ct));
        Assert.Empty(await ((ISearchedSource)bob).SearchAsync("visible_suppliers", "supplier_id", "supplier_name", Canary[..^1], [], 10, ct));
    }

    [Fact]
    public async Task A_scan_reads_every_row_the_person_may_see_in_key_order()
    {
        var ct = TestContext.Current.CancellationToken;

        await using (var alice = await Erp.As("alice_pw", _ => ValueTask.FromResult(Secret("alice")))(ct))
        {
            var rows = await alice.ScanAsync("visible_suppliers", "supplier_id", ["supplier_name"], ct).ToListAsync(ct);
            Assert.Contains(rows, r => r.Key == "S-2" && r.Values["supplier_name"].GetString() == Canary);
            Assert.Equal(rows.Select(r => r.Key.Text).Order(StringComparer.Ordinal), rows.Select(r => r.Key.Text));
        }

        await using var bob = await Erp.As("bob_pw", _ => ValueTask.FromResult(Secret("bob")))(ct);
        var seen = await bob.ScanAsync("visible_suppliers", "supplier_id", ["supplier_name"], ct).ToListAsync(ct);
        Assert.Contains(seen, r => r.Key == "S-1");
        Assert.DoesNotContain(seen, r => r.Key == "S-2");
    }

    [Fact]
    public async Task A_session_carries_its_name_where_the_source_records_it()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var session = await Erp.As("alice_pw", _ => ValueTask.FromResult(Secret("alice")), "saem/lookup-under-test")(ct);

        // The source keeps a session's connection attributes, program_name among them, for its account's sessions.
        var row = Assert.Single(await session.ReadAsync("performance_schema.session_account_connect_attrs", "ATTR_NAME", "program_name", ["ATTR_VALUE"], ct));
        Assert.Equal("saem/lookup-under-test", row.Values["ATTR_VALUE"].GetString());
    }

    [Fact]
    public async Task A_write_by_the_persons_login_is_refused_by_the_source()
    {
        var ct = TestContext.Current.CancellationToken;
        var login = new MySqlConnectionStringBuilder(Required("SAEM_RIG_ERP")) { UserID = "alice_pw", Password = Secret("alice") };
        await using var connection = new MySqlConnection(login.ConnectionString);
        await connection.OpenAsync(ct);
        await using var write = new MySqlCommand("UPDATE visible_items SET item_name = item_name", connection);

        var refused = await Assert.ThrowsAsync<MySqlException>(() => write.ExecuteNonQueryAsync(ct));

        // The login may SELECT the views and nothing else: the source refuses the write by its grants.
        Assert.Equal(MySqlErrorCode.TableAccessDenied, refused.ErrorCode);
    }

    [Fact]
    public async Task A_wrong_secret_is_refused_by_the_source()
    {
        var ct = TestContext.Current.CancellationToken;

        var refused = await Assert.ThrowsAsync<MySqlException>(async () =>
            await Erp.As("alice_pw", _ => ValueTask.FromResult("not-alices"))(ct));

        Assert.Equal(MySqlErrorCode.AccessDenied, refused.ErrorCode);
    }

    [Fact]
    public async Task A_lookup_across_both_systems_answers_each_person_from_what_they_may_see()
    {
        var ct = TestContext.Current.CancellationToken;
        var supplierOf = new LookupCall(new EntityKey("WorkOrder", "WO-2"), ["orders_item", "supplied_by"], ["name"]);

        var forAlice = Assert.IsType<Answered>(await Walker.RunAsync(supplierOf, SessionsOf("alice"), ct));
        var claim = Assert.Single(forAlice.Claims);
        Assert.Equal(Canary, claim.Value.GetString());
        // The path names both systems' entities: a work order in mes, the item and supplier in erp.
        var path = Assert.Single(claim.Paths);
        Assert.Equal(["orders_item", "supplied_by"], path.Select(h => h.Relation));
        Assert.Equal(new EntityKey("WorkOrder", "WO-2"), path[0].From);
        Assert.Equal(new EntityKey("Item", "I-200"), path[0].To);
        Assert.Equal(new EntityKey("Supplier", "S-2"), path[1].To);

        // bob may see WO-2 in mes, but erp shows him only the items of suppliers he may see — not I-200,
        // which S-2 supplies: the walk is refused at the hop into erp.
        var forBob = Assert.IsType<Refused>(await Walker.RunAsync(supplierOf, SessionsOf("bob"), ct));
        Assert.Equal(1, forBob.Refusal.AtHop);
        Assert.Equal("orders_item", forBob.Refusal.Relation);
        Assert.Equal("erp", forBob.Refusal.System);
        Assert.DoesNotContain(Canary, System.Text.Json.JsonSerializer.Serialize<LookupAnswer>(forBob), StringComparison.Ordinal);

        // A work order bob may not see is refused at the start, in the other system.
        var hidden = new LookupCall(new EntityKey("WorkOrder", "WO-3"), ["orders_item", "supplied_by"], ["name"]);
        var refusedAtStart = Assert.IsType<Refused>(await Walker.RunAsync(hidden, SessionsOf("bob"), ct));
        Assert.Equal(0, refusedAtStart.Refusal.AtHop);
        Assert.Equal("mes", refusedAtStart.Refusal.System);
        Assert.Equal("Hanbit Parts", Assert.Single(Assert.IsType<Answered>(await Walker.RunAsync(hidden, SessionsOf("alice"), ct)).Claims).Value.GetString());
    }

    private sealed class Fixed(Ontology.Ontology ontology) : IOntologyCatalog
    {
        public ValueTask<Ontology.Ontology> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(ontology);
    }
}
