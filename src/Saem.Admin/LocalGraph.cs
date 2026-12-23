using System.Text.Json;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Client;

namespace Saem.Admin;

/// <summary>
/// How the admin API asks the MCP server as the person looking: the server's address, the audience its
/// tokens must name, and whether the admin API names itself the actor. The exchange goes to the issuer's token endpoint
/// (<see cref="AdminIssuer"/>).
/// </summary>
public sealed class AdminLookupOptions
{
    /// <summary>The MCP server's Streamable HTTP endpoint.</summary>
    public string McpEndpoint { get; set; } = "";

    /// <summary>The audience the MCP server accepts; the person's token is exchanged for one naming it.</summary>
    public string McpAudience { get; set; } = "saem";

    /// <summary>
    /// Whether the admin API presents itself as the actor in the exchange (RFC 8693 delegation: its own client-credentials
    /// token as <c>actor_token</c>), so the token the MCP server receives names the admin API in <c>act</c> and the
    /// server's record of the lookup says the person asked through the admin API. Off only for an issuer that refuses
    /// actor tokens — the lookup is then recorded as the person's own.
    /// </summary>
    public bool PresentActor { get; set; } = true;
}

/// <summary>Runs one lookup as the person whose admin API token is presented, and gives back the answer as the contract has it.</summary>
public interface IAdminLookups
{
    /// <summary>The MCP server's answer to <paramref name="arguments"/> — the lookup tool's — asked as the token's person.</summary>
    Task<JsonElement> LookupAsync(string presentedToken, JsonElement arguments, CancellationToken cancellationToken);
}

/// <summary>
/// A lookup through the MCP server: the admin API's token is exchanged for one meant for the server (RFC 8693) — the
/// admin API's own token is never sent on, so the server never accepts a token not meant for it — with the
/// admin API as the actor, and the server's one tool is called with it. The admin API reads no source itself: what the person sees is what the server
/// answers that person, partition reports and refusals included.
/// </summary>
internal sealed class McpAdminLookups(AdminIssuer issuer, IOptions<AdminLookupOptions> options, Func<Uri, string, JsonElement, CancellationToken, Task<JsonElement>>? call = null)
    : IAdminLookups
{
    private const string GrantType = "urn:ietf:params:oauth:grant-type:token-exchange";
    private const string AccessTokenType = "urn:ietf:params:oauth:token-type:access_token";

    private readonly Func<Uri, string, JsonElement, CancellationToken, Task<JsonElement>> _call = call ?? CallToolAsync;

    public async Task<JsonElement> LookupAsync(string presentedToken, JsonElement arguments, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(presentedToken);
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.McpEndpoint))
        {
            // An install that never named the server: say so, rather than let `new Uri("")` end the request as a server error.
            throw new LookupUnavailableException("The MCP server is not configured for the admin API (Saem:Admin:Lookup:McpEndpoint).");
        }

        string exchanged;
        try
        {
            var actor = settings.PresentActor
                ? (await issuer.TokenAsync(new Dictionary<string, string> { ["grant_type"] = "client_credentials" }, cancellationToken).ConfigureAwait(false)).AccessToken
                : null;
            exchanged = (await issuer.TokenAsync(Exchange(settings, presentedToken, actor), cancellationToken).ConfigureAwait(false)).AccessToken;
        }
        catch (Exception e) when (e is IssuerRefusedException or IssuerUnavailableException)
        {
            throw new LookupUnavailableException(e.Message, e);
        }

        try
        {
            return await _call(new Uri(settings.McpEndpoint), exchanged, arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or McpException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // What the transport said names where the MCP server was looked for: the inner exception keeps it, the browser does not see it.
            throw new LookupUnavailableException("The MCP server could not be reached.", e);
        }
    }

    private static Dictionary<string, string> Exchange(AdminLookupOptions settings, string presentedToken, string? actor)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = GrantType,
            ["subject_token"] = presentedToken,
            ["subject_token_type"] = AccessTokenType,
            ["requested_token_type"] = AccessTokenType,
            ["audience"] = settings.McpAudience,
        };
        if (actor is not null)
        {
            form["actor_token"] = actor;
            form["actor_token_type"] = AccessTokenType;
        }

        return form;
    }

    private static async Task<JsonElement> CallToolAsync(Uri endpoint, string token, JsonElement call, CancellationToken cancellationToken)
    {
        await using var client = await McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = endpoint,
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token },
            }),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var arguments = call.Deserialize<Dictionary<string, object?>>() ?? [];
        var result = await client.CallToolAsync("lookup", arguments, cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.StructuredContent is { } structured
            ? structured
            : throw new LookupUnavailableException(result.IsError == true ? "The MCP server could not answer the lookup." : "The MCP server answered without the contract's content.") { Reached = true };
    }
}

/// <summary>The lookup could not be asked — the exchange was refused, or the MCP server gave no answer.</summary>
public sealed class LookupUnavailableException : Exception
{
    /// <summary>Whether the MCP server was reached and could not answer this lookup — another may still be answered.</summary>
    public bool Reached { get; init; }

    public LookupUnavailableException()
    {
    }

    public LookupUnavailableException(string message)
        : base(message)
    {
    }

    public LookupUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
