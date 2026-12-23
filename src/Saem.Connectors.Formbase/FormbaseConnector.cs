using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Eyu.Core.Declared;
using Eyu.Core.Ports;
using Eyu.Core.Primitives;
using Eyu.Core.Records;

namespace Saem.Connectors.Formbase;

/// <summary>
/// Reads one Formbase instance over its HTTP surface and hands Eyu what it asks for: what a form
/// type declares (<see cref="IStructureSource"/>) and the documents it holds
/// (<see cref="IRecordSample"/>). A subject is a form type.
/// <para>
/// Read-only, and only over HTTP. Formbase runs in its own process and saem never loads its engine:
/// the process boundary is the licence boundary, and a connector that linked the engine in would
/// also be reading Formbase's storage behind its back. Nothing here writes, and nothing here judges —
/// entities and relations are Eyu's to propose from what this returns.
/// </para>
/// <para>
/// Documents are read from the raw stream, not from projected records: a projection carries only the
/// declared columns, and the fields nobody has declared yet are exactly what Eyu is asked to judge.
/// </para>
/// </summary>
/// <param name="http">
/// A client whose <see cref="HttpClient.BaseAddress"/> is the Formbase instance. The caller owns its
/// lifetime and any authentication in front of the instance.
/// </param>
/// <param name="formbaseNamespace">
/// The Formbase namespace to address, sent as <c>Formbase-Namespace</c>; omitted, the instance's own.
/// </param>
/// <param name="sample">
/// Which end of a form type's stream a sample is taken from. The most recent records by default: a
/// sample is read to learn what a form type holds now, and after a revision its oldest records are the
/// ones that no longer say.
/// </param>
public sealed class FormbaseConnector(HttpClient http, string? formbaseNamespace = null, SampleDirection sample = SampleDirection.Newest) : IStructureSource, IRecordSample
{
    private const string NamespaceHeader = "Formbase-Namespace";
    private const string NoDeclaration = "/problems/no-declaration";

    /// <summary>The largest page the raw stream serves; a sample larger than this is read in several pages.</summary>
    private const int MaxPageSize = 1000;

