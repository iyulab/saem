using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Saem.Connectors.MorphDb.Tests;

/// <summary>What the adapter sends a MorphDB source, and how it reads the answer, against a recorded fake.</summary>
public class MorphDbSourceTests
{
    private static readonly Guid Project = Guid.Parse("3f1c2a7e-0000-4000-8000-000000000001");

    private sealed class Recorder(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Page(bool hasNext, params object[] rows) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            data = rows.Select(r => new { id = Guid.NewGuid(), data = r }),
            pagination = new { page = 1, pageSize = 1000, hasNext },
        }), Encoding.UTF8, "application/json"),
    };

    private static (MorphDbSource Source, Recorder Recorder) Source(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        var recorder = new Recorder(answer);
        var http = new HttpClient(recorder) { BaseAddress = new Uri("http://morphdb.test/") };
        return (new MorphDbSource(http, Project), recorder);
    }

    [Fact]
    public void A_client_that_already_carries_a_credential_is_refused()
    {
        var http = new HttpClient { BaseAddress = new Uri("http://morphdb.test/") };
        http.DefaultRequestHeaders.Authorization = new("Bearer", "shared");

        var refused = Assert.Throws<ArgumentException>(() => new MorphDbSource(http, Project));
        Assert.Contains("not who reads", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_client_without_a_base_address_or_a_source_without_a_project_is_refused()
    {
        Assert.Throws<ArgumentException>(() => new MorphDbSource(new HttpClient(), Project));
        Assert.Throws<ArgumentException>(() => new MorphDbSource(new HttpClient { BaseAddress = new Uri("http://m/") }, Guid.Empty));
    }

    [Fact]
    public void A_read_asks_by_key_for_the_key_and_the_asked_columns_with_every_part_escaped()
    {
        var path = MorphDbSourceSession.ReadByKey("fb_inspection", "fb_doc_id", "a:b&c", ["result", "fb_doc_id"], 2);

        Assert.Equal(
            "api/data/fb_inspection?filter=fb_doc_id%3Aeq%3A%22a%3Ab%26c%22&select=fb_doc_id%2Cresult&page=2&pageSize=1000",
            path);
    }

    [Fact]
    public void A_find_asks_by_a_field_in_key_order_with_every_part_escaped()
    {
        var path = MorphDbSourceSession.ReadWhere("orders", "wo_no", "note", "a:b&c", ["note"], 1, 51);

        Assert.Equal(
            "api/data/orders?filter=note%3Aeq%3A%22a%3Ab%26c%22&select=wo_no%2Cnote&orderBy=wo_no%3Aasc&page=1&pageSize=51",
            path);
    }

    /// <summary>SD-08: the latest change is the first row of the latest-first order of rows that have one; changed rows are read at or after it.</summary>
    [Fact]
    public void A_pass_over_changed_rows_asks_the_latest_change_and_reads_from_it_in_key_order()
    {
        Assert.Equal(
            "api/data/orders?filter=updated_at%3Aisnotnull&select=updated_at&orderBy=updated_at%3Adesc&page=1&pageSize=1",
            MorphDbSourceSession.ReadLatest("orders", "updated_at", 1));
        Assert.Equal(
            "api/data/orders?filter=updated_at%3Agte%3A2026-10-25T01%3A00%3A00Z&select=wo_no%2Citem&orderBy=wo_no%3Aasc&page=2&pageSize=1000",
            MorphDbSourceSession.ReadChanged("orders", "wo_no", ["item"], "updated_at", "2026-10-25T01:00:00Z", 2));
    }

    /// <summary>A find stops at its limit, though the source has a next page.</summary>
    [Fact]
    public async Task A_find_stops_at_its_limit()
    {
        var (source, recorder) = Source(_ => Page(true, new { k = "a" }, new { k = "b" }));
        await using var session = await source.As(_ => ValueTask.FromResult("t"))(TestContext.Current.CancellationToken);

        var rows = await session.FindAsync("t", "k", "v", "x", [], 2, TestContext.Current.CancellationToken);

        Assert.Equal(["a", "b"], rows.Select(r => r.Key));
        Assert.Single(recorder.Requests);
    }

    [Fact]
    public async Task Every_request_presents_the_persons_token_and_the_project_and_only_reads()
    {
        var (source, recorder) = Source(_ => Page(false, new { fb_doc_id = "d1", result = "pass" }));
        await using var session = await source.As(_ => ValueTask.FromResult("alice-token"))(TestContext.Current.CancellationToken);

        var rows = await session.ReadAsync("fb_inspection", "fb_doc_id", "d1", ["result"], TestContext.Current.CancellationToken);

        var request = Assert.Single(recorder.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal("alice-token", request.Headers.Authorization.Parameter);
        Assert.Equal(Project.ToString(), Assert.Single(request.Headers.GetValues("X-Project-Id")));

        var row = Assert.Single(rows);
        Assert.Equal("d1", row.Key);
        Assert.Equal("pass", row.Values["result"].GetString());
    }

    [Fact]
    public async Task A_key_that_is_not_text_is_read_as_its_text_and_a_missing_column_as_null()
    {
        var (source, _) = Source(_ => Page(false, new { wo_no = 42 }));
        await using var session = await source.As(_ => ValueTask.FromResult("t"))(TestContext.Current.CancellationToken);

        var row = Assert.Single(await session.ReadAsync("orders", "wo_no", "42", ["qty"], TestContext.Current.CancellationToken));

        Assert.Equal("42", row.Key);
        Assert.Equal(JsonValueKind.Null, row.Values["qty"].ValueKind);
    }

    [Fact]
    public async Task A_read_follows_the_pages_until_none_follows()
    {
        var pages = new Queue<HttpResponseMessage>([
            Page(true, new { k = "a" }),
            Page(false, new { k = "a" }),
        ]);
        var (source, recorder) = Source(_ => pages.Dequeue());
        await using var session = await source.As(_ => ValueTask.FromResult("t"))(TestContext.Current.CancellationToken);

        var rows = await session.ReadAsync("t", "k", "a", [], TestContext.Current.CancellationToken);

        Assert.Equal(2, rows.Count);
        Assert.EndsWith("page=2&pageSize=1000", recorder.Requests[1].RequestUri!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_scan_asks_for_every_row_in_key_order_and_follows_the_pages()
    {
        var pages = new Queue<HttpResponseMessage>([
            Page(true, new { wo_no = "WO-1", item_code = "I-1" }),
            Page(false, new { wo_no = "WO-2", item_code = "I-2" }),
        ]);
        var (source, recorder) = Source(_ => pages.Dequeue());
        await using var session = await source.As(_ => ValueTask.FromResult("group-token"))(TestContext.Current.CancellationToken);

        var rows = await session.ScanAsync("work_orders", "wo_no", ["item_code"], TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["WO-1", "WO-2"], rows.Select(r => r.Key));
        Assert.Equal("I-2", rows[1].Values["item_code"].GetString());
        Assert.Equal(
            "api/data/work_orders?select=wo_no%2Citem_code&orderBy=wo_no%3Aasc&page=1&pageSize=1000",
            recorder.Requests[0].RequestUri!.PathAndQuery.TrimStart('/'));
        Assert.EndsWith("page=2&pageSize=1000", recorder.Requests[1].RequestUri!.ToString(), StringComparison.Ordinal);
        Assert.All(recorder.Requests, r => Assert.Equal("group-token", r.Headers.Authorization!.Parameter));
    }

    [Fact]
    public async Task No_row_the_person_may_see_is_an_empty_answer_not_an_error()
    {
        var (source, _) = Source(_ => Page(false));
        await using var session = await source.As(_ => ValueTask.FromResult("t"))(TestContext.Current.CancellationToken);

        Assert.Empty(await session.ReadAsync("t", "k", "hidden", [], TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task A_refused_read_is_an_error_that_says_how_the_source_answered(HttpStatusCode status)
    {
        var (source, _) = Source(_ => new HttpResponseMessage(status));
        await using var session = await source.As(_ => ValueTask.FromResult("t"))(TestContext.Current.CancellationToken);

        var failed = await Assert.ThrowsAsync<MorphDbSourceException>(
            async () => await session.ReadAsync("t", "k", "v", [], TestContext.Current.CancellationToken));
        Assert.Equal(status, failed.Status);
    }

    private static HttpResponseMessage Refusal(string code, object details) => new(HttpStatusCode.BadRequest)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { error = "ValidationError", message = "Validation error", code, details }), Encoding.UTF8, "application/json"),
    };

    /// <summary>
    /// A find compares a column with a value the caller wrote. A source that refuses the comparison because the value is not one the
    /// column can hold has not failed: it is said as that, by the column, and with nothing of the value.
    /// </summary>
    [Fact]
    public async Task A_find_whose_value_the_source_cannot_read_as_the_columns_type_says_so_by_the_column()
    {
        var (source, _) = Source(_ => Refusal("VALIDATION_ERROR", new Dictionary<string, string[]> { ["count"] = ["'1e3' is not a value of the column's type (integer)."] }));
        await using var session = await source.As(_ => ValueTask.FromResult("t"))(TestContext.Current.CancellationToken);

        var refused = await Assert.ThrowsAsync<Saem.Query.UncomparableValueException>(
            async () => await session.FindAsync("readings", "reading_no", "count", "1e3", [], 10, TestContext.Current.CancellationToken));

        Assert.Equal("count", refused.Column);
        Assert.DoesNotContain("1e3", refused.ToString(), StringComparison.Ordinal);
    }

    /// <summary>A read by key compares the key column with a key the caller may have written: the same refusal is said the same way.</summary>
    [Fact]
    public async Task A_read_whose_key_the_source_cannot_read_as_the_key_columns_type_says_so_by_the_column()
    {
        var (source, _) = Source(_ => Refusal("VALIDATION_ERROR", new Dictionary<string, string[]> { ["reading_no"] = ["'abc' is not a value of the column's type (integer)."] }));
        await using var session = await source.As(_ => ValueTask.FromResult("t"))(TestContext.Current.CancellationToken);

        var refused = await Assert.ThrowsAsync<Saem.Query.UncomparableValueException>(
            async () => await session.ReadAsync("readings", "reading_no", "abc", [], TestContext.Current.CancellationToken));

        Assert.Equal("reading_no", refused.Column);
        Assert.DoesNotContain("abc", refused.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Anything else the source refuses a find with is still the source refusing: another code, another column, no body to read.</summary>
    [Theory]
    [InlineData("another code")]
    [InlineData("another column")]
    [InlineData("no details")]
    [InlineData("no body")]
    [InlineData("forbidden")]
    public async Task A_find_refused_for_any_other_reason_is_a_refused_read(string how)
    {
        var (source, _) = Source(_ => how switch
        {
            "another code" => Refusal("INVALID_ARGUMENT", new Dictionary<string, string[]> { ["count"] = ["x"] }),
            "another column" => Refusal("VALIDATION_ERROR", new Dictionary<string, string[]> { ["offset"] = ["must not be negative"] }),
            "no details" => Refusal("VALIDATION_ERROR", "none"),
            "no body" => new HttpResponseMessage(HttpStatusCode.BadRequest),
            _ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"code":"VALIDATION_ERROR","details":{"count":["x"]}}""", Encoding.UTF8, "application/json") },
        });
        await using var session = await source.As(_ => ValueTask.FromResult("t"))(TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<MorphDbSourceException>(
            async () => await session.FindAsync("readings", "reading_no", "count", "1e3", [], 10, TestContext.Current.CancellationToken));
    }

    /// <summary>A read by key takes its key from wherever the walk stands — a row, an edge — so a key the source cannot read is not the caller's value to correct.</summary>
    [Fact]
    public async Task A_read_by_key_the_source_cannot_read_as_the_columns_type_is_a_refused_read()
    {
        var (source, _) = Source(_ => Refusal("VALIDATION_ERROR", new Dictionary<string, string[]> { ["reading_no"] = ["'x' is not a value of the column's type (integer)."] }));
        await using var session = await source.As(_ => ValueTask.FromResult("t"))(TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<MorphDbSourceException>(
            async () => await session.ReadAsync("readings", "reading_no", "x", [], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_session_is_not_opened_without_a_token()
    {
        var (source, recorder) = Source(_ => Page(false));

        await Assert.ThrowsAsync<MorphDbSourceException>(
            async () => await source.As(_ => ValueTask.FromResult(""))(TestContext.Current.CancellationToken));
        Assert.Empty(recorder.Requests);
    }

    /// <summary>
    /// A scan that ends only because the page did not say whether another follows has not shown it read the whole table:
    /// a pass that retires every edge it did not see would take a short read for an emptied table.
    /// </summary>
    [Fact]
    public async Task A_scan_whose_page_does_not_say_whether_another_follows_is_a_failure_not_the_end_of_the_table()
    {
        var (source, _) = Source(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{ "data": [ { "id": "7b6a5a43-7c3e-4a52-8f1d-3a0d6d7a2b11", "data": { "wo_no": "WO-1", "item_code": "I-1" } } ], "pagination": { "page": 1, "pageSize": 1000 } }""", Encoding.UTF8, "application/json"),
        });
        await using var session = await source.As(_ => ValueTask.FromResult("t"))(TestContext.Current.CancellationToken);

        var failure = await Assert.ThrowsAsync<MorphDbSourceException>(async () =>
            await session.ScanAsync("work_orders", "wo_no", ["item_code"], TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));

        Assert.Contains("hasNext", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>The page that says no page follows is the end — an empty table is a complete read of nothing.</summary>
    [Fact]
    public async Task A_scan_whose_page_says_none_follows_ends_there_even_when_it_is_empty()
    {
        var (source, recorder) = Source(_ => Page(false));
        await using var session = await source.As(_ => ValueTask.FromResult("t"))(TestContext.Current.CancellationToken);

        var rows = await session.ScanAsync("work_orders", "wo_no", ["item_code"], TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Empty(rows);
        Assert.Single(recorder.Requests);
    }

    /// <summary>
    /// The service trims a filter's value and takes one pair of quotes off a quoted one, so a value sent bare loses the spaces
    /// around it and one that starts and ends in a quote loses those: another record is read, or none. Sent quoted, the value
    /// is exactly the text between the outer quotes — spaces, quotes and colons inside it included.
    /// </summary>
    [Theory]
    [InlineData(" 7 ", "%22%207%20%22")]
    [InlineData("\"x\"", "%22%22x%22%22")]
    [InlineData("a:b", "%22a%3Ab%22")]
    public void A_key_or_value_is_sent_quoted_so_the_service_compares_it_as_written(string value, string encoded)
    {
        Assert.Contains($"filter=k%3Aeq%3A{encoded}&", MorphDbSourceSession.ReadByKey("t", "k", value, ["c"], 1), StringComparison.Ordinal);
        Assert.Contains($"filter=c%3Aeq%3A{encoded}&", MorphDbSourceSession.ReadWhere("t", "k", "c", value, ["c"], 1, 51), StringComparison.Ordinal);
    }
}
