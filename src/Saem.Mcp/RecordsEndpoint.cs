using System.Buffers;
using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Saem.Contracts;
using Saem.Ontology;
using Saem.Query;

namespace Saem.Mcp;

/// <summary>A listing's budget: how much one may hold, how long it may take, and how many are read at once.</summary>
public sealed class RecordsOptions
{
    /// <summary>The most records one listing may hold; a type with more is not listed in part.</summary>
    public int MaxRecords { get; set; } = RecordsReader.DefaultMaxRecords;

    /// <summary>How long a listing may take, the caller's own reading of it included, before it is broken off.</summary>
    public TimeSpan Deadline { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How many listings are read at once; one more is turned away to ask again, so that whole tables read together do not crowd the sources.</summary>
    public int MaxConcurrent { get; set; } = 4;
}

/// <summary>
/// <c>POST /records</c>: a listing (<see cref="RecordsCall"/>) run as the person the request's token names, for an application that
/// counts and shows records itself. It is not a tool: a model handed a whole table would add it up in its head. The answer is one
/// JSON object to a line (<see cref="RecordsLine"/>), sent as the source is read. What goes wrong before the first record is
/// an HTTP error with a <see cref="RecordsFailed"/> body; after it, the same object is the last line.
/// </summary>
internal sealed partial class RecordsEndpoint : IDisposable
{
    private const int MaxRequestBytes = 64 * 1024;
    private const int MaxConditions = 100;
    private const int FlushBytes = 32 * 1024;

    // Letters stand as they are in any script: as escapes, a Korean text is twice its size on the wire.
    private static readonly JsonWriterOptions Line = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly IOntologyCatalog _catalog;
    private readonly RecordsReader _reader;
    private readonly ISourceLogins _logins;
    private readonly InteractionLog _interactions;
    private readonly TimeSpan _deadline;
    private readonly int _maxConcurrent;
    private readonly SemaphoreSlim _reading;
    private readonly ILogger<RecordsEndpoint> _logger;

    public RecordsEndpoint(
        IOntologyCatalog catalog, ISourceLogins logins, IProjectionStates projections, InteractionLog interactions, IOptions<RecordsOptions> options, ILogger<RecordsEndpoint> logger)
    {
        _catalog = catalog;
        _reader = new RecordsReader(catalog, maxRecords: options.Value.MaxRecords, projections: projections);
        _logins = logins;
        _interactions = interactions;
        _deadline = options.Value.Deadline;
        _maxConcurrent = options.Value.MaxConcurrent;
        _reading = new SemaphoreSlim(_maxConcurrent);
        _logger = logger;
    }

    public void Dispose() => _reading.Dispose();

    public async Task HandleAsync(HttpContext http)
    {
        if (Person.From(http.User) is not { } person || PresentedToken.FromAuthorization(http.Request.Headers.Authorization) is not { } token)
        {
            await RefuseAsync(http, StatusCodes.Status403Forbidden, RecordsFailure.Unavailable,
                "The request's token names no person (it has no 'sub' claim, or its 'act' claim does not name the agent), so there is no one to read as.").ConfigureAwait(false);
            return;
        }

        if (_interactions.NotRecording is { } notRecorded)
        {
            await RefuseAsync(http, StatusCodes.Status503ServiceUnavailable, RecordsFailure.Unavailable, $"The listing was not read: {notRecorded} A call that cannot be recorded is not served.").ConfigureAwait(false);
            return;
        }

        using var span = InteractionLog.Source.StartActivity("list_records");
        var listing = new Listing(person, Guid.NewGuid().ToString("N"), Activity.Current?.TraceId.ToHexString(), Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow);
        Ontology.Ontology ontology;
        try
        {
            ontology = await _catalog.GetAsync(http.RequestAborted).ConfigureAwait(false);
        }
        catch (OntologyDeclarationException e)
        {
            LogNoOntology(e, listing.Id);
            Record(listing, Ontology.Ontology.Create([]), null, 0, "failed", "ontology", span);
            await RefuseAsync(http, StatusCodes.Status503ServiceUnavailable, RecordsFailure.Unavailable, LookupRunner.OntologyUnreadable).ConfigureAwait(false);
            return;
        }

        var (call, malformed) = await CallAsync(http).ConfigureAwait(false);
        if (call is null)
        {
            Record(listing, ontology, null, 0, "invalid", "malformed_arguments", span);
            await RefuseAsync(http, StatusCodes.Status400BadRequest, RecordsFailure.Invalid, malformed).ConfigureAwait(false);
            return;
        }

        if (!await _reading.WaitAsync(TimeSpan.Zero, http.RequestAborted).ConfigureAwait(false))
        {
            Record(listing, ontology, call, 0, "failed", "busy", span);
            http.Response.Headers.RetryAfter = "2";
            await RefuseAsync(http, StatusCodes.Status429TooManyRequests, RecordsFailure.Busy, $"{_maxConcurrent} listings are being read already, as many as are read at once. Nothing was read; ask again shortly.").ConfigureAwait(false);
            return;
        }

        try
        {
            await ListAsync(http, call, listing, ontology, token, span).ConfigureAwait(false);
        }
        finally
        {
            _reading.Release();
        }
    }

