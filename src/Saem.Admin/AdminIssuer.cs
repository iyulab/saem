using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;

namespace Saem.Admin;

/// <summary>
/// The admin API as a client of its issuer's token endpoint: the admin API's own client-credentials token, and the exchange
/// of a person's token for one meant for the MCP server (RFC 8693 uses the same endpoint). The endpoint is read from the
/// discovery document of the issuer whose tokens the admin API accepts, and the admin API authenticates as the confidential
/// client <see cref="AdminIdentityOptions"/> names.
/// </summary>
internal sealed class AdminIssuer(IHttpClientFactory clients, IOptionsMonitor<JwtBearerOptions> bearer, IOptions<AdminIdentityOptions> identity)
{
    /// <summary>The token the endpoint issued for <paramref name="form"/>.</summary>
    /// <exception cref="IssuerRefusedException">The issuer refused the request, or answered without an access token.</exception>
    /// <exception cref="IssuerUnavailableException">The issuer gave no answer: it could not be reached, or it failed (a 5xx, or asking for less).</exception>
    public async Task<IssuedToken> TokenAsync(IReadOnlyDictionary<string, string> form, CancellationToken cancellationToken)
    {
        var grant = form.TryGetValue("grant_type", out var g) ? g : "token";
        HttpStatusCode status;
        string body;
        try
        {
            var configuration = await bearer.Get(JwtBearerDefaults.AuthenticationScheme).ConfigurationManager!.GetConfigurationAsync(cancellationToken).ConfigureAwait(false);
            using var request = AsClient(configuration.TokenEndpoint, form);

            using var http = clients.CreateClient(nameof(AdminIssuer));
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            status = response.StatusCode;
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or IOException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // Not an answer: the discovery document or the token endpoint could not be reached in time. What the transport said
            // names where the issuer was looked for, so it stays with the inner exception and out of the message a caller may see.
            throw new IssuerUnavailableException($"The issuer gave no answer to the admin API's {grant} request: it could not be reached in time.", e);
        }

        if (status is >= HttpStatusCode.InternalServerError or HttpStatusCode.TooManyRequests)
        {
            throw new IssuerUnavailableException($"The issuer could not answer the admin API's {grant} request ({(int)status}).");
        }

        if ((int)status is < 200 or > 299)
        {
            // The issuer's error names the reason (invalid_grant, unauthorized_client …) and no secret.
            throw new IssuerRefusedException($"The issuer refused the admin API's {grant} request ({(int)status}): {body}");
        }

        using var document = JsonDocument.Parse(body);
        var token = document.RootElement;
        return token.TryGetProperty("access_token", out var access) && access.GetString() is { Length: > 0 } accessToken
            ? new IssuedToken(accessToken)
            : throw new IssuerRefusedException($"The issuer answered the admin API's {grant} request without an access token.");
    }

    /// <summary>A form post to <paramref name="endpoint"/> as the admin API's confidential client.</summary>
    private HttpRequestMessage AsClient(string endpoint, IReadOnlyDictionary<string, string> form)
    {
        var client = identity.Value;
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(
            Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(client.ClientId)}:{Uri.EscapeDataString(client.ClientSecret)}")));
        return request;
    }
}

/// <summary>An access token the issuer issued.</summary>
internal sealed record IssuedToken(string AccessToken);

/// <summary>The issuer refused a token request, or answered it without a token.</summary>
public sealed class IssuerRefusedException : Exception
{
    public IssuerRefusedException()
    {
    }

    public IssuerRefusedException(string message)
        : base(message)
    {
    }

    public IssuerRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The issuer gave no answer — it could not be reached, or it failed. That is not a «no»: nothing was refused.</summary>
public sealed class IssuerUnavailableException : Exception
{
    public IssuerUnavailableException()
    {
    }

    public IssuerUnavailableException(string message)
        : base(message)
    {
    }

    public IssuerUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
