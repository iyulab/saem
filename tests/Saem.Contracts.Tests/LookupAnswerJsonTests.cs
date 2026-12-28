using System.Text.Json;
using Xunit;

namespace Saem.Contracts.Tests;

/// <summary>
/// The answer on the wire: which of the two cases it is travels with it, and what the shape forbids in
/// memory it forbids on the wire too — a payload that would build an answer with no claim, or a claim
/// with no source, is refused while it is read, not passed on.
/// </summary>
public class LookupAnswerJsonTests
{
    private static readonly EntityKey Order = new("Order", "O-1");

    private static readonly EntityKey Supplier = new("Supplier", "S-7");

    private static readonly SourceRecord Erp = new("erp", "suppliers", "S-7");

    private static JsonElement Value(string json) => JsonElement.Parse(json);

    private static string Write(LookupAnswer answer) => JsonSerializer.Serialize(answer, ContractJson.Default.LookupAnswer);

    private static LookupAnswer? Read(string json) => JsonSerializer.Deserialize(json, ContractJson.Default.LookupAnswer);

    [Fact]
    public void Whose_view_an_answer_is_reads_back_and_is_left_out_when_unknown()
    {
        var refused = new Refused(new Refusal(RefusalReason.NoVisibleResult, 0, null, "erp")) { AnsweredFor = new Viewer("bob", "agent-7") };

        var read = Assert.IsType<Refused>(Read(Write(refused)));

        Assert.Equal(new Viewer("bob", "agent-7"), read.AnsweredFor);
        Assert.Contains("\"answeredFor\":{\"subject\":\"bob\",\"actedBy\":\"agent-7\"}", Write(refused), StringComparison.Ordinal);
        Assert.DoesNotContain("actedBy", Write(refused with { AnsweredFor = new Viewer("bob", null) }), StringComparison.Ordinal);
        Assert.DoesNotContain("answeredFor", Write(refused with { AnsweredFor = null }), StringComparison.Ordinal);
    }

    [Fact]
    public void An_answer_names_its_case_and_reads_back_as_the_same_facts()
    {
        var claim = new Claim(Supplier, "name", Value("\"Acme\""), [Erp], [[new Hop("supplied_by", Order, Supplier)]]);

        var json = Write(new Answered([claim]));

        using var document = JsonDocument.Parse(json);
        Assert.Equal("answered", document.RootElement.GetProperty("kind").GetString());
        var read = Assert.IsType<Answered>(Read(json));
        var back = Assert.Single(read.Claims);
        Assert.Equal(Supplier, back.Entity);
        Assert.Equal("name", back.Field);
        Assert.Equal("Acme", back.Value.GetString());
        Assert.Equal([Erp], back.Sources);
        Assert.Equal([new Hop("supplied_by", Order, Supplier)], back.Paths[0]);
    }

    [Fact]
    public void A_refusal_carries_its_reason_by_name_and_the_statement_that_it_is_not_absence()
    {
        var json = Write(new Refused(new Refusal(RefusalReason.NoVisibleResult, AtHop: 1, Relation: "supplied_by", System: "erp")));

        using var document = JsonDocument.Parse(json);
        var refusal = document.RootElement.GetProperty("refusal");
        Assert.Equal("refused", document.RootElement.GetProperty("kind").GetString());
        Assert.Equal("noVisibleResult", refusal.GetProperty("reason").GetString());
        Assert.Contains("cannot tell", refusal.GetProperty("statement").GetString(), StringComparison.Ordinal);

        var read = Assert.IsType<Refused>(Read(json));
        Assert.Equal(new Refusal(RefusalReason.NoVisibleResult, 1, "supplied_by", "erp"), read.Refusal);
    }

    /// <summary>A hop walked backwards names the partition it was read from; a forward hop carries no such property.</summary>
    [Fact]
    public void A_claim_reads_back_with_every_way_it_was_reached()
    {
        var plant = new Hop("supplies", Supplier, Order) { Partition = "g-plant" };
        var office = new Hop("supplies", Supplier, Order) { Partition = "g-office" };
        var json = Write(new Answered([new Claim(Order, "qty", Value("5"), [Erp], [[plant], [office]])]));

        using var document = JsonDocument.Parse(json);
        Assert.Equal(2, document.RootElement.GetProperty("claims")[0].GetProperty("paths").GetArrayLength());
        Assert.False(document.RootElement.GetProperty("claims")[0].TryGetProperty("path", out _));
        Assert.Equal([[plant], [office]], Assert.IsType<Answered>(Read(json)).Claims[0].Paths);
    }

