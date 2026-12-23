using Saem.Contracts;
using System.Net;
using System.Text;
using System.Text.Json;
using Saem.Query;
using Xunit;

namespace Saem.Connectors.CollectedCopy.Tests;

/// <summary>What the adapter asks a service that answers from a collected copy, and how it reads the answer, against a recorded fake.</summary>
public class CollectedCopySourceTests
{
    private static readonly DateTimeOffset Caught = new(2026, 12, 17, 1, 2, 3, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Recorder(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(string Uri, string? Key)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Requests.Add((request.RequestUri!.PathAndQuery, request.Headers.Authorization?.Parameter));
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Page(string? next, DateTimeOffset currentAsOf, params object[] rows) => Json(HttpStatusCode.OK, new
    {
        dataset = "Orders",
        currentAsOf,
        items = rows.Select(r => new { origin = new { connection = "c", record = "r" }, observedAt = currentAsOf, access = "granted", content = r }),
        next,
        more = next is not null,
    });

    private static async Task<(ISourceSession Session, Recorder Recorder)> OpenAsync(params HttpResponseMessage[] answers)
    {
        var queue = new Queue<HttpResponseMessage>(answers);
        var recorder = new Recorder(_ => queue.Dequeue());
        var source = new CollectedCopySource(new HttpClient(recorder) { BaseAddress = new Uri("http://copy.test/base/") });
        return (await source.As(_ => ValueTask.FromResult("app-key"))(Ct), recorder);
    }

    private static async Task<List<SourceRow>> ScanAsync(ISourceSession session, params string[] columns)
    {
        var rows = new List<SourceRow>();
        await foreach (var row in session.ScanAsync("Orders", "Id", columns, Ct))
        {
            rows.Add(row);
        }

        return rows;
    }

    [Fact]
    public async Task A_client_without_an_address_or_with_a_credential_and_a_provider_without_a_key_are_refused()
    {
        Assert.Throws<ArgumentException>(() => new CollectedCopySource(new HttpClient()));
        var shared = new HttpClient { BaseAddress = new Uri("http://copy.test/") };
        shared.DefaultRequestHeaders.Authorization = new("Bearer", "shared");
        Assert.Throws<ArgumentException>(() => new CollectedCopySource(shared));

        var source = new CollectedCopySource(new HttpClient { BaseAddress = new Uri("http://copy.test/") });
        await Assert.ThrowsAsync<CollectedCopyException>(async () => await source.As(_ => ValueTask.FromResult(" "))(Ct));
    }

    [Fact]
    public async Task A_read_by_key_presents_the_key_and_asks_by_the_key_column_with_every_part_escaped()
    {
        var (session, recorder) = await OpenAsync(Page(null, Caught, new { Id = "a&b=c", Qty = 5, Note = (string?)null }));

        var row = Assert.Single(await session.ReadAsync("Orders", "Id", "a&b=c", ["Qty", "Note"], Ct));

        Assert.Equal(("/base/datasets/Orders/items?Id=eq.a%26b%3Dc&limit=1000", "app-key"), Assert.Single(recorder.Requests));
        Assert.Equal("a&b=c", row.Key);
        Assert.Equal(5, row.Values["Qty"].GetInt32());
        Assert.Equal(JsonValueKind.Null, row.Values["Note"].ValueKind);
    }

    [Fact]
    public async Task A_key_of_two_columns_is_a_condition_on_each_and_a_row_without_one_of_them_is_read_past()
    {
        var (session, recorder) = await OpenAsync(
            Page(null, Caught, new { Line = 7, Op = "10", Name = "cut" }),
            Page(null, Caught, new { Line = 7, Op = "10" }, new { Line = 8, Op = (string?)null }));
        KeyParts key = new(["Line", "Op"]);

        var row = Assert.Single(await session.ReadAsync("Steps", key, new KeyParts(["7", "10"]), ["Name"], Ct));
        Assert.Equal((new KeyParts(["7", "10"]), "cut"), (row.Key, row.Text("Name")));
        Assert.Equal("/base/datasets/Steps/items?Line=eq.7&Op=eq.10&limit=1000", Assert.Single(recorder.Requests).Uri);

        var scanned = new List<KeyParts>();
        await foreach (var read in session.ScanAsync("Steps", key, [], Ct))
        {
            scanned.Add(read.Key);
        }

        Assert.Equal([new KeyParts(["7", "10"])], scanned);
    }

    /// <summary>The service compares as the column's type, so it may return the row of 7 for 007: another spelling, and so no row, as in every source.</summary>
    [Fact]
    public async Task A_row_whose_key_is_spelled_otherwise_is_not_the_one_asked_for()
    {
        var (session, _) = await OpenAsync(Page(null, Caught, new { Id = 7 }), Page(null, Caught, new { Id = 7 }));

        Assert.Empty(await session.ReadAsync("Orders", "Id", "007", [], Ct));
        Assert.Equal("7", Assert.Single(await session.ReadAsync("Orders", "Id", "7", [], Ct)).Key);
    }

    [Fact]
    public async Task A_find_asks_by_the_field_and_stops_at_its_limit_though_more_follows()
    {
        var (session, recorder) = await OpenAsync(Page("n1", Caught, new { Id = "a", State = "open" }, new { Id = "b", State = "open" }));

        var rows = await session.FindAsync("Orders", "Id", "State", "open", [], 2, Ct);

        Assert.Equal(["a", "b"], rows.Select(r => r.Key));
        Assert.Equal("/base/datasets/Orders/items?State=eq.open&limit=2", Assert.Single(recorder.Requests).Uri);
        Assert.Empty(await session.FindAsync("Orders", "Id", "State", "open", [], 0, Ct));
    }

    [Fact]
    public async Task A_scan_follows_the_pages_to_the_end_and_is_as_current_as_the_oldest_of_them()
    {
        var (session, recorder) = await OpenAsync(Page("n/1", Caught.AddMinutes(1), new { Id = "a" }), Page(null, Caught, new { Id = "b" }));
        var copy = Assert.IsType<ICopiedSource>(session, exactMatch: false);
        Assert.Null(copy.AsOf("Orders"));

        Assert.Equal(["a", "b"], (await ScanAsync(session)).Select(r => r.Key));

        Assert.Equal(["/base/datasets/Orders/items?limit=1000", "/base/datasets/Orders/items?limit=1000&after=n%2F1"], recorder.Requests.Select(r => r.Uri));
        Assert.Equal(Caught, copy.AsOf("Orders"));
        Assert.Null(copy.AsOf("Assets"));
    }

    [Fact]
    public async Task A_read_that_finds_no_row_still_says_up_to_when_it_looked()
    {
        var (session, _) = await OpenAsync(Page(null, Caught));

        Assert.Empty(await session.ReadAsync("Orders", "Id", "x", [], Ct));
        Assert.Equal(Caught, ((ICopiedSource)session).AsOf("Orders"));
    }

    /// <summary>A copy that cannot answer is a failure, never an empty answer; its name for why is kept, and its words — which may quote the request — are not.</summary>
    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "not-yet-collected")]
    [InlineData(HttpStatusCode.NotFound, "no-such-dataset")]
    [InlineData(HttpStatusCode.Unauthorized, "unknown-application")]
    [InlineData(HttpStatusCode.BadRequest, "before-retention")]
    [InlineData(HttpStatusCode.Gone, "cursor-expired")]
    public async Task A_refusal_is_an_error_that_names_the_reason_and_nothing_of_the_value(HttpStatusCode status, string code)
    {
        var (session, _) = await OpenAsync(Json(status, new { title = "t", detail = "quoted CANARY", code }));

        var refused = await Assert.ThrowsAsync<CollectedCopyException>(async () => await session.ReadAsync("Orders", "Id", "CANARY", [], Ct));

        Assert.Equal((status, code), (refused.Status!.Value, refused.Code));
        Assert.DoesNotContain("CANARY", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>The copy says who can mend a read it does not answer: only a value that does not fit its column is the asker's to mend.</summary>
    [Fact]
    public async Task A_value_the_copy_says_does_not_fit_its_column_is_the_askers_to_mend()
    {
        object Refusal() => new { title = "t", detail = "quoted CANARY", code = "invalid-read", fault = "value-does-not-fit" };
        var (session, _) = await OpenAsync(Json(HttpStatusCode.BadRequest, Refusal()), Json(HttpStatusCode.BadRequest, Refusal()));

        var read = await Assert.ThrowsAsync<UncomparableValueException>(async () => await session.ReadAsync("Orders", "Id", "CANARY", [], Ct));
        var found = await Assert.ThrowsAsync<UncomparableValueException>(async () => await session.FindAsync("Orders", "Id", "Count", "CANARY", [], 5, Ct));

        Assert.Equal(("Id", "Count"), (read.Column, found.Column));
        Assert.DoesNotContain("CANARY", read.Message + found.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Every other reason is the deployment's or the connector's, so it stays a failure; so does a refusal with no reason given
    /// (a service older than the reasons), one with a reason this connector does not know, and one whose reason is not a name.
    /// </summary>
    [Theory]
    [InlineData("not-offered", "not-offered")]
    [InlineData("malformed", "malformed")]
    [InlineData("too-large", "too-large")]
    [InlineData("a-reason-not-yet-known", "a-reason-not-yet-known")]
    [InlineData("quoted CANARY", null)]
    [InlineData(null, null)]
    public async Task Any_other_reason_for_an_unanswered_read_stays_a_failure(string? fault, string? kept)
    {
        object body = fault is null
            ? new { title = "t", detail = "quoted CANARY", code = "invalid-read" }
            : new { title = "t", detail = "quoted CANARY", code = "invalid-read", fault };
        var (session, _) = await OpenAsync(Json(HttpStatusCode.BadRequest, body));

        var refused = await Assert.ThrowsAsync<CollectedCopyException>(async () => await session.ReadAsync("Orders", "Id", "CANARY", [], Ct));

        Assert.Equal(("invalid-read", kept), (refused.Code, refused.Fault));
        Assert.DoesNotContain("CANARY", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>A scan gives no value, so a copy that blames one is not believed: the scan fails as any other.</summary>
    [Fact]
    public async Task A_scan_has_no_value_to_mend()
    {
        var (session, _) = await OpenAsync(Json(HttpStatusCode.BadRequest, new { code = "invalid-read", fault = "value-does-not-fit" }));

        Assert.Equal("value-does-not-fit", (await Assert.ThrowsAsync<CollectedCopyException>(async () => await ScanAsync(session))).Fault);
    }

    [Fact]
    public async Task A_refusal_that_is_not_the_services_is_still_an_error()
    {
        var (session, _) = await OpenAsync(new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>") });

        Assert.Null((await Assert.ThrowsAsync<CollectedCopyException>(async () => await session.ReadAsync("Orders", "Id", "x", [], Ct))).Code);
    }

    [Fact]
    public async Task A_column_the_copy_does_not_hold_is_an_error_and_not_an_empty_field()
    {
        var (session, _) = await OpenAsync(Page(null, Caught, new { Id = "a" }));

        var refused = await Assert.ThrowsAsync<CollectedCopyException>(async () => await session.ReadAsync("Orders", "Id", "a", ["Colour"], Ct));
        Assert.Contains("'Colour'", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>A page that does not say whether another follows, from where, or up to when it is current cannot be answered from.</summary>
    [Theory]
    [InlineData("""{ "items": [], "more": false }""")]
    [InlineData("""{ "items": [], "currentAsOf": "2026-12-17T01:02:03Z" }""")]
    [InlineData("""{ "items": [], "currentAsOf": "2026-12-17T01:02:03Z", "more": true }""")]
    [InlineData("""{ "currentAsOf": "2026-12-17T01:02:03Z", "more": false }""")]
    [InlineData("""{ "items": [{}], "currentAsOf": "2026-12-17T01:02:03Z", "more": false }""")]
    [InlineData("[]")]
    [InlineData("<html>")]
    public async Task A_page_that_does_not_say_what_a_read_needs_is_an_error(string body)
    {
        var (session, _) = await OpenAsync(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });

        await Assert.ThrowsAsync<CollectedCopyException>(async () => await ScanAsync(session));
    }

    [Fact]
    public async Task A_cursor_that_does_not_move_is_an_error_and_not_an_endless_scan()
    {
        var (session, _) = await OpenAsync(Page("n1", Caught, new { Id = "a" }), Page("n1", Caught, new { Id = "a" }));

        await Assert.ThrowsAsync<CollectedCopyException>(async () => await ScanAsync(session));
    }
}
