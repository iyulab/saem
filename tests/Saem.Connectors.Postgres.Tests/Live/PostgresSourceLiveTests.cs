using Npgsql;
using Saem.Contracts;
using Saem.Ontology;
using Saem.Query;
using Saem.Tests.Shared;
using Xunit;

namespace Saem.Connectors.Postgres.Tests.Live;

/// <summary>
/// The adapter against the rig's mes source in its password-login profile: sessions opened as alice
/// and as bob, and the source's row-level security — not saem — deciding what each reads. alice sees
/// every work order; bob only those of line 1. WO-3's note is a canary only alice may see.
/// <para>
/// The logins are password logins that are members of each person's role, the interim the profile
/// documents: this shows a session reads as the person, not that the person's token reached the source.
/// </para>
/// </summary>
public class PostgresSourceLiveTests
{
    private const string Canary = "CANARY-7f3a-line2-only";

    private static readonly PostgresSource Mes = new(Environment.GetEnvironmentVariable("SAEM_RIG_MES")
        ?? throw new InvalidOperationException("SAEM_RIG_MES names the rig's mes source (tests/rig/compose.password-login.yaml)."));

    // Each person's password login is a member of their role, so their row rules are what it reads under.
    private static SourceOpener As(string person) => Mes.As($"{person}_pw", _ => ValueTask.FromResult($"rig-{person}-local-only"));

    [Fact]
    public async Task Each_person_reads_what_the_source_lets_them()
    {
        var ct = TestContext.Current.CancellationToken;

        await using (var alice = await As("alice")(ct))
        {
            var row = Assert.Single(await alice.ReadAsync("work_orders", "wo_no", "WO-3", ["note", "qty"], ct));
            Assert.Equal("WO-3", row.Key);
            Assert.Equal(Canary, row.Values["note"].GetString());
            Assert.Equal(10, row.Values["qty"].GetInt32());
        }

        await using var bob = await As("bob")(ct);
        Assert.Empty(await bob.ReadAsync("work_orders", "wo_no", "WO-3", ["note"], ct));
        var own = Assert.Single(await bob.ReadAsync("work_orders", "wo_no", "WO-1", ["item_code", "note"], ct));
        Assert.Equal("I-100", own.Values["item_code"].GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, own.Values["note"].ValueKind);
    }

    /// <summary>
    /// An integer column is compared as the number (so its index decides the rows), and only its canonical spelling names a row: a key
    /// that is not that spelling answers nothing — not an error, which would abort the session's transaction — and the person's
    /// row rules still decide what is read.
    /// </summary>
    [Fact]
    public async Task An_integer_column_is_found_by_its_number_and_only_by_the_way_it_spells_it()
    {
        var ct = TestContext.Current.CancellationToken;

        await using (var alice = await As("alice")(ct))
        {
            Assert.Equal(["WO-3"], (await alice.FindAsync("work_orders", "wo_no", "qty", "10", [], 10, ct)).Select(r => r.Key));
            Assert.Empty(await alice.FindAsync("work_orders", "wo_no", "qty", "010", [], 10, ct));
            Assert.Empty(await alice.FindAsync("work_orders", "wo_no", "qty", "ten", [], 10, ct));
            Assert.Empty(await alice.FindAsync("work_orders", "wo_no", "qty", "99999999999999999999", [], 10, ct));

            // As a key column: the key comes back as the number's text.
            Assert.Equal("50", Assert.Single(await alice.ReadAsync("work_orders", "qty", "50", ["note"], ct)).Key);
            Assert.Empty(await alice.ReadAsync("work_orders", "qty", "50.0", [], ct));

            Assert.True(await ((IIntegerColumns)alice).HoldsIntegersAsync("work_orders", "qty", ct));
            Assert.False(await ((IIntegerColumns)alice).HoldsIntegersAsync("work_orders", "item_code", ct));

            // Words inside a field, letter case aside; a pattern's characters are themselves.
            Assert.Equal(["WO-1", "WO-3"], (await ((ISearchedSource)alice).SearchAsync("work_orders", "wo_no", "item_code", "i-1", [], 10, ct)).Select(r => r.Key));
            Assert.Empty(await ((ISearchedSource)alice).SearchAsync("work_orders", "wo_no", "item_code", "I_1", [], 10, ct));

            // The session still reads after the keys that were not numbers.
            Assert.Equal(["WO-1", "WO-3"], (await alice.FindAsync("work_orders", "wo_no", "item_code", "I-100", [], 10, ct)).Select(r => r.Key));
        }

        await using var bob = await As("bob")(ct);
        Assert.Empty(await bob.FindAsync("work_orders", "wo_no", "qty", "10", [], 10, ct));
        Assert.Equal(["WO-1"], (await bob.FindAsync("work_orders", "wo_no", "qty", "50", [], 10, ct)).Select(r => r.Key));
    }

