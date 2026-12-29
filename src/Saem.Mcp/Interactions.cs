using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Saem.Contracts;

namespace Saem.Mcp;

/// <summary>How the interaction log names the records a lookup touched.</summary>
public sealed class AuditOptions
{
    /// <summary>
    /// The deployment's secret for naming records in the log: a record key is logged as an HMAC under it,
    /// never as itself. A business key is guessable (a part number, an employee number), so a plain hash of
    /// one is read back by trying them all; a keyed one is not, without the key. Omitted, records are not
    /// named at all — the log still says what kind of entity was reached and how.
    /// </summary>
    public string? HmacKey { get; set; }

    /// <summary>Which key <see cref="HmacKey"/> is, logged beside each name so a rotated key's names stay readable.</summary>
    public string HmacKeyId { get; set; } = "k1";

    /// <summary>
    /// Whether each interaction is also written as an OCSF 1.9.0 API Activity event, one JSON object per line under the
    /// log category <c>Saem.Mcp.OcsfEvents</c>, for a SIEM to read (<see cref="OcsfEvents"/>). Off by default.
    /// </summary>
    public bool Ocsf { get; set; }
}

/// <summary>
/// What one call did, as the interaction log keeps it: who asked for whom, the shape of the question, how it
/// ended, and which records it reached — named by keyed digest. It carries no value, no record key and no
/// label: what a record holds is the source's to show, under the source's rules, and its own audit is the
/// record of it. An operator reading this log learns who looked where and what stopped them,
/// not what they saw. <c>UnreadFields</c> counts the fields an answer read and did not state (a value its projection
/// left out of the table): no value was given for them, so they are not among what the answer stated.
/// </summary>
internal sealed record Interaction(
    string Id,
    DateTimeOffset At,
    double DurationMs,
    string Subject,
    string? Actor,
    string StartType,
    IReadOnlyList<string> Path,
    IReadOnlyList<string> Read,
    string Outcome,
    IReadOnlyList<AccessedRecord> Accessed,
    InteractionRefusal? Refusal,
    string? ErrorType,
    string? KeyId,
    int SuspectClaims = 0,
    Delegation? Delegation = null,
    string? TraceId = null,
    int UnreadFields = 0)
{
    /// <summary>What was asked: a <c>lookup</c>, or <c>records</c> — a listing of a whole type.</summary>
    public string Operation { get; init; } = "lookup";

    /// <summary>The door the call came by: <c>mcp</c>, or <c>http</c> for a request an application sent itself.</summary>
    public string Over { get; init; } = "mcp";

    /// <summary>
    /// How many records a listing gave, whole or not; null for a lookup. A listing is logged by its type and this number, not record
    /// by record: it reaches every record of the type the person can see.
    /// </summary>
    public int? Records { get; init; }

    /// <summary>The field a listing was narrowed by — never the value; null when every record was asked for.</summary>
    public string? Where { get; init; }
}

/// <summary>A record the call reached: its system and type, its key as a keyed digest, and what came of it.</summary>
/// <param name="Status">What the walk's read of it came to (<see cref="Saem.Query.ReadStatus"/>): <c>read</c> — the source returned it to saem as the person;
/// <c>notVisible</c> — the source returned nothing to them; <c>failed</c> — the read did not complete.</param>
internal sealed record AccessedRecord(string System, string Type, string? Key, string Status);

/// <summary>Where a refused call stopped — the same facts the refusal itself states.</summary>
internal sealed record InteractionRefusal(string Reason, int AtHop, string? Relation, string System);

/// <summary>Writes one interaction per call — to the log, and as attributes of the call's span.</summary>
internal sealed partial class InteractionLog
{
    /// <summary>The source of the spans saem's tool calls are traced under.</summary>
    public static readonly ActivitySource Source = new("Saem.Mcp");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly byte[]? _key;
    private readonly string _keyId;
    private readonly ILogger<InteractionLog> _logger;
    private readonly ILogger? _ocsf;

