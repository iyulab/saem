using System.Text.Json;
using Saem.Connectors.CollectedCopy;
using Saem.Connectors.MorphDb;
using Saem.Connectors.MySql;
using Saem.Connectors.OData;
using Saem.Connectors.Postgres;
using Saem.Connectors.Sqlite;
using Saem.Query;

namespace Saem.Materialization.Cli;

/// <summary>
/// How one group's account reads each source system, from the sources file and the environment: where the
/// system is and the account's login name come from the file, the account's secret from
/// <c>SAEM_SOURCE_SECRET_&lt;SYSTEM&gt;</c>. A system whose secret is not set is refused before anything is read. A SQLite
/// system has no login and no secret; it names the one group it is declared visible to (<c>visibleTo</c>), and a pass for any
/// other group is refused before anything is read — its edges would otherwise land in a group that may not see them. A system
/// with logins may name such a group too, when its account is shared by more than one group (a declared source): a pass for
/// another group is refused the same way, before its secret is read. A collected copy and an OData service must name one:
/// the first is read with an application's key and the second with one account, and neither tells people apart. A system the server reads
/// only as the person asking says so (<c>"readAs": "person"</c>) and nothing else: no pass reads it.
/// </summary>
internal sealed class GroupSources : IDisposable
{
    private readonly List<HttpClient> _clients = [];

    private GroupSources()
    {
    }

    /// <summary>An opener per system, each logging in as the group's account.</summary>
    public Dictionary<string, SourceOpener> Openers { get; } = new(StringComparer.Ordinal);

