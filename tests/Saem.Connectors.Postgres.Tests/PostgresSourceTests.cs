using Saem.Contracts;
using Xunit;

namespace Saem.Connectors.Postgres.Tests;

/// <summary>What the adapter says to a source before it is ever connected to one.</summary>
public class PostgresSourceTests
{
    [Theory]
    [InlineData("Host=mes;Database=postgres;Username=alice")]
    [InlineData("Host=mes;Database=postgres;Password=secret")]
    public void A_connection_string_that_names_a_login_is_refused(string connectionString)
    {
        var refused = Assert.Throws<ArgumentException>(() => new PostgresSource(connectionString));
        Assert.Contains("not who logs in", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("saem/0123456789012345678901234567890123456789012345678901234567890")] // longer than 63
    [InlineData("saem/조회")]
    [InlineData("saem/\n")]
    public void An_application_name_the_source_would_not_log_as_given_is_refused(string applicationName)
    {
        var source = new PostgresSource("Host=mes;Database=postgres");

        Assert.Throws<ArgumentException>(() => source.As("alice", _ => ValueTask.FromResult("x"), applicationName));
    }

    [Fact]
    public void A_read_selects_the_key_as_text_and_the_asked_columns_by_key()
    {
        var sql = PostgresSourceSession.SelectWhere("work_orders", "wo_no", "wo_no", ["item_code", "qty"], limit: null);

        Assert.Equal("""SELECT "wo_no"::text, "item_code", "qty" FROM "work_orders" WHERE "wo_no"::text = @value""", sql);
    }

    [Fact]
    public void A_find_selects_by_a_field_as_text_in_key_order_up_to_the_limit()
    {
        Assert.Equal(
            """SELECT "item_code"::text, "item_name" FROM "erp"."items" WHERE "item_name"::text = @value ORDER BY 1 LIMIT 51""",
            PostgresSourceSession.SelectWhere("erp.items", "item_code", "item_name", ["item_name"], 51));
        Assert.Equal(
            """SELECT "id"::text FROM "t" WHERE "x""; --"::text = @value ORDER BY 1 LIMIT 2""",
            PostgresSourceSession.SelectWhere("t", "id", "x\"; --", [], 2));
    }

    [Fact]
    public void A_scan_selects_every_row_in_key_order_as_text()
    {
        Assert.Equal(
            """SELECT "wo_no"::text, "item_code" FROM "mes"."work_orders" ORDER BY 1""",
            PostgresSourceSession.SelectAll("mes.work_orders", "wo_no", ["item_code"]));
        Assert.Equal("""SELECT "wo_no"::text FROM "work_orders" ORDER BY 1""", PostgresSourceSession.SelectAll("work_orders", "wo_no", []));
    }

    /// <summary>A pass narrowed to changed rows asks the latest change in the source's spelling, and compares by it at the source.</summary>
    [Fact]
    public void A_pass_over_changed_rows_asks_the_latest_change_and_reads_from_it_in_key_order()
    {
        Assert.Equal("SELECT max(\"updated_at\")::text FROM \"mes\".\"work_orders\"", PostgresSourceSession.SelectLatest("mes.work_orders", "updated_at"));
        Assert.Equal(
            """SELECT "wo_no"::text, "item_code" FROM "mes"."work_orders" WHERE "updated_at" >= @since ORDER BY 1""",
            PostgresSourceSession.SelectChanged("mes.work_orders", "wo_no", ["item_code"], "updated_at"));
    }

    [Fact]
    public void Every_name_is_quoted_as_an_identifier_even_a_hostile_one()
    {
        var sql = PostgresSourceSession.SelectWhere("erp.items", "id", "id", ["name\"; DROP TABLE x; --"], limit: null);

        Assert.Equal("""SELECT "id"::text, "name""; DROP TABLE x; --" FROM "erp"."items" WHERE "id"::text = @value""", sql);
    }

    [Fact]
    public void A_read_of_no_columns_reads_the_key_alone()
    {
        Assert.Equal("""SELECT "k"::text FROM "t" WHERE "k"::text = @value""", PostgresSourceSession.SelectWhere("t", "k", "k", [], limit: null));
    }

    /// <summary>
    /// An integer column's text is canonical (digits, a minus sign, no leading zero), so a key spelled any other way names no row, and
    /// one spelled so is the number itself — compared as the number, the source's index is used; cast to text, it is not.
    /// </summary>
    [Theory]
    [InlineData("0", true, 0L)]
    [InlineData("42", true, 42L)]
    [InlineData("-7", true, -7L)]
    [InlineData("9223372036854775807", true, long.MaxValue)]
    [InlineData("007", false, 0L)]
    [InlineData("+5", false, 0L)]
    [InlineData("-0", false, 0L)]
    [InlineData("7.0", false, 0L)]
    [InlineData(" 7", false, 0L)]
    [InlineData("", false, 0L)]
    [InlineData("abc", false, 0L)]
    [InlineData("9223372036854775808", false, 0L)]
    public void An_integer_keys_text_is_the_number_only_when_it_is_spelled_canonically(string text, bool canonical, long number)
    {
        Assert.Equal(canonical, PostgresSourceSession.TryCanonicalInteger(text, out var value));
        Assert.Equal(number, value);
    }

    [Fact]
    public void An_integer_column_is_read_and_found_by_the_number_and_still_returned_as_text()
    {
        Assert.Equal("""SELECT "id"::text, "name" FROM "t" WHERE "id" = @value""", PostgresSourceSession.SelectWhere("t", "id", "id", ["name"], limit: null, [true]));
        Assert.Equal(
            """SELECT "id"::text, "n" FROM "t" WHERE "qty" = @value ORDER BY 1 LIMIT 51""",
            PostgresSourceSession.SelectWhere("t", "id", "qty", ["n"], 51, [true]));
        Assert.Equal(
            "SELECT \"id\"::text, \"n\" FROM \"t\" WHERE strpos(lower(\"name\"::text), lower(@words)) > 0 ORDER BY 1 LIMIT 51",
            PostgresSourceSession.SelectSearched("t", "id", "name", ["n"], 51));
    }

    /// <summary>Each column of a key is compared with its own part, an integer one as the number, and rows come in the order of both.</summary>
    [Fact]
    public void A_key_of_two_columns_compares_each_with_its_own_part()
    {
        KeyParts key = new(["line_id", "op_no"]);

        Assert.Equal(
            """SELECT "line_id"::text, "op_no"::text, "name" FROM "steps" WHERE "line_id" = @value1 AND "op_no"::text = @value2""",
            PostgresSourceSession.SelectWhere("steps", key, key, ["name"], limit: null, [true, false]));
        Assert.Equal(
            """SELECT "id"::text FROM "results" WHERE "line_id"::text = @value1 AND "op_no"::text = @value2 ORDER BY 1 LIMIT 5""",
            PostgresSourceSession.SelectWhere("results", "id", key, [], 5));
        Assert.Equal("""SELECT "line_id"::text, "op_no"::text FROM "steps" ORDER BY 1, 2""", PostgresSourceSession.SelectAll("steps", key, []));
    }
}
