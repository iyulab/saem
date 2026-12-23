using Saem.Contracts;
using Saem.Ontology;
using Xunit;
using static Saem.Materialization.Tests.EdgeMaterializerTests;

namespace Saem.Materialization.Tests;

/// <summary>
/// An identity by a linkage rule is fitted once to what the group reads and scored with the kept fit —
/// a rule-settled identity's things are what its match pairs join, a person-settled one's are candidate pairs only, and
/// two rows of one type are never paired when the identity joins two types.
/// </summary>
public sealed class IdentityLinkerTests
{
    private const string Base = "https://example.org/ontology/";

    private static readonly EntityIris Iris = new(new Uri(Base));

    private static readonly DateTimeOffset Now = new(2026, 10, 25, 0, 0, 0, TimeSpan.Zero);

    internal static readonly EntityTypeDeclaration Supplier = new(
        "Supplier", "mes", "suppliers", "sup_id", new Dictionary<string, string> { ["name"] = "sup_name", ["bizNo"] = "biz_no" });

    internal static readonly EntityTypeDeclaration Vendor = new(
        "Vendor", "erp", "vendors", "vendor_id", new Dictionary<string, string> { ["name"] = "vendor_name", ["regNo"] = "reg_no" });

    internal static readonly LinkageDeclaration Names = new(
        "supplier-names",
        [new LinkageComparison("name", "name", LinkageMethod.JaroWinkler, [0.92]), new LinkageComparison("bizNo", "regNo")]);

    internal static IdentityDeclaration Same(IdentityDecision decision) => new("same_supplier", "Supplier", "Vendor", decision) { Linkage = "supplier-names" };

    private static Ontology.Ontology With(IdentityDecision decision, LinkageDeclaration? rule = null) =>
        Ontology.Ontology.Create([Supplier, Vendor, rule ?? Names, Same(decision)]);

    private static string S(int n) => Base + "Supplier/S-" + n;

    private static string V(int n) => Base + "Vendor/V-" + n;

    private static readonly string[] Companies =
    [
        "Hanbit Precision", "Daesung Metal", "Woori Hydraulics", "Seoul Bearing", "Mirae Plastics", "Kumho Castings",
        "Samil Valve", "Jinyang Coating", "Hyundai Springs", "Taeyang Gears", "Dongbang Seals", "Pohang Forging",
    ];

    // Ten suppliers each kept once more as a vendor — the same registration number, the name now and then misspelt —
    // and two of each side the other never had. One vendor shares a supplier's name but not its number.
    internal static Sessions Sources() => new(new()
    {
        ["mes/suppliers"] =
        [
            .. Enumerable.Range(0, 12).Select(n => Row($"S-{n}", ("sup_name", Companies[n]), ("biz_no", $"1{n:00}-81-{n:00000}"))),
        ],
        ["erp/vendors"] =
        [
            .. Enumerable.Range(0, 10).Select(n => Row(
                $"V-{n}",
                ("vendor_name", n % 3 == 0 ? Companies[n].Replace('a', 'e') : Companies[n]),
                ("reg_no", $"1{n:00}-81-{n:00000}"))),
            Row("V-10", ("vendor_name", "Hanbit Precision"), ("reg_no", "999-81-99999")),
            Row("V-11", ("vendor_name", "Gwangju Tooling"), ("reg_no", "998-81-99998")),
        ],
    });

