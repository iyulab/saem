using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Saem.Contracts;
using Saem.Query;

namespace Saem.Mcp;

/// <summary>
/// A source system whose tables are a Formbase's projections: the Formbase that keeps the documents, and
/// which form type each table is projected from.
/// </summary>
public sealed class ProjectionSourceOptions
{
    /// <summary>The Formbase that projects into the system's tables.</summary>
    public string Url { get; set; } = "";

    /// <summary>The Formbase namespace, when the instance serves several; omitted, the instance's own.</summary>
    public string? Namespace { get; set; }

    /// <summary>One of the Formbase's access keys, sent as a bearer token; omitted when it asks for none.</summary>
    public string? AccessKey { get; set; }

    /// <summary>The form type each projected table is projected from, by table name as the ontology declares it.</summary>
    public Dictionary<string, string> FormTypes { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Asks each configured Formbase whether a table's projection is behind its documents
/// (<c>GET formtypes/{type}/projection</c>) and what it left out (<c>GET formtypes/{type}/projection/skips</c>):
/// documents it could not map, which are in no row, and values it could not put in their columns, which are empty in
/// the row. A current projection is asked at once — what it left out is its state; one already said to be behind is
/// asked only when a lookup read an empty column of it. Both are about the form type, not about anyone's rows, so they
/// are asked over the deployment's own key; the list of skipped values names documents and is only ever matched against
/// records a person read. A Formbase that cannot be asked leaves it unsaid — the facts read are still the person's own
/// reads — and is logged for whoever runs it.
/// </summary>
internal sealed partial class FormbaseProjectionStates : IProjectionStates
{
    private const string NamespaceHeader = "Formbase-Namespace";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Dictionary<string, (HttpClient Http, ProjectionSourceOptions Options)> _systems = new(StringComparer.Ordinal);
    private readonly ILogger _logger;

    public FormbaseProjectionStates(IOptions<SourceOptions> options, IHttpClientFactory httpClients, ILogger<FormbaseProjectionStates>? logger = null)
    {
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        foreach (var (system, source) in options.Value.Projections)
        {
            if (!Uri.TryCreate(source.Url, UriKind.Absolute, out var url))
            {
                throw new InvalidOperationException($"The system '{system}' names no Formbase: Saem:Sources:Projections:{system}:Url is the Formbase that projects its tables.");
            }

            var http = httpClients.CreateClient("Projections:" + system);
            http.BaseAddress = url.AbsoluteUri.EndsWith('/') ? url : new Uri(url.AbsoluteUri + "/");
            if (!string.IsNullOrEmpty(source.AccessKey))
            {
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", source.AccessKey);
            }

            _systems.Add(system, (http, source));
        }
    }

    public async ValueTask<TableProjection> StateOfAsync(string system, string table, CancellationToken cancellationToken = default)
    {
        if (!_systems.TryGetValue(system, out var source) || !source.Options.FormTypes.TryGetValue(table, out var formType))
        {
            return TableProjection.None;
        }

        try
        {
            var status = await ReadAsync(source, $"formtypes/{Uri.EscapeDataString(formType)}/projection", system, table, cancellationToken).ConfigureAwait(false);
            if (status is null)
            {
                return TableProjection.None;
            }

            switch (status.Value.GetProperty("state").GetString())
            {
                case "projected":
                    // A projection that reached the head of the stream is current, not complete. The durable record of what it left
                    // out is asked of the Formbase — `lastRun` on the state is only what the host instance itself saw since it
                    // started, and says nothing after a restart. A Formbase that cannot say leaves the state unsaid.
                    return await SkipsAsync(source, formType, system, table, cancellationToken).ConfigureAwait(false) is { } skips
                        ? new TableProjection(skips.Documents > 0 || skips.FieldCount > 0 ? SourceProjection.Incomplete : null, skips.Fields)
                        : TableProjection.None;
                case "stale":
                    return Behind(SourceProjection.Stale);
                case "unverified":
                    return Behind(SourceProjection.Unverified);
                case "notProjected":
                    // No table, so no row whose empty column could be a skipped value.
                    return new TableProjection(SourceProjection.NotProjected, SkippedFields.None);
                case var other:
                    LogUnknown(_logger, system, table, $"state '{other}'");
                    return TableProjection.None;
            }
        }
        catch (Exception e) when (Unanswered(e))
        {
            LogUnknown(_logger, system, table, e.GetType().Name);
            return TableProjection.None;
        }

        // The table's rows are what its last run left, skipped values included: asked for when a lookup read an empty column, not before.
        TableProjection Behind(SourceProjection state) => new(state, async asked =>
        {
            try
            {
                return (await SkipsAsync(source, formType, system, table, asked).ConfigureAwait(false))?.Fields ?? SkippedFields.None;
            }
            catch (Exception e) when (Unanswered(e))
            {
                LogUnknown(_logger, system, table, e.GetType().Name);
                return SkippedFields.None;
            }
        });
    }

    private static bool Unanswered(Exception e) =>
        e is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException or TaskCanceledException { InnerException: TimeoutException };

    /// <summary>
    /// What the projection left out: how many documents are in no row, and each value in no column, by its document and
    /// column. Null when the Formbase did not answer. The reasons it gives, and the documents it skipped whole, are not read.
    /// </summary>
    private async ValueTask<(int Documents, int FieldCount, SkippedFields Fields)?> SkipsAsync(
        (HttpClient Http, ProjectionSourceOptions Options) source, string formType, string system, string table, CancellationToken cancellationToken)
    {
        if (await ReadAsync(source, $"formtypes/{Uri.EscapeDataString(formType)}/projection/skips", system, table, cancellationToken).ConfigureAwait(false) is not { } skips)
        {
            return null;
        }

        // A Formbase from before values were skipped one at a time lists none; its documents count still stands.
        var fields = new List<(string, string)>();
        if (skips.TryGetProperty("skippedFields", out var listed) && listed.ValueKind == JsonValueKind.Array)
        {
            foreach (var skipped in listed.EnumerateArray())
            {
                if (skipped.ValueKind == JsonValueKind.Object
                    && skipped.TryGetProperty("documentId", out var document) && document.ValueKind == JsonValueKind.String
                    && skipped.TryGetProperty("field", out var field) && field.ValueKind == JsonValueKind.String)
                {
                    fields.Add((document.GetString()!, field.GetString()!));
                }
            }
        }

        var fieldCount = skips.TryGetProperty("fieldCount", out var counted) && counted.ValueKind == JsonValueKind.Number ? counted.GetInt32() : fields.Count;
        return (skips.GetProperty("count").GetInt32(), fieldCount, new SkippedFields(fields));
    }

    private async ValueTask<JsonElement?> ReadAsync((HttpClient Http, ProjectionSourceOptions Options) source, string path, string system, string table, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (source.Options.Namespace is { } ns)
        {
            request.Headers.Add(NamespaceHeader, ns);
        }

        using var response = await source.Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            LogUnknown(_logger, system, table, $"HTTP {(int)response.StatusCode}");
            return null;
        }

        return await response.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The projection state of '{System}'.'{Table}' could not be learned ({Why}); answers read from it say nothing of it.")]
    private static partial void LogUnknown(ILogger logger, string system, string table, string why);
}
