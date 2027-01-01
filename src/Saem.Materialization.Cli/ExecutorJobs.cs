using System.Text;
using System.Text.Json;
using Saem.Ontology;
using Saem.Query;

namespace Saem.Materialization.Cli;

/// <summary>What one job works on: the declarations in force, how the group's account reads each source, and the group's store.</summary>
internal sealed class GroupContext(Ontology.Ontology ontology, IReadOnlyDictionary<string, SourceOpener> openers, HttpClient store, GroupSources? sources = null) : IDisposable
{
    public Ontology.Ontology Ontology { get; } = ontology;

    /// <summary>What a pass makes edges of (<see cref="GroupSources.Materialized"/>).</summary>
    public Ontology.Ontology Materialized { get; } = sources?.Materialized(ontology) ?? ontology;

    public IReadOnlySet<string>? OnlyAsPerson { get; } = sources?.OnlyAsPerson;

    public IReadOnlyDictionary<string, SourceOpener> Openers { get; } = openers;

    public HttpClient Store { get; } = store;

    public void Dispose()
    {
        Store.Dispose();
        sources?.Dispose();
    }
}

/// <summary>Opens what a job works on, afresh: a catalog or sources file replaced since the last job is taken up by this one.</summary>
internal delegate Task<GroupContext> OpenGroup(CancellationToken cancellationToken);

/// <summary>
/// The jobs an executor does: the commands of a one-shot run, each reading the group's catalog and sources afresh when it
/// starts, so a catalog or sources file replaced is taken up by the next job without restarting the executor.
/// The secrets are not: a source's password and the store's token are read from the environment, which a running
/// process cannot see change, so rotating one takes a restart of the executor.
/// </summary>
internal static class ExecutorJobs
{
    /// <summary>The kinds a request may name, for the group <paramref name="run"/> is told — its catalog and sources read from the files it names.</summary>
    public static IReadOnlyDictionary<string, JobWork> ForFiles(MaterializeOptions run, Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(environment);

        return For(run, Files(run, environment));
    }

    /// <summary>Opens what the files <paramref name="run"/> names say, read afresh each time.</summary>
    public static OpenGroup Files(MaterializeOptions run, Func<string, string?> environment) => async cancellationToken =>
    {
        var ontology = await new FileOntologyCatalog(run.CatalogPath).GetAsync(cancellationToken).ConfigureAwait(false);
        var sources = GroupSources.Load(await File.ReadAllTextAsync(run.SourcesPath, cancellationToken).ConfigureAwait(false), environment, run.Group);
        return new GroupContext(ontology, sources.Openers, StoreClient(run), sources);
    };

    /// <summary>The kinds a request may name, working on what <paramref name="open"/> gives each job.</summary>
    public static IReadOnlyDictionary<string, JobWork> For(MaterializeOptions run, OpenGroup open)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(open);

        var iris = new EntityIris(run.BaseIri);

        async Task<JobOutcome> PassAsync(bool changedOnly, TextWriter output, CancellationToken cancellationToken)
        {
            using var group = await open(cancellationToken).ConfigureAwait(false);
            var write = await MaterializeRun.RunAsync(
                group.Materialized, group.Openers, run.Group, iris,
                new FormbaseEdgeStore(run.Group, group.Store, run.StoreNamespace), new FormbaseIdentityStore(run.Group, group.Store, run.StoreNamespace), output, cancellationToken, changedOnly).ConfigureAwait(false);
            return new JobOutcome(true, ExitCode: JobOutcome.ExitCodeOf(write.Contradictory));
        }