    /// <summary>
    /// The first stretch of the stream read when sampling the most recent records, at least. Watermarks
    /// number every form type's documents in one sequence, so a stretch holds this form type's documents
    /// and no more than that many of them — often fewer, which is why a stretch that falls short is
    /// followed by one twice as wide.
    /// </summary>
    private const int MinimumStretch = 128;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<DeclaredStructure?> GetStructureAsync(SubjectRef subject, CancellationToken cancellationToken = default)
    {
        if (await ReadDeclarationAsync(subject, cancellationToken).ConfigureAwait(false) is not { } declaration)
        {
            return null;
        }

        var fields = (declaration.Fields ?? [])
            .Select(field => new DeclaredField(field.Name, Kind: ToDeclaredKind(field.Type), Required: !field.Nullable))
            .ToList();

        var declaredRelations = (declaration.Relations ?? [])
            .Select(relation => new DeclaredRelation(
                relation.Name,
                SubjectRef.Create(relation.Target),
                ViaField: relation.KeyField,
                Kind: ToRelationKind(relation.Kind)));
        var relations = WithBoundFields(WithParent(declaredRelations, declaration.SectionOf), declaration.Fields ?? []);

        return new DeclaredStructure(subject, fields, relations, declaration.DeclarationVersion.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// For a repeated section, the declared relations and the link back to the parent its rows are cut
    /// from, through the field each row carries the parent's value in — the same link Eyu's in-process
    /// Formbase adapter reads. Without it, two rows of one sheet agree on that field and nothing says why.
    /// </summary>
    private static IEnumerable<DeclaredRelation> WithParent(IEnumerable<DeclaredRelation> declared, SectionOfResponse? section) =>
        section is null
            ? declared
            : [.. declared, new DeclaredRelation(section.Relation, SubjectRef.Create(section.FormType), ViaField: section.KeyField, Kind: DeclaredRelationKind.Parent)];

    /// <summary>
    /// The declaration in force for <paramref name="subject"/>, or null when it has none.
    /// </summary>
    private async Task<DeclarationResponse?> ReadDeclarationAsync(SubjectRef subject, CancellationToken cancellationToken)
    {
        using var response = await SendAsync($"formtypes/{Uri.EscapeDataString(subject.Value)}/declaration", cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            // Only the answer "this form type has no declaration" means nothing is declared. Any other
            // 404 — a wrong base address, a host without this route — is a failure to read, and reading
            // it as "nothing declared" would send Eyu off to infer what was in fact declared.
            var problem = await ReadProblemAsync(response, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound && problem?.Type == NoDeclaration)
            {
                return null;
            }

            throw Refused(response, problem);
        }

        return await response.Content.ReadFromJsonAsync<DeclarationResponse>(Json, cancellationToken).ConfigureAwait(false)
            ?? throw new FormbaseConnectorException($"Formbase answered the declaration of '{subject}' with an empty body.");
    }

    /// <summary>
    /// The declared relations, then one for each field bound to another form type (its <c>target</c>): a
    /// bound field is a declared reference too, only declared on the field rather than as a relation, and
    /// leaving it out would drop a declared fact. The bound field itself carries the reference — its value
    /// is the target's — and so does the field holding the target record's key, when the binding names
    /// one (<c>viaField</c>). Each becomes a reference relation named after the field that carries it; a
    /// field already carrying a declared relation to the same form type adds nothing. The same reading
    /// as Eyu's in-process Formbase adapter, so a declaration means one thing whichever way it is read.
    /// </summary>
    private static List<DeclaredRelation> WithBoundFields(IEnumerable<DeclaredRelation> declared, IEnumerable<FieldResponse> fields)
    {
        var relations = declared.ToList();
        foreach (var field in fields)
        {
            if (field.Target is not { } target)
            {
                continue;
            }

            var subject = SubjectRef.Create(target.FormType);
            foreach (var carrier in target.ViaField is { } via && via != field.Name ? new[] { field.Name, via } : [field.Name])
            {
                if (!relations.Any(r => r.Target == subject && r.ViaField == carrier))
                {
                    relations.Add(new DeclaredRelation(carrier, subject, ViaField: carrier, Kind: DeclaredRelationKind.Reference));
                }
            }
        }

        return relations;
    }

    /// <summary>
    /// Up to <paramref name="maxCount"/> of the form type's standing records, the most recent by default
    /// or the earliest when the connector was built for it, in the order Formbase accepted them (the oldest
    /// of those chosen first). Each record's top-level members become its fields — a string as its
    /// text, a nested object or array as its JSON, except the array a declared repeated section is held
    /// in, whose items are that section's records — and its id is the Formbase document id, so a claim
    /// Eyu grounds in it points back at a document the instance can show. Each record carries the form
    /// type it was sampled from as its subject, so a field's declared role is read for that form type
    /// rather than guessed from its name.
    /// <para>
    /// Records, not appends. A document that names its record (<c>recordKey</c>) replaces that record's
    /// earlier documents, and a retirement — or an erased latest document — removes the record — the same fold Formbase's own projection
    /// applies — so a corrected record is sampled once, as corrected, and a retired one not at all. A
    /// document without a key is a record of its own; an instance that predates record keys sends none,
    /// and every document is sampled as before. Reading from the start stops once
    /// <paramref name="maxCount"/> records stand, so a record corrected or retired further along the
    /// stream is sampled as it stood there; reading from the end meets the latest document of each record
    /// first, so a record is always sampled as it stands now and a retired one is not sampled at all.
    /// A sampled record's <see cref="RawRecord.Key"/> is that record key — its identity apart from the
    /// document (the version) its id names — and is null for a document without one.
    /// </para>
    /// <para>
    /// A repeated section has no documents of its own: its declaration names the parent
    /// (<c>sectionOf</c>), and its records are the rows Formbase cuts from the parent's standing documents
    /// the way the projection cuts them and serves with <c>GET /formtypes/{section}/rows</c> — one per item
    /// of the section array, the item's members as fields, and the parent's value of the key field over an
    /// item member of the same name. A row's id is the name Formbase gives it to be cited by, taken as given
    /// (the document's id, a slash and the item's position). A parent whose section cannot be read holds no
    /// rows. Up to <paramref name="maxCount"/> parent documents are read, and up to <paramref name="maxCount"/>
    /// rows returned — the last rows of the parents chosen when sampling the most recent records.
    /// </para>
    /// </summary>
    public async Task<IReadOnlyList<RawRecord>> SampleAsync(SubjectRef subject, int maxCount, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxCount);

        var declaration = await ReadDeclarationAsync(subject, cancellationToken).ConfigureAwait(false);
        if (declaration?.SectionOf is not null)
        {
            // A section has no documents of its own: Formbase cuts its rows out of the parent's standing documents and names each
            // one for citation, so a row's name and position are Formbase's and are taken as given.
            var rows = (await StandingAsync(subject, maxCount, ofSection: true, cancellationToken).ConfigureAwait(false))
                .SelectMany(document => document.Rows!.Select(row => new RawRecord(row.Name, Flatten(row.Body), subject)));
            return [.. sample == SampleDirection.Newest ? rows.TakeLast(maxCount) : rows.Take(maxCount)];
        }

        // A section array is not a field of its parent: its items are the section's records, and the
        // parent's projected table does not carry it.
        var sectionFields = (declaration?.Relations ?? []).Select(r => r.SectionField).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return [.. (await StandingAsync(subject, maxCount, ofSection: false, cancellationToken).ConfigureAwait(false))
            .Select(document => new RawRecord(
                document.DocumentId.ToString(),
                Flatten(document.Body).Where(f => !sectionFields.Contains(f.Key)).ToDictionary(),
                subject,
                document.RecordKey))];
    }

    /// <summary>
    /// Reads again the documents a claim cited, from the form type's raw stream as it stands now, and says for each
    /// how it stands: still the current version of its record, corrected since, retired, or not there at all — and
    /// the fields it carries. A document is named by its Formbase document id, the id a sampled record carries, so a
    /// citation is checked against the stream and not against the sample it was drawn from.
    /// </summary>
    /// <remarks>
    /// Reads the form type's whole stream once: a record's later documents can be anywhere after the one cited.
    /// A repeated section has no documents of its own — its rows are cut by Formbase and named by it — so a
    /// citation of one is reported <see cref="DocumentStanding.NotCheckable"/> without a read.
    /// </remarks>
    /// <param name="subject">The form type the documents were cited of.</param>
    /// <param name="documentIds">The cited ids, as <see cref="RawRecord.Id"/> carries them.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>One reading for each id asked about, keyed by the id as given.</returns>
    public async Task<IReadOnlyDictionary<string, DocumentReading>> ReadCitedAsync(
        SubjectRef subject, IReadOnlyCollection<string> documentIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var none = new Dictionary<string, string?>();
        var readings = new Dictionary<string, DocumentReading>(StringComparer.Ordinal);
        if (documentIds.Count == 0)
        {
            return readings;
        }

        var declaration = await ReadDeclarationAsync(subject, cancellationToken).ConfigureAwait(false);
        if (declaration?.SectionOf is not null)
        {
            foreach (var id in documentIds)
            {
                readings[id] = new DocumentReading(DocumentStanding.NotCheckable, none);
            }

            return readings;
        }

        var sectionFields = (declaration?.Relations ?? []).Select(r => r.SectionField).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var wanted = documentIds.ToHashSet(StringComparer.Ordinal);

        // Ascending watermarks: the last document met for a record key is its current one.
        var current = new Dictionary<string, (long Watermark, bool Retired)>(StringComparer.Ordinal);
        var found = new Dictionary<string, DocumentResponse>(StringComparer.Ordinal);
        long after = 0;
        while (true)
        {
            var page = await ReadPageAsync(subject, after, MaxPageSize, ofSection: false, cancellationToken).ConfigureAwait(false);
            foreach (var document in page.Documents)
            {
                if (document.RecordKey is { } key)
                {
                    current[key] = (document.Watermark, document.Gone);
                }

                if (wanted.Contains(document.DocumentId.ToString()))
                {
                    found[document.DocumentId.ToString()] = document;
                }
            }

            if (page.Documents.Count == 0 || page.Documents[^1].Watermark >= page.RawHead)
            {
                break;
            }

            after = page.Documents[^1].Watermark;
        }

        foreach (var id in documentIds)
        {
            if (!found.TryGetValue(id, out var document) || document.Erased is not null)
            {
                readings[id] = new DocumentReading(DocumentStanding.Missing, none);
                continue;
            }

            var standing = DocumentStanding.Standing;
            if (document.RecordKey is { } key && current.TryGetValue(key, out var latest))
            {
                standing = latest.Retired ? DocumentStanding.Retired
                    : latest.Watermark != document.Watermark ? DocumentStanding.Superseded
                    : DocumentStanding.Standing;
            }

            readings[id] = new DocumentReading(standing, Flatten(document.Body).Where(f => !sectionFields.Contains(f.Key)).ToDictionary());
        }

        return readings;
    }

    /// <summary>
    /// The standing documents of <paramref name="formType"/>, oldest first, up to <paramref name="maxCount"/>
    /// — the fold described on <see cref="SampleAsync"/>, taken from the start of the stream or from its end.
    /// </summary>
    private Task<List<DocumentResponse>> StandingAsync(SubjectRef formType, int maxCount, bool ofSection, CancellationToken cancellationToken) =>
        sample == SampleDirection.Newest
            ? StandingNewestAsync(formType, maxCount, ofSection, cancellationToken)
            : StandingOldestAsync(formType, maxCount, ofSection, cancellationToken);

    private async Task<List<DocumentResponse>> StandingOldestAsync(SubjectRef formType, int maxCount, bool ofSection, CancellationToken cancellationToken)
    {
        // Standing records by position in the stream: the latest document of each key, and every document
        // without one. A later document of a key moves the record to that document's position.
        var standing = new SortedDictionary<long, DocumentResponse>();
        var latestByKey = new Dictionary<string, long>(StringComparer.Ordinal);
        long after = 0;
        while (standing.Count < maxCount)
        {
            var page = await ReadPageAsync(formType, after, Math.Min(maxCount - standing.Count, MaxPageSize), ofSection, cancellationToken).ConfigureAwait(false);

            // The whole page is folded, even past maxCount: a later document on it may correct or retire a
            // record already counted.
            foreach (var document in page.Documents)
            {
                if (document.RecordKey is { } key)
                {
                    if (latestByKey.Remove(key, out var earlier))
                    {
                        standing.Remove(earlier);
                    }

                    if (!document.Gone)
                    {
                        latestByKey[key] = document.Watermark;
                    }
                }

                if (document.Gone)
                {
                    continue;
                }

                standing[document.Watermark] = document;
            }

            if (page.Documents.Count == 0 || page.Documents[^1].Watermark >= page.RawHead)
            {
                break;
            }

            after = page.Documents[^1].Watermark;
        }

        return [.. standing.Values.Take(maxCount)];
    }

    /// <summary>
    /// The most recent standing documents, found by reading stretches of the stream from its head down.
    /// The fold runs the other way round from <see cref="StandingOldestAsync"/>: the first document met
    /// for a key is its latest, so it stands (unless it retires the key) and every older one of that key
    /// is passed over — a retirement met in one stretch hides the key's documents in all the older ones.
    /// </summary>
    private async Task<List<DocumentResponse>> StandingNewestAsync(SubjectRef formType, int maxCount, bool ofSection, CancellationToken cancellationToken)
    {
        if (maxCount == 0)
        {
            return [];
        }

        // The head is read once and held: documents accepted while the stretches are read are not part of
        // this sample, so the stretches stay disjoint and the sample is one moment of the stream.
        var high = (await ReadPageAsync(formType, after: 0, limit: 0, ofSection, cancellationToken).ConfigureAwait(false)).RawHead;
        var standing = new SortedDictionary<long, DocumentResponse>();
        var met = new HashSet<string>(StringComparer.Ordinal);
        var width = (long)Math.Max(maxCount, MinimumStretch);
        while (high > 0)
        {
            var low = Math.Max(0, high - width);
            var stretch = await ReadStretchAsync(formType, low, high, (int)Math.Min(width, MaxPageSize), ofSection, cancellationToken).ConfigureAwait(false);
            for (var i = stretch.Count - 1; i >= 0; i--)
            {
                var document = stretch[i];
                if ((document.RecordKey is { } key && !met.Add(key)) || document.Gone)
                {
                    continue;
                }

                standing[document.Watermark] = document;
            }

            if (standing.Count >= maxCount)
            {
                break;
            }

            high = low;
            width = Math.Min(width * 2, long.MaxValue / 4);
        }

        return [.. standing.Values.TakeLast(maxCount)];
    }

    /// <summary>
    /// The form type's documents with a watermark above <paramref name="low"/> up to and including
    /// <paramref name="high"/>, oldest first. The stream has no upper bound to ask for, so a page that runs
    /// past <paramref name="high"/> is cut there.
    /// </summary>
    private async Task<List<DocumentResponse>> ReadStretchAsync(SubjectRef formType, long low, long high, int pageSize, bool ofSection, CancellationToken cancellationToken)
    {
        var documents = new List<DocumentResponse>();
        var after = low;
        while (true)
        {
            var page = await ReadPageAsync(formType, after, pageSize, ofSection, cancellationToken).ConfigureAwait(false);
            documents.AddRange(page.Documents.TakeWhile(d => d.Watermark <= high));
            if (page.Documents.Count == 0 || page.Documents[^1].Watermark >= high)
            {
                return documents;
            }

            after = page.Documents[^1].Watermark;
        }
    }

    /// <summary>
    /// A page of the form type's raw stream — or, for a repeated section (<paramref name="ofSection"/>), of its parent's stream with
    /// the rows each document holds, which Formbase cuts and names (<c>GET /formtypes/{section}/rows</c>). Both come back as
    /// documents with a watermark, a record key and a retirement mark, so the one fold reads either.
    /// </summary>
    private async Task<DocumentPageResponse> ReadPageAsync(SubjectRef formType, long after, int limit, bool ofSection, CancellationToken cancellationToken)
    {
        var path = ofSection ? "rows" : "documents";
        using var response = await SendAsync(
            $"formtypes/{Uri.EscapeDataString(formType.Value)}/{path}?after={after.ToString(CultureInfo.InvariantCulture)}&limit={limit.ToString(CultureInfo.InvariantCulture)}",
            cancellationToken).ConfigureAwait(false);

        if (ofSection && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            throw new FormbaseConnectorException(
                $"This Formbase instance does not serve a repeated section's rows (GET /formtypes/{{type}}/rows answered {(int)response.StatusCode} for '{formType}'). " +
                "Reading a section's records needs a Formbase that serves them.");
        }

        if (response.StatusCode == HttpStatusCode.MethodNotAllowed)
        {
            throw new FormbaseConnectorException(
                "This Formbase instance does not serve a form type's raw stream (GET /formtypes/{type}/documents answered 405). " +
                "Reading documents across the process boundary needs Formbase 0.11.0 or later, which serves it.");
        }

        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        if (!ofSection)
        {
            return await response.Content.ReadFromJsonAsync<DocumentPageResponse>(Json, cancellationToken).ConfigureAwait(false)
                ?? throw new FormbaseConnectorException($"Formbase answered a page of '{formType}' with an empty body.");
        }

        var rows = await response.Content.ReadFromJsonAsync<SectionRowPageResponse>(Json, cancellationToken).ConfigureAwait(false)
            ?? throw new FormbaseConnectorException($"Formbase answered a page of '{formType}' rows with an empty body.");
        return new DocumentPageResponse(
            [.. rows.Documents.Select(d => new DocumentResponse(d.DocumentId, d.Watermark, default, d.RecordKey, d.Retired, d.Erased) { Rows = d.Rows })],
            rows.RawHead);
    }

    private async Task<HttpResponseMessage> SendAsync(string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (formbaseNamespace is not null)
        {
            request.Headers.Add(NamespaceHeader, formbaseNamespace);
        }

        return await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw Refused(response, await ReadProblemAsync(response, cancellationToken).ConfigureAwait(false));
        }
    }

