using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Saem.Contracts;
using Saem.Ontology;
using Saem.Query;

namespace Saem.Mcp;

/// <summary>What a lookup came to: an answer, with the marks of <see cref="InjectionSignals"/> for a model that reads it, or why there is none.</summary>
internal readonly record struct LookupOutcome(LookupAnswer? Answer, JsonArray? Suspect, LookupFailed? Failed);

/// <summary>
/// One lookup, run as the person the request's token names, whichever door it came by — the tool a model calls (<see cref="LookupTool"/>)
/// or the request an application sends (<see cref="LookupEndpoint"/>): the same checks, the same walk, the same deadline and the same record of
/// who looked where. A door only says what came of it in its own protocol.
/// </summary>
internal sealed partial class LookupRunner
{
    private readonly IOntologyCatalog _catalog;
    private readonly LookupWalker _walker;
    private readonly TimeSpan _deadline;
    private readonly ISourceLogins _logins;
    private readonly IGroupStores _groups;
    private readonly InteractionLog _interactions;
    private readonly ILogger<LookupRunner> _logger;

    public LookupRunner(
        IOntologyCatalog catalog, ISourceLogins logins, IGroupStores groups, IProjectionStates projections, InteractionLog interactions, IOptions<LookupOptions> options, ILogger<LookupRunner> logger)
    {
        _interactions = interactions;
        _catalog = catalog;
        _walker = new LookupWalker(catalog, maxCandidatesPerStep: options.Value.MaxCandidatesPerStep, projections: projections);
        _deadline = options.Value.Deadline;
        _logins = logins;
        _groups = groups;
        _logger = logger;
    }