        return new Dictionary<string, JobWork>(StringComparer.Ordinal)
        {
            // What a pass would give now against what the store holds, writing nothing.
            ["verify"] = async (_, output, cancellationToken) =>
            {
                using var group = await open(cancellationToken).ConfigureAwait(false);
                var verified = await MaterializeRun.VerifyAsync(
                    group.Materialized, group.Openers, run.Group, iris,
                    new FormbaseEdgeStore(run.Group, group.Store, run.StoreNamespace), new FormbaseIdentityStore(run.Group, group.Store, run.StoreNamespace), output, cancellationToken).ConfigureAwait(false);
                return new JobOutcome(verified.Agrees, ExitCode: JobOutcome.ExitCodeOf(verified.Contradictory));
            },

            // A pass: the group's edges, then what its identities find, made to be what the sources give now.
            ["pass"] = (_, output, cancellationToken) => PassAsync(changedOnly: false, output, cancellationToken),

            // The same, reading only the rows changed since the last pass (saem-materialize --help, --changed).
            ["changed-pass"] = (_, output, cancellationToken) => PassAsync(changedOnly: true, output, cancellationToken),

            // An identity's linkage rule fitted to the group's records, the fit kept in the store.
            ["fit"] = async (call, output, cancellationToken) =>
            {
                var identity = Required(call.Arguments.Identity, "identity");
                using var group = await open(cancellationToken).ConfigureAwait(false);
                var kept = await FitRun.RunAsync(
                    group.Ontology, identity, group.Openers, run.Group, iris,
                    new FormbaseIdentityStore(run.Group, group.Store, run.StoreNamespace), DateTimeOffset.UtcNow, output, cancellationToken).ConfigureAwait(false);
                return new JobOutcome(kept);
            },

            // A person's judgment of a pair an identity is about, filed in the store; the requester is the person.
            ["judge"] = async (call, output, cancellationToken) =>
            {
                var arguments = call.Arguments;
                var judgment = new JudgeOptions(
                    run.CatalogPath, run.Group, run.BaseIri, run.Store, run.StoreNamespace, run.StoreToken,
                    Required(arguments.Identity, "identity"), Required(arguments.First, "first"), Required(arguments.Second, "second"),
                    arguments.Same ?? throw new MaterializeUsageException("same is required for a judgment: true when the pair is one thing, false when it is two."),
                    call.RequestedBy);
                using var group = await open(cancellationToken).ConfigureAwait(false);
                await JudgeRun.RunAsync(group.Ontology, judgment, new FormbaseIdentityStore(run.Group, group.Store, run.StoreNamespace), DateTimeOffset.UtcNow, output, cancellationToken).ConfigureAwait(false);
                return new JobOutcome(true);
            },

            // What a person said of a pair, kept beside it for whoever judges it: it settles nothing. The requester is the person.
            ["answer"] = async (call, output, cancellationToken) =>
            {
                var arguments = call.Arguments;
                var answer = new PersonAnswer(
                    Required(arguments.Identity, "identity"), Required(arguments.First, "first"), Required(arguments.Second, "second"),
                    arguments.Answer switch
                    {
                        "same" => PairAnswer.Same,
                        "different" => PairAnswer.Different,
                        "cannotTell" => PairAnswer.CannotTell,
                        _ => throw new MaterializeUsageException("answer is one of: same, different, cannotTell."),
                    },
                    call.RequestedBy, DateTimeOffset.UtcNow);
                using var group = await open(cancellationToken).ConfigureAwait(false);
                IdentityJudgments.Check(group.Ontology, iris, answer);
                await new FormbaseIdentityStore(run.Group, group.Store, run.StoreNamespace).AnswerAsync(group.Ontology, answer, cancellationToken).ConfigureAwait(false);
                await output.WriteLineAsync($"{answer.Identity}: an answer is kept for {answer.First} and {answer.Second}; the pair still awaits a judgment.".AsMemory(), cancellationToken).ConfigureAwait(false);
                return new JobOutcome(true);
            },

            // The pairs people have yet to judge, read from the store: IRIs, scores and what people said in counts, no value any record holds.
            ["candidates"] = async (_, output, cancellationToken) =>
            {
                using var group = await open(cancellationToken).ConfigureAwait(false);
                var pairs = await new FormbaseIdentityStore(run.Group, group.Store, run.StoreNamespace).CandidatesAsync(group.Ontology, cancellationToken).ConfigureAwait(false);
                await output.WriteLineAsync($"group {run.Group}: {pairs.Count} pair(s) await a person's judgment.", cancellationToken).ConfigureAwait(false);
                return new JobOutcome(true, JsonSerializer.Serialize(new { candidates = pairs.Select(pair => Candidate(group.Ontology, iris, pair)) }, CandidateJson));
            },

            // What the store holds, in counts and times: when the last pass began reading, each relation's edges and watermark, each identity's things.
            ["status"] = async (_, output, cancellationToken) =>
            {
                using var group = await open(cancellationToken).ConfigureAwait(false);
                var status = await GroupStatus.ReadAsync(group.Ontology, new FormbaseEdgeStore(run.Group, group.Store, run.StoreNamespace), new FormbaseIdentityStore(run.Group, group.Store, run.StoreNamespace), cancellationToken).ConfigureAwait(false);
                await output.WriteLineAsync($"group {run.Group}: {status.Relations.Sum(r => r.Edges)} edge(s) over {status.Relations.Count} relation(s), {status.Identities.Sum(i => i.Things)} thing(s) over {status.Identities.Count} identity(ies).", cancellationToken).ConfigureAwait(false);
                return new JobOutcome(true, JsonSerializer.Serialize(new { status }, CandidateJson));
            },

            // The declarations against the sources, read as the group's account; the findings come back as the report too.
            ["check"] = async (_, output, cancellationToken) =>
            {
                using var group = await open(cancellationToken).ConfigureAwait(false);
                using var report = new MemoryStream();
                var holds = await CheckRun.RunAsync(group.Ontology, group.Openers, output, cancellationToken, report: report, onlyAsPerson: group.OnlyAsPerson).ConfigureAwait(false);
                return new JobOutcome(holds, Encoding.UTF8.GetString(report.ToArray()));
            },
        };
    }

    /// <summary>A pair as the report gives it: the IRIs, and each entity by its type and key too, so a reader need not take an IRI apart.</summary>
    private static object Candidate(Ontology.Ontology ontology, EntityIris iris, PairCandidate pair)
    {
        var identity = ontology.Identities[pair.Identity];
        object? Entity(string iri) => new[] { identity.First, identity.Second }.Distinct(StringComparer.Ordinal)
            .Select(type => iris.KeyOf(ontology.EntityTypes[type], iri) is { } key ? new { type, key } : null)
            .FirstOrDefault(found => found is not null);
        return new { pair.Identity, pair.First, pair.Second, pair.Rule, pair.Score, pair.Undecided, pair.Answers, FirstEntity = Entity(pair.First), SecondEntity = Entity(pair.Second) };
    }

    private static readonly JsonSerializerOptions CandidateJson = new(JsonSerializerDefaults.Web);

    private static string Required(string? value, string name) =>
        value is { Length: > 0 } ? value : throw new MaterializeUsageException($"{name} is required for this kind of job.");

    private static HttpClient StoreClient(MaterializeOptions run) => GroupStore.Client(run.Store, run.StoreToken);
}