    /// <summary>
    /// An entity two integer columns name together — also declared as numbers, whose rows a step backwards finds only because the
    /// source says each column holds integers. The tables are made for the test by the rig's superuser and dropped after it.
    /// </summary>
    [Fact]
    public async Task An_entity_two_columns_name_is_asked_for_led_to_and_led_from()
    {
        var ct = TestContext.Current.CancellationToken;
        var suffix = $"{Guid.NewGuid():N}"[..8];
        var (steps, results) = ($"steps_{suffix}", $"results_{suffix}");
        await using var super = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SAEM_RIG_MES")!)
        {
            Username = "super_pw",
            Password = "rig-super-local-only",
        }.ConnectionString);
        async Task Execute(string sql)
        {
            await using var command = super.CreateCommand(sql);
            await command.ExecuteNonQueryAsync(ct);
        }

        try
        {
            await Execute($"CREATE TABLE {steps} (line_id int, op_no int, name text, PRIMARY KEY (line_id, op_no)); CREATE TABLE {results} (id text PRIMARY KEY, line_id int, op_no int, good int)");
            await Execute($"INSERT INTO {steps} VALUES {string.Join(", ", TwoColumnKeyQuestions.Steps.Select(s => $"({s.Line}, {s.Op}, '{s.Name}')"))}");
            await Execute($"INSERT INTO {results} VALUES {string.Join(", ", TwoColumnKeyQuestions.Results.Select(r => $"('{r.Id}', {r.Line}, {r.Op?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "NULL"}, {r.Good})"))}");
            await Execute($"GRANT SELECT ON {steps}, {results} TO alice");

            await TwoColumnKeyQuestions.AskAsync(TwoColumnKeyQuestions.Ontology(steps, results), As("alice"), ct);
            await TwoColumnKeyQuestions.AskAsync(TwoColumnKeyQuestions.Ontology(steps, results, KeyKind.Number), As("alice"), ct);
        }
        finally
        {
            await Execute($"DROP TABLE IF EXISTS {steps}, {results}");
        }
    }

    /// <summary>A find by a field reads the rows that hold the value under the person's own rules, in key order, up to the limit.</summary>
    [Fact]
    public async Task A_find_by_a_field_reads_only_the_rows_the_person_may_see()
    {
        var ct = TestContext.Current.CancellationToken;

        await using (var alice = await As("alice")(ct))
        {
            Assert.Equal(["WO-1", "WO-3"], (await alice.FindAsync("work_orders", "wo_no", "item_code", "I-100", ["qty"], 10, ct)).Select(r => r.Key));
            Assert.Equal(["WO-1"], (await alice.FindAsync("work_orders", "wo_no", "item_code", "I-100", [], 1, ct)).Select(r => r.Key));
        }

        await using var bob = await As("bob")(ct);
        Assert.Equal(["WO-1"], (await bob.FindAsync("work_orders", "wo_no", "item_code", "I-100", ["qty"], 10, ct)).Select(r => r.Key));
    }

    [Fact]
    public async Task A_scan_reads_every_row_the_person_may_see_in_key_order()
    {
        var ct = TestContext.Current.CancellationToken;

        await using (var alice = await As("alice")(ct))
        {
            var rows = await alice.ScanAsync("work_orders", "wo_no", ["note"], ct).ToListAsync(ct);
            Assert.Contains(rows, r => r.Key == "WO-3" && r.Values["note"].GetString() == Canary);
            Assert.Equal(rows.Select(r => r.Key.Text).Order(StringComparer.Ordinal), rows.Select(r => r.Key.Text));
        }

        await using var bob = await As("bob")(ct);
        var seen = await bob.ScanAsync("work_orders", "wo_no", ["note"], ct).ToListAsync(ct);
        Assert.Contains(seen, r => r.Key == "WO-1");
        Assert.DoesNotContain(seen, r => r.Key == "WO-3");
        Assert.DoesNotContain(Canary, string.Join(" ", seen.Select(r => r.Values["note"].ToString())), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_session_is_read_only_at_the_source()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var session = await As("alice")(ct);

        var setting = Assert.Single(await session.ReadAsync("pg_settings", "name", "transaction_read_only", ["setting"], ct));
        Assert.Equal("on", setting.Values["setting"].GetString());
    }

    [Fact]
    public async Task A_write_by_the_persons_login_is_refused_by_the_source_even_outside_a_read_only_transaction()
    {
        var ct = TestContext.Current.CancellationToken;
        var login = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SAEM_RIG_MES")) { Username = "alice_pw", Password = "rig-alice-local-only" };
        await using var connection = new NpgsqlConnection(login.ConnectionString);
        await connection.OpenAsync(ct);
        await using var write = new NpgsqlCommand("BEGIN READ WRITE; UPDATE work_orders SET qty = qty WHERE wo_no = 'WO-1'", connection);

        var refused = await Assert.ThrowsAsync<PostgresException>(() => write.ExecuteNonQueryAsync(ct));

        // The login holds SELECT only: the source refuses the write by its grants, not because saem never sends one.
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
    }

    [Fact]
    public async Task A_wrong_secret_is_refused_by_the_source()
    {
        var ct = TestContext.Current.CancellationToken;

        var refused = await Assert.ThrowsAsync<PostgresException>(async () =>
            await Mes.As("alice_pw", _ => ValueTask.FromResult("not-alices"))(ct));

        Assert.Equal(PostgresErrorCodes.InvalidPassword, refused.SqlState);
    }

    [Fact]
    public async Task A_lookup_walks_the_source_as_the_person_it_is_for()
    {
        var ct = TestContext.Current.CancellationToken;
        var ontology = Ontology.Ontology.Create(
        [
            new EntityTypeDeclaration("WorkOrder", "mes", "work_orders", "wo_no", new Dictionary<string, string> { ["note"] = "note", ["quantity"] = "qty" }),
        ]);
        var walker = new LookupWalker(new Fixed(ontology));
        var call = new LookupCall(new EntityKey("WorkOrder", "WO-3"), [], ["note"]);

        var forAlice = await walker.RunAsync(call, new PersonSessions(new Dictionary<string, SourceOpener> { ["mes"] = As("alice") }), ct);
        var forBob = await walker.RunAsync(call, new PersonSessions(new Dictionary<string, SourceOpener> { ["mes"] = As("bob") }), ct);

        var claim = Assert.Single(Assert.IsType<Answered>(forAlice).Claims);
        Assert.Equal(Canary, claim.Value.GetString());
        var refusal = Assert.IsType<Refused>(forBob).Refusal;
        Assert.Equal(RefusalReason.NoVisibleResult, refusal.Reason);
        Assert.DoesNotContain(Canary, System.Text.Json.JsonSerializer.Serialize(forBob), StringComparison.Ordinal);
    }

    /// <summary>
    /// On the source: the latest change comes back as PostgreSQL spells a timestamptz, and the rows at or after it
    /// are read with that text compared as the column's own type — an empty change time is never among them. The table
    /// is made for the test by the rig's superuser and dropped after it.
    /// </summary>
    [Fact]
    public async Task The_rows_changed_at_or_after_the_latest_change_are_read_by_the_columns_own_type()
    {
        var ct = TestContext.Current.CancellationToken;
        var table = $"sd08_orders_{Guid.NewGuid():N}"[..20];
        await using var super = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SAEM_RIG_MES")) { Username = "super_pw", Password = "rig-super-local-only", Pooling = false }.ConnectionString);
        await super.OpenAsync(ct);
        await Execute(super, $"""
            CREATE TABLE {table} (wo_no text PRIMARY KEY, item_code text, updated_at timestamptz);
            INSERT INTO {table} VALUES ('WO-1', 'I-1', '2026-10-25 09:00:00+09'), ('WO-2', 'I-2', '2026-10-25 01:30:00+00'),
                ('WO-3', 'I-3', '2026-10-24 23:59:59.5+00'), ('WO-4', 'I-4', NULL);
            GRANT SELECT ON {table} TO alice;
            """, ct);
        try
        {
            await using var alice = await As("alice")(ct);
            var changes = Assert.IsAssignableFrom<IChangedRows>(alice);

            var latest = await changes.LatestChangeAsync(table, "updated_at", ct);
            var rows = new List<string>();
            await foreach (var row in changes.ScanChangedAsync(table, "wo_no", ["item_code"], "updated_at", "2026-10-25 00:00:00+00", ct))
            {
                rows.Add(row.Key.Text);
            }

            // 09:00 at +09 is 00:00 UTC — before 01:30 UTC, though its text sorts after it.
            Assert.NotNull(latest);
            Assert.Equal(DateTimeOffset.Parse("2026-10-25T01:30:00Z", System.Globalization.CultureInfo.InvariantCulture), DateTimeOffset.Parse(latest, System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(["WO-1", "WO-2"], rows);
            var again = new List<string>();
            await foreach (var row in changes.ScanChangedAsync(table, "wo_no", [], "updated_at", latest, ct))
            {
                again.Add(row.Key.Text);
            }

            Assert.Equal(["WO-2"], again);
        }
        finally
        {
            await Execute(super, $"DROP TABLE {table}", CancellationToken.None);
        }
    }

    /// <summary>
    /// A date column is compared as text, so text that is no date names no row — by key and by field alike — and the session
    /// still reads afterwards: nothing was refused that would abort its transaction.
    /// </summary>
    [Fact]
    public async Task Text_that_is_no_date_names_no_row_of_a_date_column()
    {
        var ct = TestContext.Current.CancellationToken;
        var table = $"days_{Guid.NewGuid():N}"[..19];
        await using var super = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SAEM_RIG_MES")) { Username = "super_pw", Password = "rig-super-local-only", Pooling = false }.ConnectionString);
        await super.OpenAsync(ct);
        await Execute(super, $"CREATE TABLE {table} (day date PRIMARY KEY, n int NOT NULL); INSERT INTO {table} VALUES ('2026-01-02', 7); GRANT SELECT ON {table} TO alice;", ct);
        try
        {
            await using var alice = await As("alice")(ct);

            Assert.Empty(await alice.ReadAsync(table, "day", "soon", ["n"], ct));
            Assert.Empty(await alice.FindAsync(table, "day", "n", "seven", ["n"], 10, ct));
            Assert.Empty(await alice.FindAsync(table, "day", "day", "2026-13-45", ["n"], 10, ct));
            Assert.Equal("2026-01-02", Assert.Single(await alice.ReadAsync(table, "day", "2026-01-02", ["n"], ct)).Key);
        }
        finally
        {
            await Execute(super, $"DROP TABLE {table}", CancellationToken.None);
        }
    }

    private static async Task Execute(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    [Theory]
    [InlineData("bypass", false, true)]
    [InlineData("super", true, false)]
    public async Task A_login_row_level_security_does_not_apply_to_is_refused(string login, bool superuser, bool bypassesRls)
    {
        var ct = TestContext.Current.CancellationToken;

        // bypass_pw is a member of bob's role: with BYPASSRLS it would read the canary bob may not see.
        var refused = await Assert.ThrowsAsync<InsecureSourceRoleException>(async () => await (await As(login)(ct)).DisposeAsync());

        Assert.Equal($"{login}_pw", refused.RoleName);
        Assert.Equal(superuser, refused.IsSuperuser);
        Assert.Equal(bypassesRls, refused.BypassesRowLevelSecurity);
    }

    /// <summary>
    /// PostgreSQL does not apply a table's row-level security to its owner unless it is forced, so a login that owns the
    /// table would read every row whatever the policy says. The session refuses it for that table, and reads under the
    /// policy once it is forced.
    /// </summary>
    [Fact]
    public async Task A_login_that_owns_a_table_whose_row_security_is_not_forced_is_refused_until_it_is()
    {
        var ct = TestContext.Current.CancellationToken;
        var table = $"q9_owned_{Guid.NewGuid():N}"[..20];
        await using var super = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SAEM_RIG_MES")) { Username = "super_pw", Password = "rig-super-local-only", Pooling = false }.ConnectionString);
        await super.OpenAsync(ct);
        await Execute(super, $"""
            CREATE TABLE {table} (wo_no text PRIMARY KEY, who text);
            INSERT INTO {table} VALUES ('A-1', 'alice_pw'), ('B-1', 'bob_pw');
            ALTER TABLE {table} OWNER TO alice_pw;
            ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;
            CREATE POLICY mine ON {table} USING (who = current_user);
            """, ct);
        try
        {
            await using (var owner = await As("alice")(ct))
            {
                var refused = await Assert.ThrowsAsync<InsecureSourceRoleException>(async () => await owner.ReadAsync(table, "wo_no", "B-1", ["who"], ct));
                Assert.Equal(("alice_pw", table), (refused.RoleName, refused.TableName));
            }

            await Execute(super, $"ALTER TABLE {table} FORCE ROW LEVEL SECURITY", ct);
            await using var forced = await As("alice")(ct);
            Assert.Empty(await forced.ReadAsync(table, "wo_no", "B-1", ["who"], ct));
            Assert.Equal("A-1", Assert.Single(await forced.ReadAsync(table, "wo_no", "A-1", ["who"], ct)).Key);
        }
        finally
        {
            await Execute(super, $"DROP TABLE {table}", CancellationToken.None);
        }
    }

    /// <summary>
    /// The session says whether the source applies row-level security to a table — what the executor's check notes when it does not.
    /// A table that is not there is one it cannot say for.
    /// </summary>
    [Fact]
    public async Task The_session_says_whether_a_table_has_row_security_on()
    {
        var ct = TestContext.Current.CancellationToken;
        var plain = $"q10_plain_{Guid.NewGuid():N}"[..20];
        var secured = $"q10_secured_{Guid.NewGuid():N}"[..20];
        await using var super = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SAEM_RIG_MES")) { Username = "super_pw", Password = "rig-super-local-only", Pooling = false }.ConnectionString);
        await super.OpenAsync(ct);
        await Execute(super, $"""
            CREATE TABLE {plain} (wo_no text PRIMARY KEY);
            CREATE TABLE {secured} (wo_no text PRIMARY KEY, who text);
            ALTER TABLE {secured} ENABLE ROW LEVEL SECURITY;
            CREATE POLICY mine ON {secured} USING (who = current_user);
            GRANT SELECT ON {plain}, {secured} TO alice;
            """, ct);
        try
        {
            await using var alice = await As("alice")(ct);
            var security = Assert.IsAssignableFrom<IRowSecurity>(alice);

            Assert.False(await security.IsEnabledAsync(plain, ct));
            Assert.True(await security.IsEnabledAsync(secured, ct));
            Assert.Null(await security.IsEnabledAsync("q10_not_there", ct));
        }
        finally
        {
            await Execute(super, $"DROP TABLE {plain}, {secured}", CancellationToken.None);
        }
    }

    private sealed class Fixed(Ontology.Ontology ontology) : IOntologyCatalog
    {
        public ValueTask<Ontology.Ontology> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(ontology);
    }
}
