using Saem.Contracts;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Saem.Ontology;
using Saem.Query;
using Xunit;

namespace Saem.Connectors.OData.Tests;

/// <summary>What the adapter asks an OData service, and how it reads the answer, against a small service that answers the conditions it is asked.</summary>
public partial class ODataSourceTests
{
    private const string Metadata = """
        <?xml version="1.0" encoding="utf-8"?>
        <edmx:Edmx Version="4.0" xmlns:edmx="http://docs.oasis-open.org/odata/ns/edmx"><edmx:DataServices>
        <Schema Namespace="Plan.Model" Alias="Self" xmlns="http://docs.oasis-open.org/odata/ns/edm">
          <EnumType Name="Stage"><Member Name="Todo"/><Member Name="Done"/></EnumType>
          <TypeDefinition Name="Code" UnderlyingType="Edm.String"/>
          <EntityType Name="Row" Abstract="true"><Key><PropertyRef Name="Id"/></Key><Property Name="Id" Type="Edm.Int64"/></EntityType>
          <EntityType Name="Order" BaseType="Self.Row">
            <Property Name="No" Type="Plan.Model.Code"/><Property Name="Stage" Type="Self.Stage"/><Property Name="Changed" Type="Edm.DateTimeOffset"/>
            <Property Name="Asset" Type="Edm.Guid"/><Property Name="Picture" Type="Edm.Binary"/>
          </EntityType>
          <EntityContainer Name="C"><EntitySet Name="Orders" EntityType="Plan.Model.Order"/></EntityContainer>
        </Schema></edmx:DataServices></edmx:Edmx>
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Order(long Id, string? No, string? Changed = null, string Stage = "Todo", string? Asset = null);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>
    /// Answers <c>$metadata</c>, the token and <c>Orders</c>: the filters the adapter writes (comparisons joined by <c>and</c> and <c>or</c>, in parentheses),
    /// text compared without regard to case as many databases do, ordered and cut at <see cref="PageLimit"/>.
    /// </summary>
    private sealed partial class Service(params Order[] orders) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        public List<string> Tokens { get; } = [];

        public string Metadata { get; set; } = ODataSourceTests.Metadata;

        public int PageLimit { get; set; } = int.MaxValue;

        public bool SaysMore { get; set; }

        public Func<HttpRequestMessage, HttpResponseMessage?> Instead { get; set; } = _ => null;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/oauth/token")
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Tokens.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
                return Instead(request) ?? Json(HttpStatusCode.OK, new { access_token = $"t{Tokens.Count}", expires_in = 600 });
            }

            Assert.Equal(HttpMethod.Get, request.Method);
            // Kept in one order: which option of the query comes first says nothing.
            var said = request.RequestUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).OrderBy(q => Array.FindIndex(["$select", "$filter", "$orderby", "$top"], q.StartsWith));
            Asked.Add(Uri.UnescapeDataString(request.RequestUri.AbsolutePath + (request.RequestUri.Query.Length == 0 ? "" : "?" + string.Join('&', said))));
            if (Instead(request) is { } instead)
            {
                return instead;
            }

            if (path == "/$data/$metadata")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Metadata, Encoding.UTF8, "application/xml") };
            }

            var query = request.RequestUri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
            var matching = orders.Where(o => !query.TryGetValue("$filter", out var filter) || Holds(o, filter));
            var ordered = query["$orderby"] switch
            {
                "Id" => matching.OrderBy(o => o.Id),
                "No,Id" => matching.OrderBy(o => o.No, StringComparer.OrdinalIgnoreCase).ThenBy(o => o.Id),
                "Changed desc" => matching.OrderByDescending(o => o.Changed, StringComparer.Ordinal),
                var other => throw new InvalidOperationException(other),
            };
            var all = ordered.ToList();
            var page = all.Take(Math.Min(PageLimit, int.Parse(query["$top"], System.Globalization.CultureInfo.InvariantCulture))).ToList();
            var columns = query["$select"].Split(',');
            var body = new Dictionary<string, object?> { ["value"] = page.Select(o => columns.ToDictionary(c => c, c => typeof(Order).GetProperty(c)!.GetValue(o))) };
            if (SaysMore && page.Count < all.Count)
            {
                body["@odata.nextLink"] = "http://elsewhere.test/never-followed";
            }

            return Json(HttpStatusCode.OK, body);
        }

        private static bool Holds(Order order, string filter)
        {
            if (Split(filter, " or ") is { Count: > 1 } ways)
            {
                return ways.Any(way => Holds(order, way));
            }

            if (Split(filter, " and ") is { Count: > 1 } parts)
            {
                return parts.All(part => Holds(order, part));
            }

            return filter[0] == '(' ? Holds(order, filter[1..^1]) : Meets(order, filter);
        }

        /// <summary>The parts <paramref name="word"/> joins outside of parentheses and quotes.</summary>
        private static List<string> Split(string filter, string word)
        {
            var (parts, from, depth, quoted) = (new List<string>(), 0, 0, false);
            for (var i = 0; i < filter.Length; i++)
            {
                quoted ^= filter[i] == '\'';
                depth += quoted ? 0 : filter[i] switch { '(' => 1, ')' => -1, _ => 0 };
                if (!quoted && depth == 0 && string.CompareOrdinal(filter, i, word, 0, word.Length) == 0)
                {
                    parts.Add(filter[from..i]);
                    from = i + word.Length;
                }
            }

            return [.. parts, filter[from..]];
        }

        private static bool Meets(Order order, string condition)
        {
            if (condition.StartsWith("contains(tolower(", StringComparison.Ordinal))
            {
                var (column, sought) = (condition[17..condition.IndexOf(')', StringComparison.Ordinal)], Written(condition[(condition.IndexOf(',', StringComparison.Ordinal) + 1)..^1]));
                return ((string?)typeof(Order).GetProperty(column)!.GetValue(order))?.ToLowerInvariant().Contains(sought, StringComparison.Ordinal) == true;
            }

            var parts = condition.Split(' ', 3);
            var held = typeof(Order).GetProperty(parts[0])!.GetValue(order);
            if (parts[2] == "null")
            {
                return held is null == (parts[1] == "eq");
            }

            if (held is null)
            {
                return false;
            }

            var compared = held is long number ? number.CompareTo(long.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture))
                : parts[0] == "Changed" ? DateTimeOffset.Parse((string)held, System.Globalization.CultureInfo.InvariantCulture).CompareTo(DateTimeOffset.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture))
                : string.Compare((string)held, Written(parts[2]), StringComparison.OrdinalIgnoreCase);
            return parts[1] switch { "eq" => compared == 0, "gt" => compared > 0, "ge" => compared >= 0, "lt" => compared < 0, "le" => compared <= 0, _ => throw new InvalidOperationException(parts[1]) };
        }

        private static string Written(string literal) =>
            literal.IndexOf('\'', StringComparison.Ordinal) is var quote and >= 0 ? literal[(quote + 1)..^1].Replace("''", "'", StringComparison.Ordinal) : literal;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private static SourceOpener Opener(Service service, TimeProvider? time = null, string secret = "secret") =>
        new ODataSource(new HttpClient(service) { BaseAddress = new Uri("http://plan.test/$data/") }, time).AsAccount("/oauth/token", "saem", _ => ValueTask.FromResult(secret));

    private static async Task<List<SourceRow>> AllAsync(IAsyncEnumerable<SourceRow> scan)
    {
        var rows = new List<SourceRow>();
        await foreach (var row in scan.WithCancellation(Ct))
        {
            rows.Add(row);
        }

        return rows;
    }

    [Fact]
    public void A_client_without_an_address_or_with_a_credential_and_a_token_endpoint_that_is_no_web_address_are_refused()
    {
        Assert.Throws<ArgumentException>(() => new ODataSource(new HttpClient()));
        var shared = new HttpClient { BaseAddress = new Uri("http://plan.test/") };
        shared.DefaultRequestHeaders.Authorization = new("Bearer", "shared");
        Assert.Throws<ArgumentException>(() => new ODataSource(shared));
        Assert.Throws<ArgumentException>(() => new ODataSource(new HttpClient { BaseAddress = new Uri("http://plan.test/") }).AsAccount("file:///token", "saem", _ => ValueTask.FromResult("s")));
    }

    /// <summary>A key of two properties is a condition on each, the key's own spelling again decides, and a scan goes on from both.</summary>
    [Fact]
    public async Task A_key_of_two_columns_is_asked_for_and_read_whole_by_both()
    {
        var service = new Service(new Order(1, "A"), new Order(2, "A"), new Order(3, "B"), new Order(4, null)) { PageLimit = 1 };
        await using var session = await Opener(service)(Ct);
        KeyParts key = new(["No", "Id"]);

        Assert.Equal(new KeyParts(["A", "2"]), Assert.Single(await session.ReadAsync("Orders", key, new KeyParts(["A", "2"]), ["Stage"], Ct)).Key);
        Assert.Contains("$filter=No eq 'A' and Id eq 2&$orderby=No,Id", service.Asked[^1], StringComparison.Ordinal);
        Assert.Empty(await session.ReadAsync("Orders", key, new KeyParts(["a", "2"]), [], Ct));
        Assert.Equal(["[\"A\",\"1\"]", "[\"A\",\"2\"]", "[\"B\",\"3\"]"], (await AllAsync(session.ScanAsync("Orders", key, [], Ct))).Select(r => r.Key.Text));
    }

    /// <summary>Words are looked for inside a text column by the service, letter case aside; quotes in them stay inside the text, and a column that is not text is not searched.</summary>
    [Fact]
    public async Task Words_are_found_inside_a_text_column()
    {
        var service = new Service(new Order(7, "SO-7 Ann's"), new Order(8, "so-7 Bob"), new Order(9, "SO-9"), new Order(10, null));
        var session = (ISearchedSource)await Opener(service)(Ct);

        var rows = await session.SearchAsync("Orders", "Id", "No", "So-7", ["No"], 51, Ct);
        var quoted = await session.SearchAsync("Orders", "Id", "No", "ann's", [], 51, Ct);

        Assert.Equal(["7", "8"], rows.Select(r => r.Key));
        Assert.Equal(["7"], quoted.Select(r => r.Key));
        Assert.Contains("$filter=contains(tolower(No),'so-7')&", service.Asked[1], StringComparison.Ordinal);
        Assert.Contains("contains(tolower(No),'ann''s')", service.Asked[2], StringComparison.Ordinal);
        await Assert.ThrowsAsync<ODataSourceException>(async () => await session.SearchAsync("Orders", "Id", "Stage", "Do", [], 51, Ct));
        Assert.True(await ((IIntegerColumns)session).HoldsIntegersAsync("Orders", "Id", Ct));
        Assert.False(await ((IIntegerColumns)session).HoldsIntegersAsync("Orders", "No", Ct));
    }

    [Fact]
    public async Task A_read_by_key_asks_for_the_named_columns_only_and_writes_the_key_as_its_column_holds_it()
    {
        var service = new Service(new Order(7, "SO-7"), new Order(8, "SO-8"));
        var session = await Opener(service)(Ct);

        var row = Assert.Single(await session.ReadAsync("Orders", "Id", "7", ["No"], Ct));

        Assert.Equal(("7", "SO-7"), (row.Key, row.Values["No"].GetString()));
        Assert.Equal(["/$data/$metadata", "/$data/Orders?$select=Id,No&$filter=Id eq 7&$orderby=Id&$top=500"], service.Asked);
        Assert.Equal(["grant_type=client_credentials&client_id=saem&client_secret=secret"], service.Tokens);
    }

    [Fact]
    public async Task A_text_key_is_quoted_and_cannot_add_to_the_condition()
    {
        var service = new Service(new Order(1, "x' or No ne '"), new Order(2, "other"));
        var session = await Opener(service)(Ct);

        Assert.Equal("1", Assert.Single(await session.ReadAsync("Orders", "No", "x' or No ne '", ["Id"], Ct)).Values["Id"].GetRawText());
        Assert.Contains("No eq 'x'' or No ne '''", service.Asked[^1], StringComparison.Ordinal);
    }

    /// <summary>The service compares 007 as 7, and text without regard to case: neither is the row asked for, as in every source.</summary>
    [Fact]
    public async Task A_row_whose_key_is_spelled_otherwise_is_not_the_one_asked_for()
    {
        var session = await Opener(new Service(new Order(7, "so-7")))(Ct);

        Assert.Empty(await session.ReadAsync("Orders", "Id", "007", [], Ct));
        Assert.Empty(await session.ReadAsync("Orders", "No", "SO-7", [], Ct));
        Assert.Equal("so-7", Assert.Single(await session.ReadAsync("Orders", "No", "so-7", [], Ct)).Key);
    }

    [Theory]
    [InlineData("Id", "seven")]
    [InlineData("Id", "99999999999999999999")]
    [InlineData("Id", "7 or Id gt 0")]
    [InlineData("Asset", "7")]
    [InlineData("Stage", "Doing")]
    [InlineData("Changed", "yesterday")]
    [InlineData("Changed", "2026-12-23T00:00:00")]
    public async Task A_value_its_column_cannot_hold_is_the_askers_to_mend_and_is_not_sent(string column, string value)
    {
        var service = new Service(new Order(7, "SO-7"));
        var session = await Opener(service)(Ct);

        var refused = await Assert.ThrowsAsync<UncomparableValueException>(async () => await session.FindAsync("Orders", "Id", column, value, [], 5, Ct));

        Assert.Equal(column, refused.Column);
        Assert.DoesNotContain(value, refused.Message, StringComparison.Ordinal);
        Assert.Equal(["/$data/$metadata"], service.Asked);
    }

    [Fact]
    public async Task An_enumeration_is_compared_by_its_qualified_member_and_a_type_that_is_not_compared_is_an_error()
    {
        var service = new Service(new Order(1, "a", Stage: "Done"), new Order(2, "b"));
        var session = await Opener(service)(Ct);

        Assert.Equal("1", Assert.Single(await session.FindAsync("Orders", "Id", "Stage", "Done", [], 5, Ct)).Key);
        Assert.Contains("Stage eq Plan.Model.Stage'Done'", service.Asked[^1], StringComparison.Ordinal);
        await Assert.ThrowsAsync<ODataSourceException>(async () => await session.FindAsync("Orders", "Id", "Picture", "AA==", [], 5, Ct));
    }

    [Fact]
    public async Task A_find_stops_at_its_limit_and_goes_on_past_rows_that_only_look_alike()
    {
        var service = new Service(new Order(1, "A"), new Order(2, "A"), new Order(3, "a"), new Order(4, "a"), new Order(5, "a"));
        var session = await Opener(service)(Ct);

        Assert.Equal(["3", "4"], (await session.FindAsync("Orders", "Id", "No", "a", [], 2, Ct)).Select(r => r.Key));
        Assert.Empty(await session.FindAsync("Orders", "Id", "No", "a", [], 0, Ct));
    }

    /// <summary>A service may give fewer rows than asked for, with a link to the rest or without a word: a scan ends only where nothing follows.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_scan_reads_to_the_end_whatever_the_service_says_of_it_and_follows_no_link(bool saysMore)
    {
        var service = new Service([.. Enumerable.Range(1, 7).Select(n => new Order(n, $"SO-{n}"))]) { PageLimit = 3, SaysMore = saysMore };
        var session = await Opener(service)(Ct);

        Assert.Equal(["1", "2", "3", "4", "5", "6", "7"], (await AllAsync(session.ScanAsync("Orders", "Id", ["No"], Ct))).Select(r => r.Key));
        Assert.Contains("$filter=Id gt 3&", service.Asked[2], StringComparison.Ordinal);
    }

    /// <summary>Rows that share the declared key straddle the page's end: each is read once, and a row without one is read past.</summary>
    [Fact]
    public async Task A_scan_by_a_column_that_is_not_the_sets_key_loses_no_row_that_shares_a_value()
    {
        var service = new Service(new Order(4, "b"), new Order(1, "a"), new Order(2, "a"), new Order(3, "a"), new Order(5, null)) { PageLimit = 2 };
        var session = await Opener(service)(Ct);

        Assert.Equal([("a", 1), ("a", 2), ("a", 3), ("b", 4)], (await AllAsync(session.ScanAsync("Orders", "No", ["Id"], Ct))).Select(r => (r.Key, r.Values["Id"].GetInt32())));
        Assert.Contains("No ne null and (No gt 'a' or (No eq 'a' and Id gt 2))", service.Asked[2], StringComparison.Ordinal);
    }

    private static readonly Order[] Jobs =
    [
        new(1, "Coat", "2026-02-28T23:30:00-10:00"), new(2, "Coat", "2026-03-01T00:10:00+09:00"), new(3, "Coat", "2026-03-31T23:59:00+09:00"),
        new(4, "coat", "2026-03-31T23:00:00-10:00"), new(5, "Cut", "2026-03-10T00:00:00Z"), new(6, "Coat", null), new(7, "Coat", "2026-05-01T00:00:00Z"),
    ];

    private static readonly EntityTypeDeclaration Job = new("Job", "plan", "Orders", "Id", new Dictionary<string, string> { ["name"] = "No", ["done"] = "Changed", ["no"] = "Id", ["stage"] = "Stage" })
    {
        Kinds = new Dictionary<string, FieldKind> { ["done"] = FieldKind.Date, ["no"] = FieldKind.Number },
    };

    private static RecordsCondition Is(string field, Comparison comparison, string? value = null) => new() { Field = field, Is = comparison, Value = value };

    private static async Task<string> ListedAsync(Service service, RecordsCondition where)
    {
        var sessions = new PersonSessions(new Dictionary<string, SourceOpener> { ["plan"] = Opener(service) }, null);
        var records = new List<string>();
        await foreach (var line in new RecordsReader(new Fixed(Saem.Ontology.Ontology.Create([Job]))).ReadAsync(new RecordsCall("Job", []) { Where = where }, sessions, Ct))
        {
            if (line is ListedRecord record)
            {
                records.Add(record.Key.Text);
            }
        }

        return string.Join(',', records);
    }

    private sealed class Fixed(Saem.Ontology.Ontology ontology) : IOntologyCatalog
    {
        public ValueTask<Saem.Ontology.Ontology> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(ontology);
    }

    /// <summary>
    /// The service is asked for a wider part than the condition, never a narrower one: a day is the one the record was written on, wherever that was, while the
    /// service compares points in time. Which records are listed is the same as if the whole set had been read.
    /// </summary>
    [Fact]
    public async Task A_listing_with_a_condition_asks_for_the_part_it_may_be_met_in()
    {
        var service = new Service(Jobs) { PageLimit = 2 };

        Assert.Equal("2,3", await ListedAsync(service, new() { All = [Is("name", Comparison.Equal, "Coat"), Is("done", Comparison.AtLeast, "2026-03-01"), Is("done", Comparison.AtMost, "2026-03-31")] }));
        Assert.Contains("Changed ge 2026-02-28T00:00:00Z", service.Asked[^1], StringComparison.Ordinal);
        Assert.Contains("Changed lt 2026-04-02T00:00:00Z", service.Asked[^1], StringComparison.Ordinal);
        Assert.Contains("No ge 'Coat' and No le 'Coat'", service.Asked[^1], StringComparison.Ordinal);

        Assert.Equal("6,7", await ListedAsync(service, new() { Any = [Is("done", Comparison.Empty), Is("done", Comparison.Greater, "2026-04-01")] }));
        Assert.Contains("Changed eq null or Changed ge 2026-03-31T00:00:00Z", service.Asked[^1], StringComparison.Ordinal);

        Assert.Equal("3,4", await ListedAsync(service, new() { All = [Is("no", Comparison.Greater, "2.5"), Is("no", Comparison.Less, "4.5")] }));
        Assert.Contains("Id ge 2 and Id le 5", service.Asked[^1], StringComparison.Ordinal);
    }

    /// <summary>What the service cannot be asked, or could answer short, leaves the read whole: another value, an enumeration's, a moment no offset places.</summary>
    [Fact]
    public async Task A_condition_the_service_cannot_be_trusted_with_reads_the_whole_set()
    {
        var service = new Service(Jobs);
        RecordsCondition[] unasked =
        [
            Is("name", Comparison.NotEqual, "Coat"), Is("stage", Comparison.Equal, "Todo"), Is("done", Comparison.Less, "2026-03-01T00:00:00"), Is("done", Comparison.NotEmpty),
            new() { Any = [Is("done", Comparison.Empty), Is("stage", Comparison.Equal, "Done")] }, Is("no", Comparison.Less, "99999999999"),
        ];
        var listed = new List<string>();
        foreach (var condition in unasked)
        {
            listed.Add(await ListedAsync(service, condition));
        }

        Assert.Equal(["4,5", "1,2,3,4,5,6,7", "1,2,3,4,5,7", "1,2,3,4,5,7", "6", "1,2,3,4,5,6,7"], listed);
        Assert.DoesNotContain(service.Asked, a => a.Contains("Changed ", StringComparison.Ordinal) || a.Contains("No ", StringComparison.Ordinal) || a.Contains("Stage ", StringComparison.Ordinal) || a.Contains(" le ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.NotImplemented, true)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task A_service_that_does_not_take_the_filter_is_read_whole_and_one_that_refuses_the_account_is_not(HttpStatusCode refusal, bool read)
    {
        var service = new Service(Jobs) { Instead = r => r.RequestUri!.Query.Contains("le", StringComparison.Ordinal) && Uri.UnescapeDataString(r.RequestUri.Query).Contains(" le ", StringComparison.Ordinal) ? new HttpResponseMessage(refusal) : null };

        if (read)
        {
            Assert.Equal("5", await ListedAsync(service, Is("name", Comparison.Equal, "Cut")));
        }
        else
        {
            Assert.Equal(refusal, (await Assert.ThrowsAsync<ODataSourceException>(() => ListedAsync(service, Is("name", Comparison.Equal, "Cut")))).Status);
        }
    }

    [Fact]
    public async Task A_changed_scan_reads_from_the_latest_change_on_that_value_included()
    {
        var service = new Service(new Order(1, "a", "2026-12-01T00:00:00Z"), new Order(2, "b", "2026-12-02T00:00:00.5+09:00"), new Order(3, "c"), new Order(4, "d", "2026-12-02T00:00:00.5+09:00"));
        var changes = Assert.IsType<IChangedRows>(await Opener(service)(Ct), exactMatch: false);

        var latest = await changes.LatestChangeAsync("Orders", "Changed", Ct);

        Assert.Equal("2026-12-02T00:00:00.5+09:00", latest);
        Assert.Contains("$orderby=Changed desc&$top=1", service.Asked[^1], StringComparison.Ordinal);
        Assert.Equal(["2", "4"], (await AllAsync(changes.ScanChangedAsync("Orders", "Id", ["No"], "Changed", latest!, Ct))).Select(r => r.Key));
    }

    [Fact]
    public async Task It_says_what_it_holds_from_its_metadata_alone()
    {
        var service = new Service(new Order(1, "a"));
        var source = Assert.IsAssignableFrom<ISelfDescribingSource>(await Opener(service)(Ct));

        Assert.Equal(["Orders"], await source.ListTablesAsync(Ct));
        var orders = await source.DescribeTableAsync("Orders", Ct);

        Assert.Equal(["Id"], orders.Key);
        Assert.Equal(
            [("Asset", ColumnHolds.Text), ("Changed", ColumnHolds.Date), ("Id", ColumnHolds.Number), ("No", ColumnHolds.Text), ("Picture", ColumnHolds.Other), ("Stage", ColumnHolds.Text)],
            orders.Columns.Select(c => (c.Name, c.Holds)).Order());
        Assert.All(service.Asked, a => Assert.EndsWith("$metadata", a, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_name_the_metadata_does_not_hold_is_an_error_until_the_service_gains_it()
    {
        var clock = new Clock();
        var service = new Service(new Order(1, "a")) { Metadata = Metadata.Replace("Name=\"Changed\"", "Name=\"Other\"", StringComparison.Ordinal) };
        var open = Opener(service, clock);

        var refused = await Assert.ThrowsAsync<ODataSourceException>(async () => await (await open(Ct)).ReadAsync("Orders", "Id", "1", ["Changed"], Ct));
        Assert.Contains("'Changed'", refused.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ODataSourceException>(async () => await (await open(Ct)).ReadAsync("Nothing", "Id", "1", [], Ct));

        service.Metadata = Metadata;
        await Assert.ThrowsAsync<ODataSourceException>(async () => await (await open(Ct)).ReadAsync("Orders", "Id", "1", ["Changed"], Ct));
        clock.Now += ODataSource.ModelKeptFor;
        Assert.Single(await (await open(Ct)).ReadAsync("Orders", "Id", "1", ["Changed"], Ct));
        Assert.Equal(2, service.Asked.Count(a => a.EndsWith("$metadata", StringComparison.Ordinal)));
    }

    /// <summary>A service that cannot answer is a failure, never an empty answer, and its words — which may quote the request — are not repeated.</summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task A_read_the_service_does_not_answer_is_an_error_with_nothing_of_the_value(HttpStatusCode status)
    {
        var service = new Service { Instead = r => r.RequestUri!.AbsolutePath.EndsWith("Orders", StringComparison.Ordinal) ? Json(status, new { error = new { message = "CANARY" } }) : null };
        var session = await Opener(service)(Ct);

        var failed = await Assert.ThrowsAsync<ODataSourceException>(async () => await session.ReadAsync("Orders", "No", "CANARY", [], Ct));

        Assert.Equal(status, failed.Status);
        Assert.DoesNotContain("CANARY", failed.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"rows\":[]}")]
    [InlineData("<html>signed out</html>")]
    [InlineData("{\"value\":[{\"Id\":1}]}")]
    public async Task An_answer_that_is_not_the_rows_asked_for_is_an_error(string body)
    {
        var service = new Service { Instead = r => r.RequestUri!.AbsolutePath.EndsWith("Orders", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) } : null };
        var session = await Opener(service)(Ct);

        await Assert.ThrowsAsync<ODataSourceException>(async () => await session.ReadAsync("Orders", "Id", "1", ["No"], Ct));
    }

    [Fact]
    public async Task A_token_is_shared_by_sessions_and_renewed_before_it_expires_or_once_the_service_stops_taking_it()
    {
        var clock = new Clock();
        var service = new Service(new Order(1, "a"));
        var open = Opener(service, clock);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ => await (await open(Ct)).ReadAsync("Orders", "Id", "1", [], Ct)));
        Assert.Single(service.Tokens);

        clock.Now += TimeSpan.FromMinutes(9.5);
        await (await open(Ct)).ReadAsync("Orders", "Id", "1", [], Ct);
        Assert.Equal(2, service.Tokens.Count);

        service.Instead = r => r.Headers.Authorization?.Parameter == "t2" ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : null;
        Assert.Single(await (await open(Ct)).ReadAsync("Orders", "Id", "1", [], Ct));
        Assert.Equal(3, service.Tokens.Count);

        service.Instead = r => r.Method == HttpMethod.Get ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : null;
        var refused = await Assert.ThrowsAsync<ODataSourceException>(async () => await (await open(Ct)).ReadAsync("Orders", "Id", "1", [], Ct));
        Assert.Equal((HttpStatusCode.Unauthorized, 4), (refused.Status!.Value, service.Tokens.Count));
    }

    /// <summary>Every lookup would be one more failed login, and an account that fails enough of them is locked.</summary>
    [Fact]
    public async Task A_refused_account_is_not_presented_again_for_a_while()
    {
        var clock = new Clock();
        var service = new Service(new Order(1, "a")) { Instead = r => r.Method == HttpMethod.Post ? Json(HttpStatusCode.BadRequest, new { error = "invalid_client" }) : null };
        var open = Opener(service, clock);

        for (var i = 0; i < 3; i++)
        {
            var failed = await Assert.ThrowsAsync<ODataSourceException>(async () => await (await open(Ct)).ReadAsync("Orders", "Id", "1", [], Ct));
            Assert.DoesNotContain("secret", failed.Message, StringComparison.Ordinal);
        }

        Assert.Single(service.Tokens);
        service.Instead = _ => null;
        clock.Now += TimeSpan.FromSeconds(30);
        Assert.Single(await (await open(Ct)).ReadAsync("Orders", "Id", "1", [], Ct));
    }

    /// <summary>An endpoint that keeps a token until it expires hands out the one the service has just refused; asking on would never end.</summary>
    [Fact]
    public async Task An_endpoint_that_gives_the_refused_token_again_ends_the_lookup_and_is_not_asked_again_for_a_while()
    {
        var clock = new Clock();
        var service = new Service(new Order(1, "a"));
        service.Instead = r => r.Method == HttpMethod.Get
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : service.Tokens.Count < 10 ? Json(HttpStatusCode.OK, new { access_token = "same", expires_in = 600 }) : throw new InvalidOperationException("Asked for a token without end.");
        var open = Opener(service, clock);

        for (var i = 0; i < 3; i++)
        {
            await Assert.ThrowsAsync<ODataSourceException>(async () => await (await open(Ct)).ReadAsync("Orders", "Id", "1", [], Ct));
        }

        Assert.Equal((2, 1), (service.Tokens.Count, service.Asked.Count));
        service.Instead = _ => null;
        clock.Now += TimeSpan.FromSeconds(30);
        Assert.Single(await (await open(Ct)).ReadAsync("Orders", "Id", "1", [], Ct));
    }
}
