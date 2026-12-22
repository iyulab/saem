using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Xml;
using Saem.Query;

namespace Saem.Connectors.OData;

/// <summary>
/// One application read through the OData (v4) interface it offers of itself, with an account it gave saem. The account is the same
/// whoever asks, so a session sees every row the account may read — which is why a deployment attaches one only by declaring the
/// group that may see that whole. An application that shows each person something else is not described by one account's view.
/// <para>
/// Everything is read with <c>GET</c>, only the entity sets and columns the declarations name are asked for, and each read says
/// what the application holds at that moment. The one other request exchanges the account's id and secret for a token.
/// </para>
/// </summary>
public sealed class ODataSource
{
    /// <summary>The least time between two readings of the metadata: a name it does not hold is looked for again, not on every lookup.</summary>
    internal static readonly TimeSpan ModelKeptFor = TimeSpan.FromMinutes(1);

    private readonly HttpClient _http;
    private readonly Uri _tokenEndpoint;
    private readonly TimeProvider _time;

    /// <summary>
    /// A source whose service root is <paramref name="http"/>'s base address. The caller owns the client and shares it across
    /// lookups; the account is given with <see cref="As"/>, so a client that already carries an <c>Authorization</c> header is refused.
    /// </summary>
    /// <param name="http">A client whose base address is the service root, ending with <c>/</c>.</param>
    /// <param name="tokenEndpoint">Where the account's id and secret are exchanged for a token: an address, or a path on the service's own host.</param>
    /// <param name="time">The clock tokens expire by; the system's when omitted.</param>
    /// <exception cref="ArgumentException">The client has no base address, or carries a credential.</exception>
    public ODataSource(HttpClient http, string tokenEndpoint, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenEndpoint);
        if (http.BaseAddress is null)
        {
            throw new ArgumentException("A source's client says where the service is: set its base address.", nameof(http));
        }

        if (http.DefaultRequestHeaders.Authorization is not null)
        {
            throw new ArgumentException("A source's client says where it is, not who reads: leave out the Authorization header.", nameof(http));
        }

        _http = http;
        _tokenEndpoint = new Uri(http.BaseAddress, tokenEndpoint);
        if (_tokenEndpoint.Scheme != Uri.UriSchemeHttp && _tokenEndpoint.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("The token endpoint is an http(s) address, or a path on the service's own host.", nameof(tokenEndpoint));
        }

        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Opens sessions with the account <paramref name="clientId"/>. The token is shared by the sessions of one opener and asked for
    /// when it is needed; <paramref name="secret"/> is asked for each time a token is, and not kept.
    /// </summary>
    public SourceOpener As(string clientId, SecretProvider secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(secret);
        var service = new Service(_http, new ClientCredentials(_http, _tokenEndpoint, clientId, secret, _time), _time);
        return _ => ValueTask.FromResult<ISourceSession>(new ODataSourceSession(service));
    }

    /// <summary>The service as one account reads it: its token and its metadata, shared by that account's sessions.</summary>
    internal sealed class Service(HttpClient http, ClientCredentials credentials, TimeProvider time)
    {
        private readonly Lock _gate = new();
        private Task<ODataModel>? _model;
        private DateTimeOffset _modelAskedAt;

        /// <summary>The entity set and its columns, once the metadata is known to hold every one of them.</summary>
        public async ValueTask<ODataSet> SetAsync(string table, IEnumerable<string> columns, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(table);
            var wanted = columns.ToHashSet(StringComparer.Ordinal);
            while (true)
            {
                Task<ODataModel> asking;
                DateTimeOffset askedAt;
                lock (_gate)
                {
                    if (_model is null or { IsFaulted: true } or { IsCanceled: true })
                    {
                        _model = ModelAsync();
                        _modelAskedAt = time.GetUtcNow();
                    }

                    (asking, askedAt) = (_model, _modelAskedAt);
                }

                var set = (await asking.WaitAsync(cancellationToken).ConfigureAwait(false)).Set(table);
                var missing = set is null ? null : wanted.Where(c => !set.Columns.ContainsKey(c)).Order(StringComparer.Ordinal).FirstOrDefault();
                if (set is not null && missing is null)
                {
                    return set;
                }

                // The application may have gained the name since the metadata was read.
                if (time.GetUtcNow() - askedAt < ModelKeptFor)
                {
                    throw new ODataSourceException(set is null ? $"The service offers no entity set '{table}'." : $"The entity set '{table}' has no column '{missing}'.");
                }

                lock (_gate)
                {
                    if (ReferenceEquals(_model, asking))
                    {
                        _model = null;
                    }
                }
            }
        }

        /// <summary>The rows of one page, and whether the service says more follow.</summary>
        public async ValueTask<(IReadOnlyList<JsonElement> Rows, bool More)> PageAsync(string table, string query, CancellationToken cancellationToken)
        {
            using var response = await GetAsync($"{Uri.EscapeDataString(table)}?{query}", "application/json", cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new ODataSourceException($"The service answered {(int)response.StatusCode} reading '{table}'.", response.StatusCode);
            }

            try
            {
                using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
                if (body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array)
                {
                    return ([.. value.EnumerateArray().Select(row => row.Clone())], body.RootElement.EnumerateObject().Any(p => p.Name is "@odata.nextLink" or "@nextLink"));
                }
            }
            catch (JsonException)
            {
            }

            throw new ODataSourceException($"The service's page of '{table}' cannot be read: it is not a JSON list of rows.", response.StatusCode);
        }

        private async Task<ODataModel> ModelAsync()
        {
            await Task.Yield();
            using var response = await GetAsync("$metadata", "application/xml", CancellationToken.None).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new ODataSourceException($"The service answered {(int)response.StatusCode} reading its metadata.", response.StatusCode);
            }

            try
            {
                using var body = new MemoryStream(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
                return ODataModel.Parse(body);
            }
            catch (XmlException)
            {
                throw new ODataSourceException("The service's metadata cannot be read: it is not the XML form of an OData model.", response.StatusCode);
            }
        }

        private async ValueTask<HttpResponseMessage> GetAsync(string relative, string accept, CancellationToken cancellationToken)
        {
            for (string? refused = null; ;)
            {
                var token = await credentials.GetAsync(refused, cancellationToken).ConfigureAwait(false);
                using var request = new HttpRequestMessage(HttpMethod.Get, relative);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
                var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);

                // The token may have been withdrawn before it expired: one more is asked for, once.
                if (response.StatusCode != HttpStatusCode.Unauthorized || refused is not null)
                {
                    return response;
                }

                response.Dispose();
                refused = token;
            }
        }
    }
}
