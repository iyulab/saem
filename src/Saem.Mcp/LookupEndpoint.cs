using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Saem.Contracts;

namespace Saem.Mcp;

/// <summary>
/// <c>POST /lookup</c>: the lookup of the MCP tool for an application that already knows what it asks — a screen that shows what one record
/// leads to has its start, path and fields fixed, and no model to pick them. The body is a <see cref="LookupCall"/> and the answer a
/// <see cref="LookupAnswer"/>; a refusal is an answer, and a lookup that has none is an HTTP error with a <see cref="LookupFailed"/> body.
/// </summary>
internal sealed class LookupEndpoint(LookupRunner runner)
{
    private const int MaxRequestBytes = 64 * 1024;

    // Letters stand as they are in any script: as escapes, a Korean text is twice its size on the wire.
    private static readonly ContractJson Wire = new(new JsonSerializerOptions(ContractJson.Default.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    public async Task HandleAsync(HttpContext http)
    {
        var person = Person.From(http.User);
        var token = PresentedToken.FromAuthorization(http.Request.Headers.Authorization);
        var (answer, _, failed) = await runner.RunAsync(
            await ArgumentsAsync(http).ConfigureAwait(false), person, token, over: "http", static () => InteractionLog.Source.StartActivity("lookup"), http.RequestAborted).ConfigureAwait(false);

        // One person's view, as of now: not for a cache to hand to the next.
        http.Response.Headers.CacheControl = "no-store";
        if (answer is not null)
        {
            await http.Response.WriteAsJsonAsync(answer, Wire.LookupAnswer, cancellationToken: http.RequestAborted).ConfigureAwait(false);
            return;
        }

        http.Response.StatusCode = person is null || token is null ? StatusCodes.Status403Forbidden : Status(failed!.Reason);
        await http.Response.WriteAsJsonAsync(failed!, Wire.LookupFailed, cancellationToken: http.RequestAborted).ConfigureAwait(false);
    }

    private static int Status(LookupFailure reason) => reason switch
    {
        LookupFailure.Invalid => StatusCodes.Status400BadRequest,
        LookupFailure.TooBroad or LookupFailure.AmbiguousKey => StatusCodes.Status422UnprocessableEntity,
        LookupFailure.Unavailable => StatusCodes.Status503ServiceUnavailable,
        LookupFailure.Deadline => StatusCodes.Status504GatewayTimeout,
        LookupFailure.Source or LookupFailure.MaterializedRelations => StatusCodes.Status502BadGateway,
        _ => StatusCodes.Status500InternalServerError,
    };

    /// <summary>The members of the body, or null when it is no JSON object: the run then says, and records, that it is not a lookup.</summary>
    private static async Task<IDictionary<string, JsonElement>?> ArgumentsAsync(HttpContext http)
    {
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = MaxRequestBytes;
        }

        try
        {
            using var body = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted).ConfigureAwait(false);
            if (body.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var member in body.RootElement.EnumerateObject())
            {
                members[member.Name] = member.Value.Clone();
            }

            return members;
        }
        catch (Exception e) when (e is JsonException or BadHttpRequestException)
        {
            return null;
        }
    }
}