    /// <param name="arguments">The members of the lookup, as they were sent.</param>
    /// <param name="person">Who the lookup runs as; null when the token names nobody.</param>
    /// <param name="token">The token the person presented, exchanged for each source's.</param>
    /// <param name="over">The door: <c>mcp</c> or <c>http</c>, kept in the interaction.</param>
    /// <param name="startSpan">Starts the span the door is traced by.</param>
    public async ValueTask<LookupOutcome> RunAsync(
        IDictionary<string, JsonElement>? arguments, Person? person, PresentedToken? token, string over, Func<Activity?> startSpan, CancellationToken cancellationToken)
    {
        if (person is null)
        {
            // Authentication already demands a token; one that names nobody cannot be run as anyone.
            return Failed(LookupFailure.Unavailable, "The request's token names no person (it has no 'sub' claim, or its 'act' claim does not name the agent), so there is no one to run the lookup as.");
        }

        if (token is null)
        {
            // Unreachable behind authentication; refused rather than assumed, since a source's token is exchanged from it.
            return Failed(LookupFailure.Unavailable, "The request presented no bearer token, so no source can be read as its person.");
        }

        // The interaction log is the record of who looked where: with nothing keeping it (a log level raised above Information at run time
        // — a start with it already raised is refused by AuditSinkCheck), a lookup would leave no trace of the person's reach, so it is not run.
        if (_interactions.NotRecording is { } notRecorded)
        {
            return Failed(LookupFailure.Unavailable, $"The lookup was not run: {notRecorded} A call that cannot be recorded is not served; nothing was read.");
        }

        // The call's span, under the request's trace when there is one (W3C trace context). The lookup is named by an id of its own,
        // made here: a trace id is the caller's to choose, so several calls under one trace — or a trace id picked to collide — would
        // otherwise be one interaction. The interaction carries both, which is how the source's log (named by the lookup id) and a
        // tracing backend (named by the trace) are read together.
        using var span = startSpan();
        var lookupId = Guid.NewGuid().ToString("N");
        var traceId = Activity.Current?.TraceId.ToHexString();
        var started = Stopwatch.GetTimestamp();
        var at = DateTimeOffset.UtcNow;

        // A call that is not shaped like a lookup is still a call someone made, and the one that answers for it is the person it ran as:
        // it is logged as invalid with nothing of what was sent (there is no declared type, relation or field to name).
        LookupOutcome Invalid(string message)
        {
            _interactions.Write(new Interaction(
                lookupId, at, Stopwatch.GetElapsedTime(started).TotalMilliseconds, person.Subject, person.Actor,
                Undeclared, [], [], "invalid", [], null, "malformed_arguments", _interactions.KeyId, 0, person.Delegation, traceId)
            { Over = over }, span);
            return Failed(LookupFailure.Invalid, message);
        }

        // A key or a value is a string whatever the field holds; one written as a JSON number is told so by the member's name, where the
        // reader would only say that the value could not be converted.
        if (NotAString(arguments) is { } member)
        {
            return Invalid($"The arguments are not a lookup: '{member}' is written as a string, in quotes, whatever kind of value the field holds — \"1000\", not 1000.");
        }

        LookupCall? call;
        try
        {
            call = JsonSerializer.Deserialize(JsonSerializer.SerializeToElement(arguments ?? new Dictionary<string, JsonElement>()), ContractJson.Default.LookupCall);
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            // ArgumentException: a shape the contract refuses while it is read (a start with both a key and a field, or neither).
            return Invalid($"The arguments are not a lookup: {Plain(e.Message)}");
        }

        // A name left out of the path or the read (a JSON null, or an empty string) names no relation and no field: said as the shape of
        // a lookup, not discovered later as a source that failed.
        if (call?.Start is null || Unnamed(call.Start.Type) || call.Path is null || call.Read is null || call.Path.Any(Unnamed) || call.Read.Any(Unnamed))
        {
            return Invalid("A lookup names 'start' (type, and key, where or called), 'path' (relations, possibly none) and 'read' (fields).");
        }

        // A start named by a field's value names the field and the value it holds; one without either is not a start the lookup can run.
        if (call.Start.Where is { } where && (Unnamed(where.Field) || where.Value is null))
        {
            return Invalid("A 'start' named by a field's value gives the 'field' and the 'value' it holds: where: { field, value }.");
        }

        if (call.Start.Called is { } called && Unnamed(called))
        {
            return Invalid("A 'start' named by what it is called gives words of the name: called: \"…\".");
        }

        // No key, value or name in a lookup is as long as this: text of that length is not one, and is not carried to the sources (where it
        // would be reported as a source that failed) or into the message that names what was not understood.
        if (TextsOf(call).Any(t => t.Length > MaxTextLength))
        {
            return Invalid($"A name, key or value in a lookup is at most {MaxTextLength} characters.");
        }

        // A field named twice is the same field: reading it again asks for nothing more, and an answer that held it once for each
        // time it was named would be counted that many times by a caller that adds values up.
        call = call with { Read = [.. call.Read.Distinct(StringComparer.Ordinal)] };

        Ontology.Ontology ontology;
        try
        {
            ontology = await _catalog.GetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OntologyDeclarationException e)
        {
            // Nothing of the call can be named: no declaration says which of its names are the ontology's.
            LogNoOntology(e, lookupId);
            _interactions.Write(new Interaction(
                lookupId, at, Stopwatch.GetElapsedTime(started).TotalMilliseconds, person.Subject, person.Actor,
                Undeclared, [], [], "failed", [], null, "ontology", _interactions.KeyId, 0, person.Delegation, traceId)
            { Over = over }, span);
            return Failed(LookupFailure.Unavailable, OntologyUnreadable);
        }

        string SystemOf(string type) => ontology.EntityTypes.TryGetValue(type, out var declared) ? declared.System : "-";

        // The log keeps what the ontology declares and nothing of a caller's own words: a type, relation or field it does not declare could be
        // any text — a value put in a name's place — and would be written to the log, the OCSF event and the span as given.
        var declaredTypes = ontology.EntityTypes.Keys.ToHashSet(StringComparer.Ordinal);
        var declaredSteps = ontology.Relations.Keys.Concat(ontology.Inverses.Keys).Concat(ontology.Identities.Keys).ToHashSet(StringComparer.Ordinal);
        var declaredFields = ontology.EntityTypes.Values.SelectMany(t => t.Fields.Keys).ToHashSet(StringComparer.Ordinal);
        static string Declared(string name, HashSet<string> declared) => declared.Contains(name) ? name : Undeclared;

        // The records the walk asked a source for, as it asked — kept whether the walk was answered, refused, stopped or failed.
        var trace = new ReadTrace();
        IReadOnlyList<AccessedRecord> Accessed() =>
        [
            .. trace.Attempts.Select(a =>
            {
                var system = SystemOf(a.Type);
                return new AccessedRecord(system, a.Type, _interactions.Name(system, a.Type, a.Key), a.Status);
            }),
        ];

        void Record(string outcome, InteractionRefusal? refusal = null, string? errorType = null, int suspect = 0, int unread = 0) =>
            _interactions.Write(new Interaction(
                lookupId, at, Stopwatch.GetElapsedTime(started).TotalMilliseconds, person.Subject, person.Actor,
                Declared(call.Start.Type, declaredTypes), [.. call.Path.Select(p => Declared(p, declaredSteps))], [.. call.Read.Select(f => Declared(f, declaredFields))],
                outcome, Accessed(), refusal, errorType, _interactions.KeyId, suspect, person.Delegation, traceId, unread)
            { Over = over }, span);

        LookupAnswer answer;
        // The deadline bounds the whole lookup — token exchanges, source reads, partition reads.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_deadline);
        try
        {
            var relations = new GroupRelations(_groups.StoresOf(person), _groups.Iris, _logger);
            var walk = _walker.RunAsync(call, _logins.SessionsFor(person, token, lookupId), relations, trace, deadline.Token);

            // The caller stops waiting at the deadline whether or not the walk does: a driver that is connecting, or closing a session, to
            // a source that has stopped responding does not hear the cancellation and holds on until its own time-out. The walk left behind
            // closes its sessions as it ends, and what it comes to is nobody's answer.
            _ = walk.ContinueWith(static left => _ = left.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            answer = await walk.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Not a refusal and not a source's fault: saem stopped waiting, so nothing is said.
            Record("failed", errorType: "deadline");
            var waiting = trace.Waiting;
            return Failed(LookupFailure.Deadline, $"The lookup was not answered within {_deadline.TotalSeconds:0.#} seconds, so it was stopped{(waiting is null ? "" : $" while waiting for the source system '{waiting.System}' (atHop {waiting.AtHop})")}. This is a failure, not a refusal: nothing is known about what the sources hold.", waiting);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller left while sources were being read: what was reached was reached.
            Record("failed", errorType: "caller_left");
            throw;
        }
        catch (TooBroadException e)
        {
            // saem's own limit, not an answer about the sources: no count, and the caller can narrow the lookup.
            Record("invalid", errorType: "too_broad");
            return Failed(LookupFailure.TooBroad, e.Message);
        }
        catch (UncomparableValueException e) when (call.Start.Where is { } asked
            && ontology.EntityTypes.TryGetValue(call.Start.Type, out var compared) && compared.Fields.TryGetValue(asked.Field, out var column) && column == e.Column)
        {
            // The value the caller wrote is not one the field's column holds: theirs to correct, and no source failed. The field is named —
            // the ontology declares it — and nothing of the value is said or logged.
            Record("invalid", errorType: "malformed_arguments");
            return Failed(LookupFailure.Invalid, $"The arguments are not a lookup: the 'value' given for '{asked.Field}' of '{call.Start.Type}' is not a value that field holds — "
                + "its source reads the field as another kind of value (a number, a date) and could not read this one as that. Nothing was read.");
        }
        catch (UncomparableValueException e) when (e.StartKey && call.Start.Where is null)
        {
            // The same for the key the lookup starts from: the caller wrote it, and nothing of it is said or logged.
            Record("invalid", errorType: "malformed_arguments");
            return Failed(LookupFailure.Invalid, $"The arguments are not a lookup: the 'key' given for '{call.Start.Type}' is not a value that type's key holds — "
                + "its source reads the key as another kind of value (a number, a date) and could not read this one as that. Nothing was read.");
        }
        catch (AmbiguousKeyException e)
        {
            // The declaration and the data disagree: no source failed and nothing is refused. Said with the type and its key column; the key
            // asked for is in neither the message nor the log.
            LogAmbiguousKey(lookupId, e.Type ?? Undeclared, e.KeyColumn ?? Undeclared);
            Record("invalid", errorType: "ambiguous_key");
            return Failed(LookupFailure.AmbiguousKey, e.Message);
        }
        catch (UnknownTermException e)
        {
            // The question is malformed, which is not a refusal: a refusal is an answer about the sources.
            Record("invalid", errorType: "unknown_term");
            // With nothing declared every name is unknown: say that, so a caller does not take it for a misspelling.
            return Failed(LookupFailure.Invalid, ontology.EntityTypes.Count == 0 ? NothingDeclared : e.Message);
        }
        catch (UnsearchedSourceException e)
        {
            Record("invalid", errorType: "unsearched_source");
            return Failed(LookupFailure.Invalid, e.Message);
        }
        catch (NoSourceLoginException e)
        {
            Record("invalid", errorType: "no_source_login");
            return Failed(LookupFailure.Unavailable, e.Message);
        }
        catch (OntologyDeclarationException e)
        {
            // Put out of order between this read of it and the walk's own.
            LogNoOntology(e, lookupId);
            Record("failed", errorType: "ontology");
            return Failed(LookupFailure.Unavailable, OntologyUnreadable);
        }
        catch (MaterializedRelationsException e)
        {
            // The group's store failed, not a source: said as such, with its detail kept in the log.
            LogLookupFailed(e, lookupId, person.Subject);
            Record("failed", errorType: "materialized_relations");
            return Failed(LookupFailure.MaterializedRelations, $"The materialized relations of the group '{e.Partition}' could not be read, so the lookup was not answered. This is a failure, not a refusal: nothing is known about what they hold.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A source that fails is a fault, not a refusal. Its detail (hosts, server messages) stays in the log.
            LogLookupFailed(e, lookupId, person.Subject);
            Record("failed", errorType: "source");
            return trace.Waiting is { } failed
                ? Failed(LookupFailure.Source, $"The source system '{failed.System}' failed while the lookup ran (atHop {failed.AtHop}), so it was not answered. This is a failure, not a refusal: nothing is known about what the source holds.{(failed.AtHop > 0 ? " What stands before that step can be asked for on its own." : "")}", failed)
                : Failed(LookupFailure.Internal, "The lookup failed while no source was being read, so it was not answered. This is a failure, not a refusal: nothing is known about what the sources hold.");
        }

        // Values that read as instructions to a model are marked, not changed: the value is the source's fact.
        var suspect = InjectionSignals.For(answer);
        if (answer is Refused { Refusal: var refusal })
        {
            Record("refused",
                new InteractionRefusal(JsonNamingPolicy.CamelCase.ConvertName(refusal.Reason.ToString()), refusal.AtHop, refusal.Relation, refusal.System));
        }
        else
        {
            // A field read and not stated gave no value: counted apart from what the answer stated.
            Record(answer is Candidates ? "candidates" : "answered", suspect: suspect?.Count ?? 0, unread: (answer as Answered)?.Unread?.Count ?? 0);
        }

        // The answer is this person's view: said in it, so it is not taken for anyone else's once passed on.
        answer = answer with { AnsweredFor = new Viewer(person.Subject, person.Actor) };
        return new LookupOutcome(answer, suspect, null);
    }

    private static LookupOutcome Failed(LookupFailure reason, string message, SourceCall? at = null) =>
        new(null, null, new LookupFailed(reason, message) { System = at?.System, AtHop = at?.AtHop });

    /// <summary>What a caller is told while no ontology is in force: an empty list of types is not an answer to «what can I ask».</summary>
    internal const string NothingDeclared =
        "No ontology is in force yet: nothing has been declared, so there is nothing to ask. A builder confirms a draft through the admin API, and a later listing of this tool names the entity types.";

    /// <summary>What a caller is told while the ontology cannot be read. Which file, and what is wrong in it, is in the log: it is for whoever runs the server.</summary>
    internal const string OntologyUnreadable =
        "The ontology cannot be read at the moment, so nothing was asked of any source. This is a failure of the server's setup, not an answer: whoever runs it finds the reason in its log.";

    private static bool Unnamed(string? name) => string.IsNullOrWhiteSpace(name);

    /// <summary>The member of a start — its <c>key</c>, its <c>called</c>, or its <c>where</c>'s <c>value</c> — that was written as something other than a string; null when neither was.</summary>
    private static string? NotAString(IDictionary<string, JsonElement>? arguments)
    {
        static bool Other(JsonElement value) => value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null or JsonValueKind.Undefined);

        if (arguments is null || !arguments.TryGetValue("start", out var start) || start.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var member in (string[])["key", "called"])
        {
            if (start.TryGetProperty(member, out var named) && Other(named)
                && !(member == "key" && named.ValueKind == JsonValueKind.Array && named.GetArrayLength() > 0 && named.EnumerateArray().All(part => part.ValueKind == JsonValueKind.String)))
            {
                return member;
            }
        }

        return start.TryGetProperty("where", out var where) && where.ValueKind == JsonValueKind.Object && where.TryGetProperty("value", out var value) && Other(value)
            ? "value"
            : null;
    }

    /// <summary>The longest name, key or value a lookup names — well past any key a source holds.</summary>
    internal const int MaxTextLength = 1_000;

    private static IEnumerable<string> TextsOf(LookupCall call)
    {
        yield return call.Start.Type;
        foreach (var part in call.Start.Key ?? Enumerable.Empty<string>())
        {
            yield return part;
        }

        if (call.Start.Called is { } called)
        {
            yield return called;
        }

        if (call.Start.Where is { } where)
        {
            yield return where.Field;
            yield return where.Value;
        }

        foreach (var name in call.Path.Concat(call.Read))
        {
            yield return name;
        }
    }

    /// <summary>
    /// A reader's complaint about the call, without the names of the contract types it was read into: what the caller
    /// needs is the member it sent that a lookup does not have, not the server's own type for a lookup.
    /// </summary>
    private static string Plain(string message)
    {
        message = System.Text.RegularExpressions.Regex.Replace(message, @"\s*(?:contained )?in type '[^']*'", string.Empty);
        message = message.Replace(".NET member", "member", StringComparison.Ordinal);
        message = System.Text.RegularExpressions.Regex.Replace(message, @"\bSaem\.Contracts\.(\w+)", match => match.Groups[1].Value switch
        {
            "LookupCall" => "a lookup",
            "LookupStart" => "a start",
            "FieldMatch" => "a where",
            _ => "a lookup part",
        });
        return System.Text.RegularExpressions.Regex.Replace(message, @"\s*Path: .*$", string.Empty, System.Text.RegularExpressions.RegexOptions.Singleline).Trim();
    }

    /// <summary>What the log says in place of a name the ontology does not declare.</summary>
    internal const string Undeclared = "(undeclared)";

    [LoggerMessage(Level = LogLevel.Warning, Message = "lookup {LookupId} read more than one row for one key of '{Type}', whose declared key is '{KeyColumn}'; the declaration and the data disagree")]
    private partial void LogAmbiguousKey(string lookupId, string type, string keyColumn);

    [LoggerMessage(Level = LogLevel.Error, Message = "lookup {LookupId} for {Person} failed at a source")]
    private partial void LogLookupFailed(Exception exception, string lookupId, string person);

    [LoggerMessage(Level = LogLevel.Error, Message = "lookup {LookupId} was not run: the ontology cannot be read")]
    private partial void LogNoOntology(Exception exception, string lookupId);
}