    [Fact]
    public void A_backward_hop_carries_its_partition_and_a_forward_one_none()
    {
        var back = new Hop("supplies", Supplier, Order) { Partition = "g-plant" };
        var json = Write(new Answered([new Claim(Order, "qty", Value("5"), [Erp], [[new Hop("supplied_by", Order, Supplier), back]])]));

        using var document = JsonDocument.Parse(json);
        var path = document.RootElement.GetProperty("claims")[0].GetProperty("paths")[0];
        Assert.False(path[0].TryGetProperty("partition", out _));
        Assert.Equal("g-plant", path[1].GetProperty("partition").GetString());
        Assert.Equal(back, Assert.IsType<Answered>(Read(json)).Claims[0].Paths[0][1]);
    }

    /// <summary>A hop that crossed an identity says who held the two one, by name; a relation's hop says nothing of it.</summary>
    /// <summary>A hop can cite the row the person read there, with when; a hop that cites none says nothing of it, and the schema names the same record shape a claim's source has.</summary>
    [Fact]
    public void A_hop_cites_the_row_the_person_read_there_when_it_says_so()
    {
        var cited = new Hop("supplied_by", Order, Supplier) { Source = new SourceRecord("erp", "items", "I-200") { ReadAt = new DateTimeOffset(2026, 10, 30, 3, 4, 5, TimeSpan.Zero) } };
        var json = Write(new Answered([new Claim(Supplier, "name", Value("\"Acme\""), [Erp], [[cited]])]));

        Assert.Contains("\"source\":{\"system\":\"erp\",\"table\":\"items\",\"record\":\"I-200\",\"readAt\":\"2026-10-30T03:04:05+00:00\"}", json, StringComparison.Ordinal);
        Assert.Equal(cited, Assert.IsType<Answered>(Read(json)).Claims[0].Paths[0][0]);
        Assert.Contains("\"source\":{", json[json.IndexOf("\"paths\"", StringComparison.Ordinal)..], StringComparison.Ordinal);
        Assert.DoesNotContain("\"paths\":[[{\"relation\":\"supplied_by\",\"from\":{\"type\":\"Order\",\"key\":\"O-1\"},\"to\":{\"type\":\"Supplier\",\"key\":\"S-7\"},\"source\"", Write(new Answered([new Claim(Supplier, "name", Value("\"Acme\""), [Erp], [[new Hop("supplied_by", Order, Supplier)]])])), StringComparison.Ordinal);
        Assert.Equal("#/$defs/sourceRecord", ContractSchema.Answer.GetProperty("$defs").GetProperty("hop").GetProperty("properties").GetProperty("source").GetProperty("$ref").GetString());
    }

