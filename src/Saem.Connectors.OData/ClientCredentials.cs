using System.Net;
using System.Text.Json;
using Saem.Query;

namespace Saem.Connectors.OData;

/// <summary>
/// The account's token, by the OAuth 2.0 client credentials grant (RFC 6749 section 4.4), kept until shortly before it expires. A
/// refused account is not presented again for a while: each lookup would otherwise be another failed login, and a service that
/// locks an account for those would lock this one.
/// </summary>
internal sealed class ClientCredentials(HttpClient http, Uri tokenEndpoint, string clientId, SecretProvider secret, TimeProvider time)
{
    internal static readonly TimeSpan RefusedFor = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private Task<(string Token, DateTimeOffset RenewAt)>? _asking;
    private DateTimeOffset _refusedUntil;

    /// <summary>The token to present. <paramref name="refused"/> is one the service has just refused, which is not given again.</summary>
    public async ValueTask<string> GetAsync(string? refused, CancellationToken cancellationToken)
    {
        for (var renewed = false; ; renewed |= refused is not null)
        {
            Task<(string Token, DateTimeOffset RenewAt)> asking;
            lock (_gate)
            {
                if (_asking is null or { IsFaulted: true } or { IsCanceled: true })
                {
                    if (time.GetUtcNow() < _refusedUntil)
                    {
                        throw Refused(null);
                    }

                    // Shared by every lookup that needs it meanwhile, so it is nobody's to cancel; the client's timeout ends it.
                    _asking = AskAsync();
                }

                asking = _asking;
            }

            var (token, renewAt) = await asking.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (token != refused && time.GetUtcNow() < renewAt)
            {
                return token;
            }

            lock (_gate)
            {
                if (ReferenceEquals(_asking, asking))
                {
                    _asking = null;
                }

                // The endpoint gives the refused token again, as one that keeps a token until it expires does: asking on would never end.
                if (renewed && token == refused)
                {
                    _refusedUntil = time.GetUtcNow() + RefusedFor;
                    throw new ODataSourceException(
                        "The service refused the account's token and the token endpoint gives the same one again; it is not asked again for a while.", HttpStatusCode.Unauthorized);
                }
            }
        }
    }

    private async Task<(string, DateTimeOffset)> AskAsync()
    {
        // Off the lock the caller holds before anything that may take time.
        await Task.Yield();
        var given = await secret(CancellationToken.None).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(given))
        {
            throw new ODataSourceException("The secret provider returned no secret; no token was asked for.");
        }

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = given,
        });
        var asked = time.GetUtcNow();
        using var response = await http.PostAsync(tokenEndpoint, form, CancellationToken.None).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // 400 is how the grant refuses a client it does not know (invalid_client may be either).
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                lock (_gate)
                {
                    _refusedUntil = time.GetUtcNow() + RefusedFor;
                }

                throw Refused(response.StatusCode);
            }

            throw new ODataSourceException($"The token endpoint answered {(int)response.StatusCode}.", response.StatusCode);
        }

        try
        {
            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync().ConfigureAwait(false)).ConfigureAwait(false);
            if (body.RootElement.ValueKind == JsonValueKind.Object
                && body.RootElement.TryGetProperty("access_token", out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } token)
            {
                var lifetime = body.RootElement.TryGetProperty("expires_in", out var seconds) && seconds.ValueKind == JsonValueKind.Number && seconds.TryGetInt32(out var s) && s > 0
                    ? TimeSpan.FromSeconds(s)
                    : TimeSpan.FromMinutes(5);
                return (token, asked + (lifetime > RenewBefore * 2 ? lifetime - RenewBefore : lifetime / 2));
            }
        }
        catch (JsonException)
        {
        }

        throw new ODataSourceException("The token endpoint answered without an access token.", response.StatusCode);
    }

    private static ODataSourceException Refused(HttpStatusCode? status)
    {
        const string message = "The token endpoint refused the account; it is not asked again for a while.";
        return status is { } s ? new ODataSourceException(message, s) : new ODataSourceException(message);
    }
}