    private async Task ListAsync(HttpContext http, RecordsCall call, Listing listing, Ontology.Ontology ontology, PresentedToken token, Activity? span)
    {
        var sent = 0;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        deadline.CancelAfter(_deadline);
        var lines = _reader.ReadAsync(call, _logins.SessionsFor(listing.Person, token, listing.Id), deadline.Token).GetAsyncEnumerator(deadline.Token);
        Task<bool>? pending = null;
        try
        {
            // Not written until the source has answered: until then a failure is still an HTTP error.
            RecordsStart? start = null;
            var writer = new Utf8JsonWriter(http.Response.BodyWriter, Line);
            await using var closing = writer.ConfigureAwait(false);
            var unflushed = 0L;
            while (true)
            {
                // A driver that does not hear the cancellation holds on until its own time-out; the caller does not wait for it.
                pending = lines.MoveNextAsync().AsTask();
                if (!await pending.WaitAsync(deadline.Token).ConfigureAwait(false))
                {
                    break;
                }

                if (lines.Current is RecordsStart started)
                {
                    start = started with { AnsweredFor = new Viewer(listing.Person.Subject, listing.Person.Actor) };
                    continue;
                }

                if (start is not null)
                {
                    http.Response.ContentType = "application/x-ndjson; charset=utf-8";
                    Write(http, writer, start);
                    start = null;
                }

                unflushed += Write(http, writer, lines.Current);
                sent += lines.Current is ListedRecord ? 1 : 0;
                if (unflushed >= FlushBytes)
                {
                    unflushed = 0;
                    await http.Response.BodyWriter.FlushAsync(deadline.Token).ConfigureAwait(false);
                }
            }

            await http.Response.BodyWriter.FlushAsync(deadline.Token).ConfigureAwait(false);
            Record(listing, ontology, call, sent, "listed", null, span);
        }
        catch (Exception e)
        {
            if (http.RequestAborted.IsCancellationRequested)
            {
                // The caller left; what was sent was sent.
                Record(listing, ontology, call, sent, "failed", "caller_left", span);
                return;
            }

            var (status, reason, errorType, message) = Failure(e, call, ontology, deadline.IsCancellationRequested);
            if (reason is RecordsFailure.Source or RecordsFailure.AmbiguousKey || e is OntologyDeclarationException)
            {
                LogListingFailed(e, listing.Id, listing.Person.Subject);
            }

            Record(listing, ontology, call, sent, status == StatusCodes.Status400BadRequest ? "invalid" : "failed", errorType, span);
            await RefuseAsync(http, status, reason, message).ConfigureAwait(false);
        }
        finally
        {
            await LeaveAsync(lines, pending).ConfigureAwait(false);
        }
    }