    /// <summary>The body is read once, by the caller, and passed in — a response's content cannot be read twice.</summary>
    private static FormbaseConnectorException Refused(HttpResponseMessage response, ProblemResponse? problem)
    {
        var detail = problem is null ? string.Empty : $" {problem.Type}: {problem.Detail}";
        return new FormbaseConnectorException(
            $"Formbase answered {(int)response.StatusCode} to {response.RequestMessage?.RequestUri}.{detail}",
            response.StatusCode);
    }

    private static async Task<ProblemResponse?> ReadProblemAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<ProblemResponse>(Json, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private static Dictionary<string, string?> Flatten(JsonElement body)
    {
        var fields = new Dictionary<string, string?>();
        if (body.ValueKind != JsonValueKind.Object)
        {
            return fields;
        }

        foreach (var property in body.EnumerateObject())
        {
            fields[property.Name] = property.Value.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.String => property.Value.GetString(),
                _ => property.Value.GetRawText(),
            };
        }

        return fields;
    }

    private static DeclaredValueKind ToDeclaredKind(string type) => type switch
    {
        "text" => DeclaredValueKind.Text,
        "integer" => DeclaredValueKind.WholeNumber,
        "decimal" => DeclaredValueKind.FractionalNumber,
        "boolean" => DeclaredValueKind.Boolean,
        "timestamp" => DeclaredValueKind.Timestamp,
        "date" => DeclaredValueKind.Date,
        "uuid" => DeclaredValueKind.Identifier,
        "jsonb" => DeclaredValueKind.Structured,
        _ => throw new FormbaseConnectorException($"Formbase declared a column type this connector does not know how to carry: '{type}'."),
    };