    private static async Task<LinkageFit> FitAsync(Ontology.Ontology ontology) =>
        await new IdentityLinker(ontology, Iris).FitAsync(Sources(), "same_supplier", Now, TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_rule_settled_identity_is_the_things_its_match_pairs_join_each_of_both_types()
    {
        var ontology = With(IdentityDecision.Automatic);
        var fit = await FitAsync(ontology);
        var skipped = new List<LinkageSkip>();
        var scored = new List<ScoredPairs>();

        var clusters = await new IdentityLinker(ontology, Iris)
            .ScoreAsync(Sources(), new Dictionary<string, LinkageFit> { ["same_supplier"] = fit }, skipped.Add, null, scored.Add, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Empty(skipped);
        // The pairs it leaves apart without being able to say are told, as many as a person would be given to judge.
        var given = await new IdentityLinker(With(IdentityDecision.Confirmed), Iris)
            .ScoreAsync(Sources(), new Dictionary<string, LinkageFit> { ["same_supplier"] = fit }, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal([new ScoredPairs("same_supplier", 144, given.Count(c => c.Grounds![0].Score < 4))], scored);
        Assert.True(scored[0].Undecided >= 1);
        Assert.Equal(24, fit.Records);
        // S-6 and S-9's vendors are spelt past the name's threshold: the number alone leaves them undecided, so a rule
        // that settles alone joins neither.
        Assert.Equal(
            [.. Enumerable.Range(0, 9).Where(n => n != 6).Select(n => new IdentityCluster("same_supplier", [S(n), V(n)]))],
            clusters);

        // Each thing stands on the pair the rule scored, named by the rule; a vendor that only shares a name is not one.
        var ground = Assert.Single(clusters[0].Grounds!);
        Assert.Equal("supplier-names", ground.Rule);
        Assert.True(ground.Score >= 4, $"a match scores at or above the match threshold, not {ground.Score}");
        Assert.DoesNotContain(clusters, c => c.Members.Contains(V(10)) || c.Members.Contains(V(11)));
    }

    [Fact]
    public async Task A_person_settled_identity_gives_each_scored_pair_as_a_candidate_and_no_thing()
    {
        var ontology = With(IdentityDecision.Confirmed);
        var fit = await FitAsync(ontology);

        var candidates = await new IdentityLinker(ontology, Iris)
            .ScoreAsync(Sources(), new Dictionary<string, LinkageFit> { ["same_supplier"] = fit }, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.All(candidates, c => Assert.Equal(2, c.Members.Count));
        Assert.All(candidates, c => Assert.Single(c.Grounds!));
        // The undecided pairs a rule-settled identity drops are a person's to judge here.
        Assert.Superset(
            Enumerable.Range(0, 10).Select(n => $"{S(n)} {V(n)}").ToHashSet(),
            candidates.Select(c => $"{c.Members[0]} {c.Members[1]}").ToHashSet());

        // The rule's candidates make nothing one thing until a person says so.
        Assert.Empty(IdentityJudgments.Apply(ontology.Identities["same_supplier"], candidates, []));
    }

    [Fact]
    public async Task Two_rows_of_one_type_are_never_scored_against_each_other_when_the_identity_joins_two()
    {
        var ontology = With(IdentityDecision.Confirmed, Names with { NonMatchThreshold = -1000, MatchThreshold = 1000 });
        var fit = await FitAsync(ontology);

        var pairs = await new IdentityLinker(ontology, Iris)
            .ScoreAsync(Sources(), new Dictionary<string, LinkageFit> { ["same_supplier"] = fit }, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        // Every pair is undecided under these thresholds, so every compared pair is a candidate: 12 × 12, none within a type.
        Assert.Equal(144, pairs.Count);
        Assert.All(pairs, p => Assert.NotEqual(p.Members[0].Contains("/Supplier/", StringComparison.Ordinal), p.Members[1].Contains("/Supplier/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_pass_leaves_out_an_identity_with_no_fit_or_a_fit_of_another_rule()
    {
        var ontology = With(IdentityDecision.Automatic);
        var fit = await FitAsync(ontology);
        var changed = With(IdentityDecision.Automatic, Names with { Compare = [new LinkageComparison("name", "name", LinkageMethod.JaroWinkler, [0.95])] });
        var skipped = new List<LinkageSkip>();
        var sources = Sources();

        Assert.Empty(await new IdentityLinker(ontology, Iris).ScoreAsync(sources, new Dictionary<string, LinkageFit>(), skipped.Add, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await new IdentityLinker(changed, Iris).ScoreAsync(sources, new Dictionary<string, LinkageFit> { ["same_supplier"] = fit }, skipped.Add, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));

        Assert.Equal(
            [
                new LinkageSkip("same_supplier", "no fit is kept for it — run the fit first"),
                new LinkageSkip("same_supplier", "its fit was made for a rule declared otherwise — fit it again"),
            ],
            skipped);
        Assert.Empty(sources.Scans);

        // Who settles the identity is not part of what a fit stands for.
        Assert.Equal(fit.Rule, IdentityLinker.RuleOf(Same(IdentityDecision.Confirmed), Names));
    }

    [Fact]
    public async Task Fitting_reads_the_compared_columns_only_and_refuses_an_identity_by_fields()
    {
        var sources = Sources();
        await new IdentityLinker(With(IdentityDecision.Automatic), Iris).FitAsync(sources, "same_supplier", Now, TestContext.Current.CancellationToken);

        Assert.Equal(["mes suppliers sup_id [sup_name,biz_no]", "erp vendors vendor_id [vendor_name,reg_no]"], sources.Scans);

        var byFields = Ontology.Ontology.Create(
            [Supplier, Vendor, new IdentityDeclaration("same", "Supplier", "Vendor", IdentityDecision.Automatic) { Match = [new FieldPair("bizNo", "regNo")] }]);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            new IdentityLinker(byFields, Iris).FitAsync(sources, "same", Now, TestContext.Current.CancellationToken));
    }

    private static readonly IReadOnlyList<FieldPair> ByNumber = [new("bizNo", "regNo")];

    private static readonly IReadOnlyList<FieldPair> ByName = [new("name", "name")];

    private static Task<List<IdentityCluster>> ScoreAsync(Ontology.Ontology ontology, Sessions sources, LinkageFit fit, Action<ScoredPairs>? scored = null) =>
        new IdentityLinker(ontology, Iris)
            .ScoreAsync(sources, new Dictionary<string, LinkageFit> { ["same_supplier"] = fit }, null, null, scored, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken).AsTask();

    private static Ontology.Ontology WithCity(params IReadOnlyList<FieldPair>[] blocks) => Ontology.Ontology.Create(
        [
            Supplier with { Fields = new Dictionary<string, string>(Supplier.Fields) { ["city"] = "sup_city" } },
            Vendor with { Fields = new Dictionary<string, string>(Vendor.Fields) { ["town"] = "town" } },
            Names with { Compare = [.. Names.Compare, new LinkageComparison("city", "town")], Blocks = blocks.Length == 0 ? null : blocks },
            Same(IdentityDecision.Automatic),
        ]);

    // Four hundred companies kept in both systems, some misspelt and some with a number typed wrong, and as many again on each side alone.
    private static Sessions Many()
    {
        static string Name(int n) => $"{Companies[n % 12]} {(char)('A' + n / 12 % 26)}{(char)('A' + n / 312)}{n * 7919 % 1000:000}";
        return new(new()
        {
            ["mes/suppliers"] = [.. Enumerable.Range(0, 800).Select(n => Row($"S-{n}", ("sup_name", Name(n)), ("biz_no", $"{n:0000}-1"), ("sup_city", $"City {n % 11}")))],
            ["erp/vendors"] =
            [
                .. Enumerable.Range(0, 400).Select(n => Row($"V-{n}",
                    ("vendor_name", n % 5 == 0 ? Name(n) + " Co" : Name(n)),
                    ("reg_no", n % 9 == 1 ? $"{n:0000}-7" : $"{n:0000}-1"),
                    ("town", n % 7 == 3 ? "elsewhere" : $"City {n % 11}"))),
                .. Enumerable.Range(800, 400).Select(n => Row($"V-{n}", ("vendor_name", Name(n)), ("reg_no", $"{n:0000}-1"), ("town", $"City {n % 11}"))),
            ],
        });
    }

    [Fact]
    public async Task Blocks_score_only_the_pairs_they_reach_and_join_no_two_things()
    {
        var every = WithCity();
        var blocked = WithCity(ByNumber, ByName);
        var everyFit = await new IdentityLinker(every, Iris).FitAsync(Many(), "same_supplier", Now, TestContext.Current.CancellationToken);
        var blockedFit = await new IdentityLinker(blocked, Iris).FitAsync(Many(), "same_supplier", Now, TestContext.Current.CancellationToken);
        var scored = new List<ScoredPairs>();

        Assert.Equal(800 * 800, everyFit.Pairs);
        Assert.Equal(400 - 45 + 320, blockedFit.Pairs);
        Assert.Empty(blockedFit.Assumed!);
        Assert.NotEqual(everyFit.Rule, blockedFit.Rule);
        var found = await ScoreAsync(blocked, Many(), blockedFit, scored.Add);
        Assert.Equal(400 - 9, Assert.Single(scored).Scored);

        // Each rate comes from the block that leaves the field free: about one number in nine was typed wrong, one name in five added to.
        Assert.InRange(blockedFit.Parameters.MLevelProbabilities["bizNo=regNo"][^1], 0.8, 0.95);
        Assert.True(blockedFit.Parameters.ULevelProbabilities["bizNo=regNo"][^1] < 0.01, "two companies' numbers do not agree by chance, however the pairs scored were chosen");

        // Every company whose number agrees is found and nothing else is joined. One whose number was typed wrong is reached by its
        // name but left undecided: so many names here start alike that a name and a city are not enough.
        Assert.Equal(
            Enumerable.Range(0, 400).Where(n => n % 9 != 1).Select(n => $"{S(n)} {V(n)}").Order(StringComparer.Ordinal),
            found.Select(c => string.Join(' ', c.Members)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_field_the_blocks_cannot_show_is_taken_and_told_not_fitted()
    {
        var ontology = With(IdentityDecision.Automatic, Names with { Blocks = [ByNumber] });
        var fit = await FitAsync(ontology);

        Assert.Equal(10, fit.Pairs);
        // The name is left free alone: one field cannot tell one thing misspelt from two things.
        Assert.Equal(["bizNo=regNo", "name=name"], fit.Assumed!);
        Assert.Equal(IdentityLinker.AssumedAgreement, fit.Parameters.MLevelProbabilities["bizNo=regNo"][^1], 9);

        // The vendor that shares only a supplier's name is no longer a pair at all.
        Assert.DoesNotContain(await ScoreAsync(ontology, Sources(), fit), c => c.Members.Contains(V(10)));
    }

    [Fact]
    public async Task Too_many_pairs_are_refused_before_the_first_is_compared()
    {
        var every = With(IdentityDecision.Automatic);
        var fit = await FitAsync(every);
        var small = new IdentityLinker(every, Iris) { MaxPairs = 143 };
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => small.FitAsync(Sources(), "same_supplier", Now, TestContext.Current.CancellationToken));
        Assert.Contains("144", refused.Message, StringComparison.Ordinal);

        var skipped = new List<LinkageSkip>();
        Assert.Empty(await small.ScoreAsync(Sources(), new Dictionary<string, LinkageFit> { ["same_supplier"] = fit }, skipped.Add, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));
        Assert.Contains("declare blocks on 'supplier-names'", Assert.Single(skipped).Reason, StringComparison.Ordinal);

        // The same limit holds a rule with blocks to what they reach.
        var blocked = With(IdentityDecision.Automatic, Names with { Blocks = [ByNumber] });
        await new IdentityLinker(blocked, Iris) { MaxPairs = 10 }.FitAsync(Sources(), "same_supplier", Now, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new IdentityLinker(blocked, Iris) { MaxPairs = 9 }.FitAsync(Sources(), "same_supplier", Now, TestContext.Current.CancellationToken));
    }
}
