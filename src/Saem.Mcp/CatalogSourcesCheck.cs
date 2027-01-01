using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Saem.Ontology;

namespace Saem.Mcp;

/// <summary>
/// At start, says what the deployment cannot answer: a system the ontology declares types on that no source is
/// configured for (<see cref="SourceOptions"/>), a table of a Formbase-projected system that names no form type
/// (<see cref="ProjectionSourceOptions"/>), a collected copy's table that does not say what it is a copy of, or a catalog that cannot be read. It warns rather than refuses to
/// start — the catalog is read again on every lookup, so it may be put right without a restart, and a lookup that
/// reaches such a system is still answered as a tool error naming it.
/// </summary>
internal sealed partial class CatalogSourcesCheck(IOntologyCatalog catalog, IOptions<SourceOptions> sources, ILogger<CatalogSourcesCheck> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        Ontology.Ontology ontology;
        try
        {
            ontology = await catalog.GetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OntologyDeclarationException e)
        {
            LogUnreadable(logger, e.Message);
            return;
        }

        var configured = sources.Value.Postgres.Keys.Concat(sources.Value.MySql.Keys).Concat(sources.Value.MySqlToken.Keys).Concat(sources.Value.MorphDb.Keys).Concat(sources.Value.Sqlite.Keys).Concat(sources.Value.CollectedCopies.Keys).Concat(sources.Value.OData.Keys).ToHashSet(StringComparer.Ordinal);
        foreach (var system in ontology.EntityTypes.Values.Select(t => t.System).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (!configured.Contains(system))
            {
                LogUnconfigured(logger, system, string.Join(", ", ontology.EntityTypes.Values.Where(t => t.System == system).Select(t => t.Name).Order(StringComparer.Ordinal)));
            }
        }

        // Only a declared origin can be held against the types read from the system itself.
        foreach (var type in ontology.EntityTypes.Values.Where(t => t.CopyOf is null && sources.Value.CollectedCopies.ContainsKey(t.System)).OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            LogNoOrigin(logger, type.Name, type.System, type.Table);
        }

        // A table the host does not map to a form type is read as a plain table: a value the projection skipped in it is an empty
        // column the answer states as empty, not one it says it did not read.
        foreach (var type in ontology.EntityTypes.Values.OrderBy(t => t.System, StringComparer.Ordinal).ThenBy(t => t.Table, StringComparer.Ordinal))
        {
            if (sources.Value.Projections.TryGetValue(type.System, out var projection) && !projection.FormTypes.ContainsKey(type.Table))
            {
                LogUnmapped(logger, type.System, type.Table);
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning, Message = "The ontology declares {Types} on '{System}', which no source is configured for (Saem:Sources): lookups that reach it are answered as errors.")]
    private static partial void LogUnconfigured(ILogger logger, string system, string types);

    [LoggerMessage(Level = LogLevel.Warning, Message = "'{Type}' is read from a collected copy, '{System}'.'{Table}', and does not say what it is a copy of (copyOf): if another type reads the same table from the system itself, that is not noticed.")]
    private static partial void LogNoOrigin(ILogger logger, string type, string system, string table);

    [LoggerMessage(Level = LogLevel.Warning, Message = "'{System}'.'{Table}' is read from a Formbase's projection but names no form type (Saem:Sources:Projections:{System}:FormTypes): a value the projection skipped there is answered as empty, not as unread. Name its form type, or ignore this if the table is not a projection.")]
    private static partial void LogUnmapped(ILogger logger, string system, string table);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The ontology cannot be read, so every lookup is answered as an error until it can: {Problem}")]
    private static partial void LogUnreadable(ILogger logger, string problem);
}