    private static DeclaredRelationKind ToRelationKind(string? kind) => kind switch
    {
        "reference" => DeclaredRelationKind.Reference,
        "child" => DeclaredRelationKind.Child,
        _ => throw new FormbaseConnectorException($"Formbase declared a relation kind this connector does not know how to carry: '{kind}'."),
    };

    /// <param name="SectionOf">The parent a repeated section's rows are cut from; absent for a form type with documents of its own, and from instances before 0.33.0.</param>
    private sealed record DeclarationResponse(
        long DeclarationVersion,
        IReadOnlyList<FieldResponse>? Fields,
        IReadOnlyList<RelationResponse>? Relations,
        SectionOfResponse? SectionOf = null);

    private sealed record SectionOfResponse(string FormType, string Relation, string SectionField, string KeyField);

    private sealed record FieldResponse(string Name, string Type, bool Nullable, TargetResponse? Target = null);

    /// <param name="ViaField">The field of this declaration carrying the target record's key; absent when the binding names none.</param>
    private sealed record TargetResponse(string FormType, string? ViaField = null);

    private sealed record RelationResponse(string Name, string? Kind, string Target, string? KeyField, string? SectionField = null);

    private sealed record DocumentPageResponse(IReadOnlyList<DocumentResponse> Documents, long RawHead);

