using System.Net;
using System.Runtime.CompilerServices;
using Saem.Contracts;
using Saem.Query;
using SourceConnector;
using SourceConnector.Http;
using SecretProvider = Saem.Query.SecretProvider;
using SourceRow = Saem.Query.SourceRow;

namespace Saem.Connectors.OData;

/// <summary>
/// One application read through the OData (v4) interface it offers of itself: as the person asking, where it takes a token meant for
/// it and decides itself what that person is shown, or with an account it gave saem. The account is the same whoever asks, so a
/// session with it sees every row the account may read — which is why a deployment attaches one only by declaring the group that may
/// see that whole. An application that shows each person something else is not described by one account's view.
/// <para>
/// Everything is read with <c>GET</c>, only the entity sets and columns the declarations name are asked for, and each read says
/// what the application holds at that moment. The one other request, for an account, exchanges its id and secret for a token.
/// </para>
/// <para>
/// The service is read with the SourceConnector.OData package; what is here gives saem's questions to it and its failures to saem.
/// </para>
/// </summary>
public sealed class ODataSource
{
    /// <summary>How old a reading of the metadata may be when a column's type is asked for.</summary>
    internal static readonly TimeSpan ModelKeptFor = TimeSpan.FromMinutes(1);

    private readonly HttpClient _http;
    private readonly TimeProvider? _time;

    /// <summary>
    /// A source whose service root is <paramref name="http"/>'s base address. The caller owns the client and shares it across
    /// lookups; who reads is given with <see cref="As(SecretProvider)"/> or <see cref="AsAccount"/>, so a client that already carries an <c>Authorization</c> header is refused.
    /// </summary>
    /// <param name="http">A client whose base address is the service root, ending with <c>/</c>.</param>
    /// <param name="time">The clock tokens expire by; the system's when omitted.</param>
    /// <exception cref="ArgumentException">The client has no base address, or carries a credential.</exception>
    public ODataSource(HttpClient http, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (http.BaseAddress is null)
        {
            throw new ArgumentException("A source's client says where the service is: set its base address.", nameof(http));
        }

        if (http.DefaultRequestHeaders.Authorization is not null)
        {
            throw new ArgumentException("A source's client says where it is, not who reads: leave out the Authorization header.", nameof(http));
        }

        _http = http;
        _time = time;
    }

    /// <summary>
    /// Opens sessions as the person <paramref name="token"/> names — a token meant for this service, never the one saem was called with.
    /// It is asked for once per session, when the session opens. The service is asked what it holds with the same token, and nothing of
    /// its answer is shared with another session: what one person's metadata names is not another's to know.
    /// </summary>
    public SourceOpener As(SecretProvider token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return async cancellationToken =>
        {
            var presented = await token(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(presented))
            {
                throw new ODataSourceException("The token provider returned no token; the session was not opened.");
            }

            return new Session(new SourceConnector.OData.ODataSource(_http, _http.BaseAddress!, HttpAccount.Bearer(_ => ValueTask.FromResult(presented), time: _time), time: _time));
        };
    }

    /// <summary>
    /// Opens sessions with the account <paramref name="clientId"/>. The token is shared by the sessions of one opener and asked for
    /// when it is needed; <paramref name="secret"/> is asked for each time a token is, and not kept.
    /// </summary>
    /// <param name="tokenEndpoint">Where the account's id and secret are exchanged for a token: an address, or a path on the service's own host.</param>
    /// <param name="clientId">The account's id.</param>
    /// <param name="secret">The account's secret.</param>
    public SourceOpener AsAccount(string tokenEndpoint, string clientId, SecretProvider secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenEndpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(secret);
        var endpoint = new Uri(_http.BaseAddress!, tokenEndpoint);
        if (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("The token endpoint is an http(s) address, or a path on the service's own host.", nameof(tokenEndpoint));
        }

        var account = new ClientCredentials(_http, endpoint, clientId, ct => secret(ct), time: _time);
        var source = new SourceConnector.OData.ODataSource(_http, _http.BaseAddress!, account, time: _time);
        return _ => ValueTask.FromResult<ISourceSession>(new Session(source));
    }

    private sealed class Session(ISource source) : ISourceSession, IChangedRows, ISearchedSource, IIntegerColumns, INarrowedSource, ISelfDescribingSource
    {
        public ValueTask<IReadOnlyList<SourceRow>> ReadAsync(string table, KeyParts keyColumns, KeyParts key, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
            WhereAsync(table, keyColumns, keyColumns, key, columns, null, SourceComparison.Equal, cancellationToken);

        public ValueTask<IReadOnlyList<SourceRow>> FindAsync(string table, KeyParts keyColumns, KeyParts compared, KeyParts value, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default) =>
            WhereAsync(table, keyColumns, compared, value, columns, limit, SourceComparison.Equal, cancellationToken);

        public ValueTask<IReadOnlyList<SourceRow>> SearchAsync(string table, KeyParts keyColumns, string column, string words, IReadOnlyList<string> columns, int limit, CancellationToken cancellationToken = default) =>
            WhereAsync(table, keyColumns, column, words, columns, limit, SourceComparison.Contains, cancellationToken);

        public async ValueTask<bool> HoldsIntegersAsync(string table, string column, CancellationToken cancellationToken = default)
        {
            var set = await DescribedAsync(table, cancellationToken).ConfigureAwait(false);
            return set.Columns.TryGetValue(column, out var held)
                ? held.Type == SourceType.WholeNumber
                : throw new ODataSourceException($"The entity set '{table}' has no column '{column}'.");
        }

        public async ValueTask<IReadOnlyList<string>?> ListTablesAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                return await source.ListSetsAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SourceFailureException e)
            {
                throw Told(e);
            }
        }

