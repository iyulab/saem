using Saem.Contracts;
using Xunit;

namespace Saem.Connectors.MySql.Tests;

/// <summary>What the adapter says to a source before it is ever connected to one.</summary>
public class MySqlSourceTests
{
    [Theory]
    [InlineData("Server=erp;Database=erp;User ID=alice")]
    [InlineData("Server=erp;Database=erp;Password=secret")]
    public void A_connection_string_that_names_a_login_is_refused(string connectionString)
    {
        var refused = Assert.Throws<ArgumentException>(() => new MySqlSource(connectionString));
        Assert.Contains("not who logs in", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("saem/0123456789012345678901234567890123456789012345678901234567890")] // longer than 63
    [InlineData("saem/조회")]
    public void An_application_name_longer_or_wider_than_the_other_sources_take_is_refused(string applicationName)
    {
        var source = new MySqlSource("Server=erp;Database=erp");

        Assert.Throws<ArgumentException>(() => source.As("alice", _ => ValueTask.FromResult("x"), applicationName));
    }

    [Fact]
    public void A_scan_selects_every_row_in_key_order_as_text()
    {
        Assert.Equal(
            "SELECT CAST(`item_code` AS CHAR), `item_name` FROM `erp`.`items` ORDER BY 1",
            MySqlSourceSession.SelectAll("erp.items", "item_code", ["item_name"]));
    }

    /// <summary>A pass narrowed to changed rows asks the latest change in the source's spelling, and compares by it at the source.</summary>
    [Fact]
    public void A_pass_over_changed_rows_asks_the_latest_change_and_reads_from_it_in_key_order()
    {
        Assert.Equal("SELECT CAST(max(`updated_at`) AS CHAR) FROM `erp`.`items`", MySqlSourceSession.SelectLatest("erp.items", "updated_at"));
        Assert.Equal(
            "SELECT CAST(`item_code` AS CHAR), `item_name` FROM `erp`.`items` WHERE `updated_at` >= @since ORDER BY 1",
            MySqlSourceSession.SelectChanged("erp.items", "item_code", ["item_name"], "updated_at"));
    }

    [Fact]
    public void A_read_selects_the_key_as_text_and_the_asked_columns_by_key()
    {
        Assert.Equal(
            "SELECT CAST(`item_code` AS CHAR), `item_name`, `supplier_id` FROM `visible_items` WHERE `item_code` = @value AND CAST(`item_code` AS CHAR) = @value",
            MySqlSourceSession.SelectWhere("visible_items", "item_code", "item_code", ["item_name", "supplier_id"], limit: null));
    }

    /// <summary>
    /// The column is compared as itself first, so the source's index on it decides the rows; the text comparison after it keeps
    /// the key's spelling exact (a number column is not matched by <c>007</c> or <c>7.0</c>). Wrapping the column alone in a cast
    /// read every row of the table for every key.
    /// </summary>
    [Fact]
    public void A_read_compares_the_column_itself_before_its_text()
    {
        var sql = MySqlSourceSession.SelectWhere("t", "k", "k", [], limit: null);

        var itself = sql.IndexOf("`k` = @value", StringComparison.Ordinal);
        Assert.True(itself >= 0 && itself < sql.IndexOf("CAST(`k` AS CHAR) = @value", StringComparison.Ordinal));
    }

    [Fact]
    public void A_find_selects_by_a_field_as_text_in_key_order_up_to_the_limit()
    {
        Assert.Equal(
            "SELECT CAST(`supplier_id` AS CHAR), `supplier_name` FROM `visible_suppliers` WHERE `supplier_name` = @value AND CAST(`supplier_name` AS CHAR) = @value ORDER BY 1 LIMIT 51",
            MySqlSourceSession.SelectWhere("visible_suppliers", "supplier_id", "supplier_name", ["supplier_name"], 51));
    }

    [Fact]
    public void Every_name_is_quoted_as_an_identifier_even_a_hostile_one()
    {
        Assert.Equal(
            "SELECT CAST(`id` AS CHAR), `name``; DROP TABLE x; --` FROM `erp`.`items` WHERE `id` = @value AND CAST(`id` AS CHAR) = @value",
            MySqlSourceSession.SelectWhere("erp.items", "id", "id", ["name`; DROP TABLE x; --"], limit: null));
    }

    /// <summary>Each column of a key is compared with its own part, as itself and as text, and rows come in the order of both.</summary>
    [Fact]
    public void A_key_of_two_columns_compares_each_with_its_own_part()
    {
        KeyParts key = new(["line_id", "op_no"]);

        Assert.Equal(
            "SELECT CAST(`line_id` AS CHAR), CAST(`op_no` AS CHAR), `name` FROM `steps` WHERE `line_id` = @value1 AND CAST(`line_id` AS CHAR) = @value1 AND `op_no` = @value2 AND CAST(`op_no` AS CHAR) = @value2",
            MySqlSourceSession.SelectWhere("steps", key, key, ["name"], limit: null));
        Assert.Equal("SELECT CAST(`line_id` AS CHAR), CAST(`op_no` AS CHAR) FROM `steps` ORDER BY 1, 2", MySqlSourceSession.SelectAll("steps", key, []));
    }
}