    /// <param name="RecordKey">The record the document belongs to; absent from instances that predate record keys.</param>
    /// <param name="Retired">Whether the document retires <paramref name="RecordKey"/>; absent means it does not.</param>
    /// <param name="Erased">Set when the document's content was erased; absent from instances that predate erasing.</param>
    private sealed record DocumentResponse(Guid DocumentId, long Watermark, JsonElement Body, string? RecordKey = null, bool Retired = false, ErasedResponse? Erased = null)
    {
        /// <summary>Whether the document takes its record out: it retires it, or its content was erased — an earlier version does not stand again for either.</summary>
        public bool Gone => Retired || Erased is not null;

        /// <summary>The rows the document holds for a repeated section, when it was read as a section's page.</summary>
        public IReadOnlyList<SectionRowResponse>? Rows { get; init; }
    }

    private sealed record SectionRowPageResponse(IReadOnlyList<SectionDocumentResponse> Documents, long RawHead);

    /// <param name="Rows">The rows the parent document holds for the section; none when it holds none, its section cannot be read, or it retires a record, or its content was erased.</param>
    private sealed record SectionDocumentResponse(Guid DocumentId, long Watermark, string? RecordKey, bool Retired, IReadOnlyList<SectionRowResponse> Rows, ErasedResponse? Erased = null);

    /// <summary>That a document's content was erased.</summary>
    private sealed record ErasedResponse(string? Reason = null);

    /// <param name="Name">What a claim grounded in the row cites: the parent document's id, a slash, the position — Formbase's, taken as given.</param>
    private sealed record SectionRowResponse(int Position, string Name, JsonElement Body);

    private sealed record ProblemResponse(string? Type, string? Detail);
}