        public async ValueTask<DescribedTable> DescribeTableAsync(string table, CancellationToken cancellationToken = default)
        {
            var set = await DescribedAsync(table, cancellationToken).ConfigureAwait(false);
            return new DescribedTable(set.Name, set.Key, [.. set.Columns.Values.Select(c => new DescribedColumn(c.Name, c.Type switch
            {
                SourceType.WholeNumber or SourceType.Number => ColumnHolds.Number,
                SourceType.Date or SourceType.Timestamp => ColumnHolds.Date,
                SourceType.Other => ColumnHolds.Other,
                _ => ColumnHolds.Text,
            }))]);
        }

        public IAsyncEnumerable<SourceRow> ScanAsync(string table, KeyParts keyColumns, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
            RowsAsync(new SourceRead(table, columns) { Key = [.. keyColumns] }, cancellationToken);

        public async IAsyncEnumerable<SourceRow> ScanWithinAsync(string table, KeyParts keyColumns, IReadOnlyList<string> columns, RowBounds within, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var whole = new SourceRead(table, columns) { Key = [.. keyColumns] };
            var filter = Fence.Of(within, await DescribedAsync(table, cancellationToken).ConfigureAwait(false));
            await using var rows = RowsAsync(filter is null ? whole : whole with { Where = [filter] }, cancellationToken).GetAsyncEnumerator(cancellationToken);
            var refused = false;
            try
            {
                if (!await rows.MoveNextAsync().ConfigureAwait(false))
                {
                    yield break;
                }
            }
            catch (Exception e) when (filter is not null && e is UncomparableValueException or ODataSourceException { Status: HttpStatusCode.BadRequest or HttpStatusCode.NotImplemented or HttpStatusCode.InternalServerError })
            {
                // A service need not take every comparison. One it does not take leaves out nothing: the set is read whole.
                refused = true;
            }

            if (refused)
            {
                await foreach (var row in RowsAsync(whole, cancellationToken).ConfigureAwait(false))
                {
                    yield return row;
                }

                yield break;
            }

            do
            {
                yield return rows.Current;
            }
            while (await rows.MoveNextAsync().ConfigureAwait(false));
        }

        public IAsyncEnumerable<SourceRow> ScanChangedAsync(string table, KeyParts keyColumns, IReadOnlyList<string> columns, string column, string since, CancellationToken cancellationToken = default) =>
            RowsAsync(new SourceRead(table, columns) { Key = [.. keyColumns], Where = [SourceCondition.AtLeast(column, since)] }, cancellationToken);

        public async ValueTask<string?> LatestChangeAsync(string table, string column, CancellationToken cancellationToken = default)
        {
            try
            {
                return (await source.ReadNewestAsync(table, column, null, cancellationToken).ConfigureAwait(false)).Value;
            }
            catch (SourceFailureException e)
            {
                throw Told(e);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private async ValueTask<SourceSet> DescribedAsync(string table, CancellationToken cancellationToken)
        {
            try
            {
                return await source.DescribeAsync(table, ModelKeptFor, cancellationToken).ConfigureAwait(false);
            }
            catch (SourceFailureException e)
            {
                throw Told(e);
            }
        }

        private async ValueTask<IReadOnlyList<SourceRow>> WhereAsync(
            string table, KeyParts keyColumns, KeyParts compared, KeyParts value, IReadOnlyList<string> columns, int? limit, SourceComparison comparison, CancellationToken cancellationToken)
        {
            var rows = new List<SourceRow>();
            var read = new SourceRead(table, columns) { Key = [.. keyColumns], Where = [.. compared.Select((c, i) => new SourceCondition(c, comparison, value[i]))], Limit = limit };
            await foreach (var row in RowsAsync(read, cancellationToken).ConfigureAwait(false))
            {
                rows.Add(row);
            }

            return rows;
        }

        private async IAsyncEnumerable<SourceRow> RowsAsync(SourceRead read, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await using var pages = source.ReadAsync(read, cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                try
                {
                    if (!await pages.MoveNextAsync().ConfigureAwait(false))
                    {
                        yield break;
                    }
                }
                catch (SourceFailureException e)
                {
                    throw Told(e);
                }

                foreach (var row in pages.Current.Rows)
                {
                    yield return new SourceRow(new KeyParts(row.Key), row.Values);
                }
            }
        }

        /// <summary>A value none of the column's own is the asker's to mend; every other failure is the source's.</summary>
        private static Exception Told(SourceFailureException e) =>
            e.Kind == SourceFailureKind.ValueDoesNotFit ? new UncomparableValueException(e.Subject!)
            : e.Status is { } status ? new ODataSourceException(e.Message, status) : new ODataSourceException(e.Message, e);
    }
}
