using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Saem.Ontology;

namespace Saem.Admin;

/// <summary>
/// A builder writes the draft through the API: the declarations the draft file holds, replacing the draft the builder
/// read, if and only if it is still that draft — the same optimistic lock the review and the confirmation take on the
/// draft version. Writing a draft puts nothing in force: the draft is shown against the catalog in force and confirmed
/// as before.
/// </summary>
internal static class CatalogDraftApi
{
    /// <summary>The members a draft write is read by.</summary>
    private static readonly string[] WriteMembers = ["draft", "declarations"];

    public static void Map(RouteGroupBuilder api)
    {
        api.MapPut("/catalog/draft", async Task<IResult> (IOptions<AdminCatalogOptions> options, JsonElement request, CancellationToken ct) =>
        {
            if (AdminBody.Unknown(request, WriteMembers) is { } unread)
            {
                return TypedResults.Problem(title: "The draft is not written.", detail: AdminBody.Refusal(unread, WriteMembers), statusCode: StatusCodes.Status400BadRequest);
            }

            if (Read(request) is not { } ask)
            {
                return TypedResults.Problem(
                    title: "The draft is not written.",
                    detail: "Send draft, the draft version the builder read (null when there was no draft, or one that could not be read), and declarations, the array of declarations the draft is to hold.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (options.Value.Draft.Length == 0)
            {
                return TypedResults.Problem(
                    title: "No draft is set.",
                    detail: "Saem:Admin:Draft names the draft file and Saem:Admin:Confirmations the file each confirmation is recorded in.",
                    statusCode: StatusCodes.Status404NotFound);
            }

            IReadOnlyList<Declaration> declarations;
            Ontology.Ontology written;
            try
            {
                declarations = ask.Declarations.Deserialize(OntologyJson.Default.IReadOnlyListDeclaration)
                    ?? throw new OntologyDeclarationException("The declarations are null, not an array of declarations.");
                written = Ontology.Ontology.Create(declarations);
            }
            catch (Exception e) when (e is JsonException or NotSupportedException)
            {
                return Unreadable(e.Message);
            }
            catch (OntologyDeclarationException e)
            {
                return Unreadable(string.Join(" ", e.Problems));
            }

            await CatalogConfirmApi.OneAtATime.WaitAsync(ct);
            try
            {
                var held = await VersionHeldAsync(options.Value.Draft, ct);
                if (!string.Equals(held, ask.Draft, StringComparison.Ordinal))
                {
                    return TypedResults.Problem(
                        title: "The draft is not written.",
                        detail: held is null
                            ? $"There is no draft to replace, not {ask.Draft}: send draft: null to write the first one."
                            : $"The draft is {held}, not {ask.Draft ?? "absent"}: it was written since you read it. Read it again before writing it.",
                        statusCode: StatusCodes.Status409Conflict,
                        extensions: new Dictionary<string, object?> { ["code"] = "stale-draft" });
                }

                await CatalogConfirmApi.ReplaceAsync(options.Value.Draft, Encoding.UTF8.GetBytes(OntologyFile.ToIndentedJson(declarations)), ct);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return TypedResults.Problem(
                    title: "The draft could not be written.",
                    detail: $"The admin API must be able to read and write the draft file: {e.Message}",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
            finally
            {
                CatalogConfirmApi.OneAtATime.Release();
            }

            return TypedResults.Ok(new CatalogDraftWritten(written.Version));
        }).RequireAuthorization(AdminRoles.Builder);
    }

    /// <summary>
    /// The version of the draft the file holds, or <see langword="null"/> when there is none to compare: no file, or one
    /// whose declarations cannot be read — a builder replaces that one by saying they found none.
    /// </summary>
    private static async Task<string?> VersionHeldAsync(string path, CancellationToken ct)
    {
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, ct);
        }
        catch (FileNotFoundException)
        {
            return null;
        }

        try
        {
            var declarations = JsonSerializer.Deserialize(bytes, OntologyJson.Default.IReadOnlyListDeclaration);
            return declarations is null ? null : Ontology.Ontology.Create(declarations).Version;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or OntologyDeclarationException)
        {
            return null;
        }
    }

    private static Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult Unreadable(string detail) => TypedResults.Problem(
        title: "The draft is not written.",
        detail: detail,
        statusCode: StatusCodes.Status422UnprocessableEntity,
        extensions: new Dictionary<string, object?> { ["code"] = "unreadable-draft" });

    private static WriteAsk? Read(JsonElement request) =>
        request.ValueKind == JsonValueKind.Object
        && request.TryGetProperty("draft", out var d) && (d.ValueKind == JsonValueKind.Null || (d.ValueKind == JsonValueKind.String && d.GetString() is { Length: > 0 }))
        && request.TryGetProperty("declarations", out var declarations) && declarations.ValueKind == JsonValueKind.Array
            ? new WriteAsk(d.ValueKind == JsonValueKind.Null ? null : d.GetString(), declarations)
            : null;

    private sealed record WriteAsk(string? Draft, JsonElement Declarations);
}

/// <summary>The draft a write left: its version, the <c>draft</c> a review, a confirmation or the next write names.</summary>
public sealed record CatalogDraftWritten(string Draft);