    public InteractionLog(IOptions<AuditOptions> options, ILogger<InteractionLog> logger, ILoggerFactory? loggers = null)
    {
        _key = string.IsNullOrEmpty(options.Value.HmacKey) ? null : Encoding.UTF8.GetBytes(options.Value.HmacKey);
        _keyId = options.Value.HmacKeyId;
        _logger = logger;
        _ocsf = options.Value.Ocsf ? (loggers ?? throw new ArgumentNullException(nameof(loggers), "OCSF events are written through a logger factory.")).CreateLogger("Saem.Mcp.OcsfEvents") : null;
    }

    /// <summary>
    /// The keyed digest a record is named by: the system, type and key, each length-prefixed so no two
    /// triples run together into the same input. Null when the deployment set no key.
    /// </summary>
    public string? Name(string system, string type, string key)
    {
        if (_key is null)
        {
            return null;
        }

        var input = new StringBuilder();
        foreach (var part in new[] { system, type, key })
        {
            input.Append(part.Length).Append(':').Append(part);
        }

        return Convert.ToHexStringLower(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(input.ToString())));
    }

    /// <summary>The key id to log beside the names, or null when records are not named.</summary>
    public string? KeyId => _key is null ? null : _keyId;

    /// <summary>
    /// Null while every interaction is written. Otherwise what is not: an operator's log level above Information drops the
    /// interaction log (and the OCSF stream, when on) without a word, and a call nobody can account for is not one to serve.
    /// </summary>
    public string? NotRecording
    {
        get
        {
            var off = new List<string>(2);
            if (!_logger.IsEnabled(LogLevel.Information))
            {
                off.Add("Saem.Mcp.InteractionLog");
            }

            if (_ocsf is not null && !_ocsf.IsEnabled(LogLevel.Information))
            {
                off.Add("Saem.Mcp.OcsfEvents");
            }

            return off.Count == 0
                ? null
                : $"The interaction log is not being written: the log level of {string.Join(" and ", off)} is above Information.";
        }
    }

    public void Write(Interaction interaction, Activity? span)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            var serialized = JsonSerializer.Serialize(interaction, Json);
            LogInteraction(_logger, interaction.Id, interaction.Outcome, serialized);
        }

        if (_ocsf is not null && _ocsf.IsEnabled(LogLevel.Information))
        {
            var ocsfEvent = OcsfEvents.ApiActivityOf(interaction).ToJsonString();
            LogOcsfEvent(_ocsf, ocsfEvent);
        }

        if (span is null)
        {
            return;
        }

        // The span says what kind of call it was and how it ended — never who (a subject identifies a person)
        // or which records: a tracing backend is read by more people than the interaction log.
        span.SetTag("saem.interaction.id", interaction.Id);
        span.SetTag("saem.outcome", interaction.Outcome);
        span.SetTag("saem.start_type", interaction.StartType);
        span.SetTag("saem.hops", interaction.Path.Count);
        span.SetTag("saem.accessed", interaction.Accessed.Count);
        if (interaction.Records is { } records)
        {
            span.SetTag("saem.records", records);
        }

        if (interaction.SuspectClaims > 0)
        {
            span.SetTag("saem.injection_suspect_claims", interaction.SuspectClaims);
        }
        if (interaction.UnreadFields > 0)
        {
            span.SetTag("saem.unread_fields", interaction.UnreadFields);
        }

        if (interaction.Refusal is { } refusal)
        {
            span.SetTag("saem.refusal.reason", refusal.Reason);
            span.SetTag("saem.refusal.at_hop", refusal.AtHop);
        }

        if (interaction.ErrorType is { } error)
        {
            span.SetTag("error.type", error);
            span.SetStatus(ActivityStatusCode.Error);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "interaction {InteractionId} {Outcome} {Interaction}")]
    private static partial void LogInteraction(ILogger logger, string interactionId, string outcome, string interaction);

    [LoggerMessage(Level = LogLevel.Information, Message = "{OcsfEvent}")]
    private static partial void LogOcsfEvent(ILogger logger, string ocsfEvent);
}
