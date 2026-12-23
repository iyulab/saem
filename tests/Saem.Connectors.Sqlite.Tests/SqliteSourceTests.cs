using Microsoft.Data.Sqlite;
using Saem.Query;
using Xunit;

namespace Saem.Connectors.Sqlite.Tests;

public class SqliteSourceTests
{
    private const string Orders = """
        CREATE TABLE orders (id INTEGER PRIMARY KEY, code TEXT, customer INTEGER, amount REAL, changed_at TEXT, note TEXT);
        INSERT INTO orders VALUES (7, 'A-7', 1, 12.5, '2026-01-02T00:00:00Z', NULL);
        INSERT INTO orders VALUES (8, 'A-8', 1, 3.0, '2026-01-03T00:00:00Z', 'rush');
        INSERT INTO orders VALUES (10, 'A-10', 2, 1.0, '2026-01-01T00:00:00Z', NULL);
        CREATE TABLE lines (id TEXT, item TEXT);
        INSERT INTO lines VALUES ('007', 'bolt');
        INSERT INTO lines VALUES (NULL, 'orphan');
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<ISourceSession> OpenAsync(SqliteFile file) => await new SqliteSource(file.Path).Open()(Ct);

    [Fact]
    public async Task A_row_is_read_by_its_key_as_text_with_its_columns()
    {
        using var file = new SqliteFile(Orders);
        await using var session = await OpenAsync(file);

        var row = Assert.Single(await session.ReadAsync("orders", "id", "7", ["code", "amount", "note"], Ct));

        Assert.Equal("7", row.Key);
        Assert.Equal("A-7", row.Values["code"].GetString());
        Assert.Equal(12.5, row.Values["amount"].GetDouble());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, row.Values["note"].ValueKind);
    }

    /// <summary>An integer key's text is its digits: other spellings of the number name no row, as in the other sources. A text key is its text.</summary>
    [Theory]
    [InlineData("orders", "007", 0)]
    [InlineData("orders", "+7", 0)]
    [InlineData("orders", "7.0", 0)]
    [InlineData("lines", "007", 1)]
    [InlineData("lines", "7", 0)]
    public async Task A_key_names_a_row_only_as_the_column_spells_it(string table, string key, int rows)
    {
        using var file = new SqliteFile(Orders);
        await using var session = await OpenAsync(file);

        Assert.Equal(rows, (await session.ReadAsync(table, "id", key, [], Ct)).Count);
    }

    /// <summary>Words are found inside a field, letter case aside, and nothing in them is a pattern.</summary>
    [Theory]
    [InlineData("a-", "10,7,8")]
    [InlineData("A-1", "10")]
    [InlineData("%", "")]
    [InlineData("_", "")]
    public async Task Words_are_found_inside_a_field(string words, string keys)
    {
        using var file = new SqliteFile(Orders);
        await using var session = await OpenAsync(file);

        var rows = await ((ISearchedSource)session).SearchAsync("orders", "id", "code", words, ["code"], 10, Ct);

        Assert.Equal(keys, string.Join(',', rows.Select(r => r.Key)));
        Assert.Single(await ((ISearchedSource)session).SearchAsync("orders", "id", "code", "A", [], 1, Ct));
    }

    /// <summary>A key is found through the source's index, not by reading every row: what a lookup costs does not grow with the table.</summary>
    [Theory]
    [InlineData("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)")]
    [InlineData("CREATE TABLE t (id TEXT PRIMARY KEY, v TEXT)")]
    [InlineData("CREATE TABLE t (id VARCHAR(40) UNIQUE, v TEXT)")]
    public void A_typed_key_is_searched_by_its_index(string schema)
    {
        using var file = new SqliteFile(schema);
        using var connection = new SqliteConnection($"Data Source={file.Path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + SqliteSourceSession.SelectWhere("t", "id", "id", ["v"], limit: null, indexable: [true]);
        command.Parameters.AddWithValue("@value", "7");
        using var reader = command.ExecuteReader();

        Assert.True(reader.Read());
        Assert.StartsWith("SEARCH", reader.GetString(3), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("INTEGER", true)]
    [InlineData("bigint", true)]
    [InlineData("varchar(40)", true)]
    [InlineData("TEXT", true)]
    [InlineData("REAL", false)]
    [InlineData("DECIMAL(10,2)", false)]
    [InlineData("BLOB", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_a_text_or_integer_column_is_compared_as_itself(string? type, bool expected) =>
        Assert.Equal(expected, SqliteSourceSession.HasTextOrIntegerAffinity(type));

    /// <summary>Where a value is not equal to the text it casts to, the text alone names the row: an integer in an undeclared column or a view's expression.</summary>
    [Fact]
    public async Task A_row_is_named_by_its_text_where_the_column_does_not_equal_it()
    {
        using var file = new SqliteFile("CREATE TABLE t (id); INSERT INTO t VALUES (7); CREATE VIEW named AS SELECT id + 0 AS id FROM t;");
        await using var session = await OpenAsync(file);

        Assert.Single(await session.ReadAsync("t", "id", "7", [], Ct));
        Assert.Single(await session.ReadAsync("named", "id", "7", [], Ct));
    }

    [Fact]
    public async Task A_find_returns_the_rows_a_field_names_in_key_order_up_to_the_limit()
    {
        using var file = new SqliteFile(Orders);
        await using var session = await OpenAsync(file);

        var found = await session.FindAsync("orders", "id", "customer", "1", ["code"], 10, Ct);
        Assert.Equal(["7", "8"], found.Select(r => r.Key));
        Assert.Single(await session.FindAsync("orders", "id", "customer", "1", ["code"], 1, Ct));
    }

    [Fact]
    public async Task A_scan_reads_every_keyed_row_and_passes_over_one_without_a_key()
    {
        using var file = new SqliteFile(Orders);
        await using var session = await OpenAsync(file);

        var keys = new List<string>();
        await foreach (var row in session.ScanAsync("orders", "id", ["code"], Ct))
        {
            keys.Add(row.Key.Text);
        }

        // Text order, the same order every pass meets them in.
        Assert.Equal(["10", "7", "8"], keys);

        var lines = new List<string>();
        await foreach (var row in session.ScanAsync("lines", "id", ["item"], Ct))
        {
            lines.Add(row.Key.Text);
        }

        Assert.Equal(["007"], lines);
    }

    [Fact]
    public async Task Changed_rows_are_those_at_or_after_the_latest_change_the_source_spelled()
    {
        using var file = new SqliteFile(Orders);
        await using var session = await OpenAsync(file);
        var changed = Assert.IsAssignableFrom<IChangedRows>(session);

        var latest = await changed.LatestChangeAsync("orders", "changed_at", Ct);
        Assert.Equal("2026-01-03T00:00:00Z", latest);

        var keys = new List<string>();
        await foreach (var row in changed.ScanChangedAsync("orders", "id", [], "changed_at", "2026-01-02T00:00:00Z", Ct))
        {
            keys.Add(row.Key.Text);
        }

        Assert.Equal(["7", "8"], keys);
    }

    [Fact]
    public async Task Changed_rows_by_a_numeric_column_compare_as_numbers()
    {
        using var file = new SqliteFile("CREATE TABLE t (id INTEGER, version INTEGER); INSERT INTO t VALUES (1, 9); INSERT INTO t VALUES (2, 10);");
        await using var session = await OpenAsync(file);
        var changed = (IChangedRows)session;

        Assert.Equal("10", await changed.LatestChangeAsync("t", "version", Ct));
        var keys = new List<string>();
        await foreach (var row in changed.ScanChangedAsync("t", "id", [], "version", "9", Ct))
        {
            keys.Add(row.Key.Text);
        }

        Assert.Equal(["1", "2"], keys);
    }

    [Fact]
    public async Task The_file_is_never_written()
    {
        using var file = new SqliteFile(Orders);
        var before = await File.ReadAllBytesAsync(file.Path, Ct);
        await using (var session = await OpenAsync(file))
        {
            await session.ReadAsync("orders", "id", "7", ["code"], Ct);
        }

        Assert.Equal(before, await File.ReadAllBytesAsync(file.Path, Ct));
    }

    [Fact]
    public async Task A_missing_file_is_an_error_and_not_a_new_empty_database()
    {
        var path = Path.Combine(Path.GetTempPath(), "saem-sqlite-missing-" + Guid.NewGuid().ToString("N") + ".db");

        await Assert.ThrowsAsync<SqliteException>(async () => await new SqliteSource(path).Open()(Ct));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task A_name_is_quoted_so_it_cannot_become_a_statement()
    {
        using var file = new SqliteFile(Orders);
        await using var session = await OpenAsync(file);

        await Assert.ThrowsAsync<SqliteException>(async () => await session.ReadAsync("orders; DROP TABLE orders", "id", "7", [], Ct));
        Assert.Single(await session.ReadAsync("orders", "id", "7", [], Ct));
    }
}