    /// <summary>The systems the file says are read only as the person asking (<c>"readAs": "person"</c>): the group has no account there.</summary>
    public HashSet<string> OnlyAsPerson { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// What a pass makes edges of: <paramref name="ontology"/> without the relations that leave a type read only as the person asking.
    /// A lookup asks such a system itself, as that person.
    /// </summary>
    public Ontology.Ontology Materialized(Ontology.Ontology ontology) =>
        OnlyAsPerson.Count == 0 ? ontology : Ontology.Ontology.Create(
        [
            .. ontology.EntityTypes.Values,
            .. ontology.Relations.Values.Where(r => !OnlyAsPerson.Contains(ontology.EntityTypes[r.From].System)),
            .. ontology.Identities.Values, .. ontology.Linkages.Values, .. ontology.Groupings.Values,
        ]);

    /// <param name="json">The sources file.</param>
    /// <param name="environment">Where secrets are read from.</param>
    /// <param name="group">The group the pass is for; null for a check, which writes nothing to any group.</param>
    /// <exception cref="MaterializeUsageException">The file is not a sources file, a system's secret is not set, or a system is declared visible to another group.</exception>
    public static GroupSources Load(string json, Func<string, string?> environment, string? group)
    {
        var sources = new GroupSources();
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new MaterializeUsageException("The sources file is a JSON object of systems.");
            }

            // Names that differ only by what a variable name cannot hold (case, punctuation) give one variable; each would then
            // log in with a secret meant for the other, so they are told apart here, before any secret is read.
            var variables = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var system in document.RootElement.EnumerateObject())
            {
                if (system.Value.ValueKind == JsonValueKind.Object && system.Value.TryGetProperty("sqlite", out _))
                {
                    sources.Openers.Add(system.Name, Sqlite(system.Name, system.Value, group));
                    continue;
                }

                if (system.Value.ValueKind == JsonValueKind.Object && system.Value.TryGetProperty("readAs", out var readAs))
                {
                    if (readAs.ValueKind != JsonValueKind.String || readAs.GetString() != "person" || system.Value.EnumerateObject().Count() != 1)
                    {
                        throw new MaterializeUsageException($"The system '{system.Name}' says how it is read by 'readAs': the one value is \"person\", and nothing stands beside it — no account reads it here.");
                    }

                    sources.OnlyAsPerson.Add(system.Name);
                    continue;
                }

                var variable = MaterializeOptions.SecretVariable(system.Name);
                if (!variables.TryAdd(variable, system.Name))
                {
                    throw new MaterializeUsageException($"The systems '{variables[variable]}' and '{system.Name}' would share the secret variable {variable}: name them apart.");
                }

                if (system.Value.ValueKind == JsonValueKind.Object)
                {
                    if (system.Value.TryGetProperty("copy", out _) && VisibleTo(system.Value) is null)
                    {
                        throw new MaterializeUsageException($"The collected copy '{system.Name}' tells no people apart: name the one group it is visible to ('visibleTo').");
                    }

                    if (system.Value.TryGetProperty("odata", out _) && VisibleTo(system.Value) is null)
                    {
                        throw new MaterializeUsageException($"The OData system '{system.Name}' is read with one account whoever it is for: name the one group it is visible to ('visibleTo').");
                    }

                    RefuseOtherGroups(system.Name, system.Value, group);
                }

                var secret = environment(variable) is { Length: > 0 } value
                    ? value
                    : throw new MaterializeUsageException($"The system '{system.Name}' has no secret: set {variable}.");
                sources.Openers.Add(system.Name, sources.Opener(system.Name, system.Value, secret));
            }
        }
        catch (Exception e) when (e is JsonException or ArgumentException or FormatException)
        {
            sources.Dispose();
            throw new MaterializeUsageException($"The sources file cannot be read: {e.Message}");
        }
        catch
        {
            sources.Dispose();
            throw;
        }

        return sources;
    }

    private static SourceOpener Sqlite(string system, JsonElement source, string? group)
    {
        string? Text(string property) => source.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

        var path = Text("sqlite") ?? throw new MaterializeUsageException($"The system '{system}' names no 'sqlite' file.");
        if (VisibleTo(source) is null)
        {
            throw new MaterializeUsageException($"The SQLite system '{system}' has no logins to tell people apart: name the one group it is visible to ('visibleTo').");
        }

        RefuseOtherGroups(system, source, group);
        return new SqliteSource(path).Open();
    }

    private static string? VisibleTo(JsonElement source) =>
        source.TryGetProperty("visibleTo", out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    private static void RefuseOtherGroups(string system, JsonElement source, string? group)
    {
        if (VisibleTo(source) is { } visibleTo && group is not null && !string.Equals(group, visibleTo, StringComparison.Ordinal))
        {
            throw new MaterializeUsageException($"The system '{system}' is visible to the group '{visibleTo}' only, and this pass is for '{group}': leave it out of this group's sources.");
        }
    }

    private SourceOpener Opener(string system, JsonElement source, string secret)
    {
        ValueTask<string> Secret(CancellationToken _) => ValueTask.FromResult(secret);

        string Text(string property) => source.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : throw new MaterializeUsageException($"The system '{system}' names no '{property}'.");

        if (source.ValueKind != JsonValueKind.Object)
        {
            throw new MaterializeUsageException($"The system '{system}' is not an object.");
        }

        if (source.TryGetProperty("postgres", out _))
        {
            return new PostgresSource(Text("postgres")).As(Text("user"), Secret, "saem-materialize");
        }

        if (source.TryGetProperty("mysql", out _))
        {
            return new MySqlSource(Text("mysql")).As(Text("user"), Secret, "saem-materialize");
        }

        HttpClient Client(string url)
        {
            var http = new HttpClient { BaseAddress = new Uri(url.EndsWith('/') ? url : url + "/") };
            _clients.Add(http);
            return http;
        }

        if (source.TryGetProperty("copy", out _))
        {
            return new CollectedCopySource(Client(Text("copy"))).As(Secret);
        }

        if (source.TryGetProperty("odata", out _))
        {
            return new ODataSource(Client(Text("odata"))).AsAccount(Text("tokenEndpoint"), Text("clientId"), Secret);
        }

        if (source.TryGetProperty("morphdb", out _))
        {
            return new MorphDbSource(Client(Text("morphdb")), Guid.Parse(Text("projectId"))).As(Secret);
        }

        throw new MaterializeUsageException($"The system '{system}' says neither postgres, mysql, morphdb, copy, odata nor sqlite.");
    }

    public void Dispose()
    {
        foreach (var client in _clients)
        {
            client.Dispose();
        }
    }
}