    [Fact]
    public void A_hop_across_an_identity_says_who_settled_it_by_name()
    {
        var same = new Hop("same_supplier", Supplier, Supplier with { Key = "S-9" }) { Partition = "g-plant", Identity = IdentityDecision.Confirmed };
        var json = Write(new Answered([new Claim(Supplier, "name", Value("\"Acme\""), [Erp], [[same]])]));

        Assert.Contains("\"identity\":\"confirmed\"", json, StringComparison.Ordinal);
        Assert.Equal(same, Assert.IsType<Answered>(Read(json)).Claims[0].Paths[0][0]);
        Assert.DoesNotContain("identity", Write(new Answered([new Claim(Order, "qty", Value("5"), [Erp], [[new Hop("supplied_by", Order, Supplier)]])])), StringComparison.Ordinal);
        Assert.Equal(
            Enum.GetValues<IdentityDecision>().Select(d => JsonSerializer.Serialize(d, ContractJson.Default.IdentityDecision).Trim('"')),
            ContractSchema.Answer.GetProperty("$defs").GetProperty("hop").GetProperty("properties").GetProperty("identity").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void A_refusal_for_want_of_a_partition_says_so_by_name()
    {
        var json = Write(new Refused(new Refusal(RefusalReason.NoMaterializedPartition, AtHop: 1, Relation: "supplies", System: "mes")));

        using var document = JsonDocument.Parse(json);
        var refusal = document.RootElement.GetProperty("refusal");
        Assert.Equal("noMaterializedPartition", refusal.GetProperty("reason").GetString());
        Assert.Contains("in none that has them", refusal.GetProperty("statement").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_refusal_for_want_of_an_edge_in_the_copies_says_so_by_name_and_does_not_blame_the_source()
    {
        var json = Write(new Refused(new Refusal(RefusalReason.NoMaterializedEdge, AtHop: 1, Relation: "supplies", System: "mes")));

        using var document = JsonDocument.Parse(json);
        var refusal = document.RootElement.GetProperty("refusal");
        Assert.Equal("noMaterializedEdge", refusal.GetProperty("reason").GetString());
        var statement = refusal.GetProperty("statement").GetString()!;
        Assert.Contains("never refreshed", statement, StringComparison.Ordinal);
        Assert.DoesNotContain("The source returned no rows", statement, StringComparison.Ordinal);
        Assert.Equal(
            Enum.GetValues<RefusalReason>().Select(r => JsonSerializer.Serialize(r, ContractJson.Default.RefusalReason).Trim('"')),
            ContractSchema.Answer.GetProperty("$defs").GetProperty("refusal").GetProperty("properties").GetProperty("reason").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
    }

    /// <summary>
    /// A partition's report travels with its statements, and the catalog version with the answer; both
    /// are left out where there is nothing to say, and a refusal carries a blocked partition as an answer does.
    /// </summary>
    [Fact]
    public void Partition_reports_and_the_catalog_version_read_back_and_are_left_out_when_absent()
    {
        var asOf = new DateTimeOffset(2026, 10, 25, 1, 0, 0, TimeSpan.Zero);
        var refused = new Refused(new Refusal(RefusalReason.NoVisibleResult, 1, "supplies", "mes"))
        {
            CatalogVersion = "0123456789abcdef",
            Partitions = [new PartitionRead("g-plant", asOf, Blocked: true, Incomplete: true)],
        };

        var json = Write(refused);
        var read = Assert.IsType<Refused>(Read(json));

        Assert.Equal("0123456789abcdef", read.CatalogVersion);
        Assert.Equal(refused.Partitions, read.Partitions);
        using var document = JsonDocument.Parse(json);
        var statements = document.RootElement.GetProperty("partitions")[0].GetProperty("statements");
        Assert.Equal(2, statements.GetArrayLength());
        Assert.Contains("cannot tell which", statements[0].GetString(), StringComparison.Ordinal);
        var bare = Write(new Refused(refused.Refusal));
        Assert.DoesNotContain("partitions", bare, StringComparison.Ordinal);
        Assert.DoesNotContain("catalogVersion", bare, StringComparison.Ordinal);
    }

    /// <summary>A source read from a copy, and a refusal at one, say up to when the copy is current; nothing is said of a source read itself.</summary>
    [Fact]
    public void What_a_copy_is_current_to_travels_with_a_source_and_a_refusal_and_is_left_out_otherwise()
    {
        var asOf = new DateTimeOffset(2026, 12, 17, 1, 2, 3, TimeSpan.Zero);
        var answered = Write(new Answered([new Claim(Supplier, "name", Value("\"Acme\""), [Erp with { AsOf = asOf }], [[]])]));
        var refused = Write(new Refused(new Refusal(RefusalReason.NoVisibleResult, 0, null, "erp") { AsOf = asOf }));

        Assert.Contains("\"asOf\":\"2026-12-17T01:02:03+00:00\"", answered, StringComparison.Ordinal);
        Assert.Equal(asOf, Assert.IsType<Answered>(Read(answered)).Claims[0].Sources[0].AsOf);
        Assert.Equal(asOf, Assert.IsType<Refused>(Read(refused)).Refusal.AsOf);
        Assert.DoesNotContain("asOf", Write(new Answered([new Claim(Supplier, "name", Value("\"Acme\""), [Erp], [[]])])), StringComparison.Ordinal);
        var defs = ContractSchema.Answer.GetProperty("$defs");
        Assert.All(["sourceRecord", "refusal"], d => Assert.Equal("date-time", defs.GetProperty(d).GetProperty("properties").GetProperty("asOf").GetProperty("format").GetString()));
    }

    /// <summary>F-17 ③: a source and a refusal say how far a projection is behind by name, and nothing when it is current.</summary>
    [Fact]
    public void A_projection_behind_its_documents_travels_by_name_and_is_left_out_when_current()
    {
        var answered = new Answered([new Claim(Supplier, "name", Value("\"Acme\""), [Erp with { Projection = SourceProjection.Stale }], [[]])]);
        var refused = new Refused(new Refusal(RefusalReason.NoVisibleResult, 0, null, "erp") { Projection = SourceProjection.Unverified });

        Assert.Contains("\"projection\":\"stale\"", Write(answered), StringComparison.Ordinal);
        Assert.Equal(SourceProjection.Stale, Assert.IsType<Answered>(Read(Write(answered))).Claims[0].Sources[0].Projection);
        Assert.Equal(SourceProjection.Unverified, Assert.IsType<Refused>(Read(Write(refused))).Refusal.Projection);
        var incomplete = new Answered([new Claim(Supplier, "name", Value("\"Acme\""), [Erp with { Projection = SourceProjection.Incomplete }], [[]])]);
        Assert.Contains("\"projection\":\"incomplete\"", Write(incomplete), StringComparison.Ordinal);
        Assert.Equal(SourceProjection.Incomplete, Assert.IsType<Answered>(Read(Write(incomplete))).Claims[0].Sources[0].Projection);
        Assert.DoesNotContain("projection", Write(new Answered([new Claim(Supplier, "name", Value("\"Acme\""), [Erp], [[]])])), StringComparison.Ordinal);
        Assert.Equal(
            Enum.GetValues<SourceProjection>().Select(p => JsonSerializer.Serialize(p, ContractJson.Default.SourceProjection).Trim('"')),
            ContractSchema.Answer.GetProperty("$defs").GetProperty("sourceProjection").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void A_claims_field_kind_travels_by_name_and_is_left_out_when_undeclared()
    {
        var claim = new Claim(Supplier, "note", Value("\"call before noon\""), [Erp], [[]]) { FieldKind = FieldKind.FreeText };

        Assert.Contains("\"fieldKind\":\"freeText\"", Write(new Answered([claim])), StringComparison.Ordinal);
        Assert.Equal(FieldKind.FreeText, Assert.IsType<Answered>(Read(Write(new Answered([claim])))).Claims[0].FieldKind);
        Assert.DoesNotContain("fieldKind", Write(new Answered([claim with { FieldKind = null }])), StringComparison.Ordinal);
        Assert.Equal(
            Enum.GetValues<FieldKind>().Select(k => JsonSerializer.Serialize(k, ContractJson.Default.FieldKind).Trim('"')),
            ContractSchema.Answer.GetProperty("$defs").GetProperty("claim").GetProperty("properties").GetProperty("fieldKind").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
    }

    /// <summary>What people call a field travels wherever an answer names one, and is left out where the ontology declares none.</summary>
    [Fact]
    public void A_fields_label_travels_beside_its_name()
    {
        var claim = new Claim(Supplier, "note", Value("null"), [Erp], [[]]) { FieldLabel = "비고" };
        var unread = new UnreadField(Supplier, "result", UnreadReason.SkippedAtProjection, [Erp]) { FieldLabel = "결과" };

        var read = Assert.IsType<Answered>(Read(Write(new Answered([claim], [unread]))));

        Assert.Equal(("비고", "결과"), (read.Claims[0].FieldLabel, read.Unread![0].FieldLabel));
        Assert.DoesNotContain("fieldLabel", Write(new Answered([claim with { FieldLabel = null }])), StringComparison.Ordinal);
        var defs = ContractSchema.Answer.GetProperty("$defs");
        Assert.All(["claim", "unreadField", "stoppedWalk"], name => Assert.True(defs.GetProperty(name).GetProperty("properties").TryGetProperty("fieldLabel", out _)));
        Assert.True(defs.GetProperty("candidate").GetProperty("properties").GetProperty("fields").GetProperty("items").GetProperty("properties").TryGetProperty("fieldLabel", out _));
    }

    /// <summary>What a code means and what a number is counted in travel beside the value, which stays the source's — and a unit that was not found travels as null, not by being left out.</summary>
    [Fact]
    public void A_meaning_and_a_unit_travel_beside_the_value()
    {
        var bare = new Claim(Supplier, "amount", Value("3"), [Erp], [[]]);
        var told = bare with { Meaning = "three", Unit = new ValueUnit("EA") { Source = Erp } };

        var read = Assert.IsType<Answered>(Read(Write(new Answered([told])))).Claims[0];
        Assert.Equal((told.Meaning, told.Unit), (read.Meaning, read.Unit));
        Assert.Contains("\"unit\":{\"value\":null}", Write(new Answered([bare with { Unit = new ValueUnit((string?)null) }])), StringComparison.Ordinal);
        Assert.DoesNotContain("meaning", Write(new Answered([bare])), StringComparison.Ordinal);
        Assert.DoesNotContain("unit", Write(new Answered([bare])), StringComparison.Ordinal);
        var defs = ContractSchema.Answer.GetProperty("$defs");
        Assert.Equal("#/$defs/valueUnit", defs.GetProperty("claim").GetProperty("properties").GetProperty("unit").GetProperty("$ref").GetString());
        Assert.Equal(["string", "null"], defs.GetProperty("valueUnit").GetProperty("properties").GetProperty("value").GetProperty("type").EnumerateArray().Select(t => t.GetString()));
    }

    /// <summary>The schema names both cases and holds the same rules as the constructors.</summary>
    [Fact]
    public void The_schema_holds_the_cases_and_the_rules_the_constructors_hold()
    {
        var schema = ContractSchema.Answer;
        var defs = schema.GetProperty("$defs");

        Assert.Equal(["answered", "refused", "candidates"], schema.GetProperty("oneOf").EnumerateArray().Select(c => c.GetProperty("properties").GetProperty("kind").GetProperty("const").GetString()));
        // An answer states a claim, or says of a field why it does not: one of the two, as the constructor holds.
        var answered = schema.GetProperty("oneOf")[0];
        Assert.Equal(1, answered.GetProperty("anyOf")[0].GetProperty("properties").GetProperty("claims").GetProperty("minItems").GetInt32());
        Assert.Equal(["unread"], answered.GetProperty("anyOf")[1].GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal(1, answered.GetProperty("properties").GetProperty("unread").GetProperty("minItems").GetInt32());
        Assert.Equal(1, defs.GetProperty("unreadField").GetProperty("properties").GetProperty("sources").GetProperty("minItems").GetInt32());
        Assert.Equal(
            Enum.GetValues<UnreadReason>().Select(r => JsonSerializer.Serialize(r, ContractJson.Default.UnreadReason).Trim('"')),
            defs.GetProperty("unreadField").GetProperty("properties").GetProperty("reason").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(1, defs.GetProperty("claim").GetProperty("properties").GetProperty("sources").GetProperty("minItems").GetInt32());
        Assert.Equal(2, schema.GetProperty("oneOf")[2].GetProperty("properties").GetProperty("entities").GetProperty("minItems").GetInt32());
        Assert.Equal(
            Enum.GetValues<RefusalReason>().Select(r => JsonSerializer.Serialize(r, ContractJson.Default.RefusalReason).Trim('"')),
            defs.GetProperty("refusal").GetProperty("properties").GetProperty("reason").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
    }

    /// <summary>A field read and not stated travels beside the claims — or without any — by its reason's name, and is left out when every field is stated.</summary>
    [Fact]
    public void A_field_not_stated_travels_with_its_reason_by_name_and_reads_back()
    {
        var unread = new UnreadField(Supplier, "rating", UnreadReason.SkippedAtProjection, [Erp]);
        var claim = new Claim(Supplier, "name", Value("\"Acme\""), [Erp], [[]]);

        var json = Write(new Answered([], [unread]));
        var read = Assert.IsType<Answered>(Read(json));
        var beside = Assert.IsType<Answered>(Read(Write(new Answered([claim], [unread]))));

        Assert.Equal("""{"kind":"answered","claims":[],"unread":[{"entity":{"type":"Supplier","key":"S-7"},"field":"rating","reason":"skippedAtProjection","sources":[{"system":"erp","table":"suppliers","record":"S-7"}]}]}""", json);
        Assert.Empty(read.Claims);
        var back = Assert.Single(read.Unread!);
        Assert.Equal((Supplier, "rating", UnreadReason.SkippedAtProjection), (back.Entity, back.Field, back.Reason));
        Assert.Equal([Erp], back.Sources);
        Assert.Single(beside.Claims);
        Assert.Single(beside.Unread!);
        Assert.DoesNotContain("unread", Write(new Answered([claim])), StringComparison.Ordinal);
    }

    [Fact]
    public void Candidates_name_their_case_and_read_back()
    {
        var json = Write(new Candidates([new Candidate(Supplier, Erp), new Candidate(new EntityKey("Supplier", "S-8"), Erp with { Record = "S-8" })]));

        using var document = JsonDocument.Parse(json);
        Assert.Equal("candidates", document.RootElement.GetProperty("kind").GetString());
        Assert.Equal(["S-7", "S-8"], Assert.IsType<Candidates>(Read(json)).Entities.Select(c => c.Entity.Key));
        Assert.ThrowsAny<ArgumentException>(() => Read("""{"kind":"candidates","entities":[{"entity":{"type":"Supplier","key":"S-7"},"source":{"system":"erp","table":"suppliers","record":"S-7"}}]}"""));
    }

    /// <summary>A call starts by a key or by a field's value; on the wire one of the two, and a payload with both is refused while it is read.</summary>
    [Fact]
    public void A_call_reads_back_with_either_start_and_refuses_both()
    {
        var called = new LookupCall(new LookupStart("Supplier", called: "acme"), [], ["name"]);
        Assert.Equal(called.Start, JsonSerializer.Deserialize(JsonSerializer.Serialize(called, ContractJson.Default.LookupCall), ContractJson.Default.LookupCall)!.Start);
        var byValue = new LookupCall(new LookupStart("Supplier", where: new FieldMatch("name", "Acme")), [], ["name"]);

        var json = JsonSerializer.Serialize(byValue, ContractJson.Default.LookupCall);
        var read = JsonSerializer.Deserialize(json, ContractJson.Default.LookupCall)!;

        Assert.Equal(new FieldMatch("name", "Acme"), read.Start.Where);
        Assert.Null(read.Start.Key);
        Assert.DoesNotContain("\"key\"", json, StringComparison.Ordinal);
        Assert.Equal("S-7", JsonSerializer.Deserialize("""{"start":{"type":"Supplier","key":"S-7"},"path":[],"read":["name"]}""", ContractJson.Default.LookupCall)!.Start.Key);
        Assert.ThrowsAny<ArgumentException>(() => JsonSerializer.Deserialize(
            """{"start":{"type":"Supplier","key":"S-7","where":{"field":"name","value":"Acme"}},"path":[],"read":["name"]}""", ContractJson.Default.LookupCall));
    }

    [Fact]
    public void An_empty_field_travels_as_null_and_stays_a_claim()
    {
        var json = Write(new Answered([new Claim(Supplier, "fax", Value("null"), [Erp], [[]])]));

        var read = Assert.IsType<Answered>(Read(json));
        Assert.Equal(JsonValueKind.Null, Assert.Single(read.Claims).Value.ValueKind);
    }

    [Fact]
    public void The_case_may_come_after_the_rest_of_the_answer()
    {
        // A consumer that is not .NET writes members in whatever order it likes.
        const string json = """{"refusal":{"reason":"noVisibleResult","atHop":0,"relation":null,"system":"erp"},"kind":"refused"}""";

        Assert.IsType<Refused>(Read(json));
    }

    [Theory]
    [InlineData("""{"kind":"answered","claims":[]}""", "claims")]
    [InlineData("""{"kind":"answered","claims":[],"unread":[]}""", "claims")]
    [InlineData("""{"kind":"answered","claims":[],"unread":[{"entity":{"type":"Supplier","key":"S-7"},"field":"name","reason":"skippedAtProjection","sources":[]}]}""", "sources")]
    [InlineData("""{"kind":"answered","claims":[{"entity":{"type":"Supplier","key":"S-7"},"field":"name","value":"Acme","sources":[],"paths":[[]]}]}""", "sources")]
    public void A_payload_the_shape_forbids_is_refused_while_it_is_read(string json, string rule)
    {
        // The same constructor rule that refuses the value in memory — not a parser that happened to fail.
        var thrown = Assert.ThrowsAny<ArgumentException>(() => Read(json));

        Assert.Equal(rule, thrown.ParamName);
    }

    [Theory]
    [InlineData("""{"kind":"maybe","claims":[]}""")]
    [InlineData("""{"claims":[]}""")]
    public void A_payload_that_is_neither_case_is_refused(string json)
    {
        var thrown = Record.Exception(() => Read(json));

        Assert.True(thrown is JsonException or NotSupportedException, $"refused as {thrown?.GetType().Name ?? "nothing"}");
    }
}