    /// <summary>Closes the reading — at once when it has stopped, else when the read still out comes back: it cannot be closed under it.</summary>
    private static async ValueTask LeaveAsync(IAsyncEnumerator<RecordsLine> lines, Task<bool>? pending)
    {
        if (pending is null or { IsCompleted: true })
        {
            await CloseAsync(lines).ConfigureAwait(false);
            return;
        }

        _ = pending.ContinueWith(async left =>
        {
            _ = left.Exception;
            await CloseAsync(lines).ConfigureAwait(false);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private static async Task CloseAsync(IAsyncEnumerator<RecordsLine> lines)
    {
#pragma warning disable CA1031 // A session that cannot be closed has nothing left to report.
        try
        {
            await lines.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
#pragma warning restore CA1031
    }

    private (int Status, RecordsFailure Reason, string ErrorType, string Message) Failure(Exception e, RecordsCall call, Ontology.Ontology ontology, bool late)
    {
        var system = ontology.EntityTypes.TryGetValue(call.Type, out var type) ? type.System : "-";
        return e switch
        {
            UnknownTermException unknown => (400, RecordsFailure.Invalid, "unknown_term", "The listing is not in the ontology's terms: " + string.Join(" ", unknown.Problems)),
            UncomparableValueException => (400, RecordsFailure.Invalid, "malformed_arguments", $"The 'value' given for '{call.Where?.Field}' of '{call.Type}' is not a value that field holds: its source reads it as another kind of value (a number, a date). Nothing was read."),
            TooManyRecordsException => (422, RecordsFailure.TooMany, "too_many", e.Message),
            AmbiguousKeyException => (422, RecordsFailure.AmbiguousKey, "ambiguous_key", e.Message),
            // Put out of order between this read of it and the listing's own.
            OntologyDeclarationException => (503, RecordsFailure.Unavailable, "ontology", LookupRunner.OntologyUnreadable),
            NoSourceLoginException => (503, RecordsFailure.Unavailable, "no_source_login", $"No login is set up for the source system '{system}', so nothing was read."),
            _ when late => (504, RecordsFailure.Deadline, "deadline", $"The listing was not read within {_deadline.TotalSeconds:0.#} seconds, so it was stopped. It is not whole."),
            // Its detail (hosts, server messages) stays in the log.
            _ => (502, RecordsFailure.Source, "source", $"The source system '{system}' failed while it was read, so the listing is not whole. Nothing is known about what it holds."),
        };
    }

    /// <summary>Says what went wrong: as an HTTP error while nothing has been sent, else as the last line.</summary>
    private static async Task RefuseAsync(HttpContext http, int status, RecordsFailure reason, string message)
    {
        if (!http.Response.HasStarted && http.Response.BodyWriter.UnflushedBytes == 0)
        {
            http.Response.StatusCode = status;
            http.Response.ContentType = "application/json; charset=utf-8";
        }

        var writer = new Utf8JsonWriter(http.Response.BodyWriter, Line);
        await using var closing = writer.ConfigureAwait(false);
        Write(http, writer, new RecordsFailed(reason, message));
        await http.Response.BodyWriter.FlushAsync(http.RequestAborted).ConfigureAwait(false);
    }

    private static long Write(HttpContext http, Utf8JsonWriter writer, RecordsLine line)
    {
        writer.Reset();
        JsonSerializer.Serialize(writer, line, ContractJson.Default.RecordsLine);
        writer.Flush();
        http.Response.BodyWriter.Write("\n"u8);
        return writer.BytesCommitted + 1;
    }

    /// <summary>The listing asked for, or what the request has wrong — nothing it held is repeated.</summary>
    private static async Task<(RecordsCall? Call, string Malformed)> CallAsync(HttpContext http)
    {
        const string Shape = "The body is not a listing: it is a JSON object naming 'type', 'read' (fields, possibly none) and, for some of the records, 'where': a 'field' with the 'value' it holds (both strings) or with how it compares ('is': equal, notEqual, less, atMost, greater, atLeast with a 'value'; empty, notEmpty without), or 'all' or 'any' with a list of those — 100 at most.";
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = MaxRequestBytes;
        }

        RecordsCall? call;
        try
        {
            call = await JsonSerializer.DeserializeAsync(http.Request.Body, ContractJson.Default.RecordsCall, http.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception e) when (e is JsonException or BadHttpRequestException)
        {
            return (null, Shape);
        }

        return call is null || string.IsNullOrWhiteSpace(call.Type) || call.Read is null || call.Read.Any(string.IsNullOrWhiteSpace)
            || call.Where is { } where && !WellFormed(where)
                ? (null, Shape)
                : (call, "");
    }

    /// <summary>Whether every condition is one thing — a field, all of several, or any of several — and gives a value where its comparison takes one.</summary>
    private static bool WellFormed(RecordsCondition where)
    {
        var budget = MaxConditions;
        return One(where);

        bool One(RecordsCondition? condition)
        {
            if (condition is null || --budget < 0)
            {
                return false;
            }

            if (condition.Field is not null)
            {
                var valueless = condition.Is is Comparison.Empty or Comparison.NotEmpty;
                return condition is { All: null, Any: null } && !string.IsNullOrWhiteSpace(condition.Field)
                    && (valueless ? condition.Value is null : condition.Value is { Length: <= LookupRunner.MaxTextLength });
            }

            return condition is { Is: null, Value: null } && condition.All is null != condition.Any is null
                && (condition.All ?? condition.Any) is { Count: > 0 } several && several.All(One);
        }
    }

    /// <summary>Writes the interaction: the type and fields the ontology declares, and how many records were sent — no key and no value.</summary>
    private void Record(Listing listing, Ontology.Ontology ontology, RecordsCall? call, int records, string outcome, string? errorType, Activity? span)
    {
        var type = call is null ? null : ontology.EntityTypes.GetValueOrDefault(call.Type);
        string Field(string field) => type?.Fields.ContainsKey(field) == true ? field : LookupRunner.Undeclared;
        _interactions.Write(new Interaction(
            listing.Id, listing.At, Stopwatch.GetElapsedTime(listing.Started).TotalMilliseconds, listing.Person.Subject, listing.Person.Actor,
            type?.Name ?? LookupRunner.Undeclared, [], call is null ? [] : [.. call.Read.Select(Field).Distinct(StringComparer.Ordinal)],
            outcome, [], null, errorType, null, 0, listing.Person.Delegation, listing.TraceId)
        {
            Operation = "records",
            Over = "http",
            Records = records,
            Where = call?.Where is { } where ? string.Join(", ", where.Every().Select(c => c.Field).OfType<string>().Select(Field).Distinct(StringComparer.Ordinal)) : null,
        }, span);
    }

    private sealed record Listing(Person Person, string Id, string? TraceId, long Started, DateTimeOffset At);

    [LoggerMessage(Level = LogLevel.Error, Message = "listing {ListingId} for {Person} failed at a source")]
    private partial void LogListingFailed(Exception exception, string listingId, string person);

    [LoggerMessage(Level = LogLevel.Error, Message = "listing {ListingId} was not run: the ontology cannot be read")]
    private partial void LogNoOntology(Exception exception, string listingId);
}
