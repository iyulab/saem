using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Saem.Admin;

/// <summary>
/// The questions put to people, one at a time: are these two records one thing? Anyone may be asked — no role is needed —
/// but only of a group their token names, and only about two records the MCP server shows them, asked as them. An answer
/// settles nothing; a builder's judgment does. What a question says is the two records' names: not what the rule made of
/// the pair, not what others said, not why it was asked — a person who saw that would follow it — and not that one was
/// withheld because they may not see it.
/// </summary>
internal static partial class QuestionsApi
{
    /// <summary>What a person may say.</summary>
    private static readonly string[] Answers = ["same", "different", "cannotTell", "skip"];

    private static readonly string[] AnswerMembers = ["answer"];

    /// <summary>How many questions about records a person may not see are passed over before the request says there is none for now.</summary>
    private const int MostPassedOver = 10;

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex QuestionId();

    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/questions/{group}/next", async (string group, HttpContext http, ClaimsPrincipal user, IAdminExecutors executors, IAdminLookups lookups, CancellationToken ct) =>
            await AsMemberAsync(group, user, executors, person => NextAsync(group, person, SaemAdmin.PresentedBearer(http.Request) ?? "", executors, lookups, ct)));

        api.MapPost("/questions/{group}/{id}/answer", async (string group, string id, ClaimsPrincipal user, IAdminExecutors executors, JsonElement request, CancellationToken ct) =>
            await AsMemberAsync(group, user, executors, async person =>
            {
                if (!QuestionId().IsMatch(id))
                {
                    return NoSuchQuestion();
                }

                if (AdminBody.Unknown(request, AnswerMembers) is { } unread)
                {
                    return Refused(AdminBody.Refusal(unread, AnswerMembers));
                }

                if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("answer", out var said) || said.ValueKind != JsonValueKind.String || !Answers.Contains(said.GetString(), StringComparer.Ordinal))
                {
                    return Refused($"answer is one of: {string.Join(", ", Answers)}.");
                }

                var reply = await EndAsync(executors, group, id, person, said.GetString()!, ct);
                return reply.Status switch
                {
                    200 => TypedResults.NoContent(),
                    404 => NoSuchQuestion(),
                    409 => TypedResults.Problem(title: "The question has ended.", detail: "It was answered or passed over already.", statusCode: StatusCodes.Status409Conflict),
                    _ => NotServed(group, reply.Status),
                };
            }));
    }

    /// <summary>Runs <paramref name="serve"/> for a person whose token names the group, where the admin API has its executor; anyone else is told the same of a group that is not theirs and of one that is not there.</summary>
    private static async Task<IResult> AsMemberAsync(string group, ClaimsPrincipal user, IAdminExecutors executors, Func<string, Task<IResult>> serve)
    {
        if (user.FindFirstValue("sub") is not { Length: > 0 } person
            || !user.FindAll("groups").Any(g => string.Equals(g.Value, group, StringComparison.Ordinal))
            || !executors.Groups.Contains(group, StringComparer.OrdinalIgnoreCase))
        {
            return TypedResults.Problem(title: "No questions for you there.", detail: "Questions are asked of the people whose token names the group they are about.", statusCode: StatusCodes.Status403Forbidden);
        }

        try
        {
            return await serve(person);
        }
        catch (ExecutorUnavailableException e)
        {
            return TypedResults.Problem(title: "The executor could not be asked.", detail: e.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static async Task<IResult> NextAsync(string group, string person, string token, IAdminExecutors executors, IAdminLookups lookups, CancellationToken ct)
    {
        for (var passedOver = 0; passedOver < MostPassedOver; passedOver++)
        {
            var reply = await executors.SendAsync(group, HttpMethod.Post, "questions/next", new JsonObject { ["requestedBy"] = person }, ct);
            if (reply.Status != 200)
            {
                return NotServed(group, reply.Status);
            }

            if (reply.Body?["question"] is not JsonObject question)
            {
                break;
            }

            var id = question["id"]!.GetValue<string>();
            var records = question["records"]!.AsArray();
            bool visible;
            try
            {
                visible = await VisibleAsync(lookups, token, records[0]!, ct) && await VisibleAsync(lookups, token, records[1]!, ct);
            }
            catch (LookupUnavailableException e)
            {
                // Reached and unable to answer, the server may answer for another pair, so this one is laid by; not reached, the question waits.
                if (e.Reached)
                {
                    await EndAsync(executors, group, id, person, "unread", ct);
                }

                return TypedResults.Problem(title: "The lookup could not be asked.", detail: e.Message, statusCode: StatusCodes.Status502BadGateway);
            }

            if (visible)
            {
                return Asked(new JsonObject
                {
                    ["id"] = id,
                    ["kind"] = "sameThing",
                    ["identity"] = question["identity"]!.DeepClone(),
                    ["records"] = records.DeepClone(),
                    ["answers"] = new JsonArray([.. Answers.Select(a => (JsonNode)a)]),
                });
            }

            await EndAsync(executors, group, id, person, "unseen", ct);
        }

        return Asked(null);
    }

    /// <summary>Whether the MCP server answers the person about the record: read as they would, by the fields the identity compares.</summary>
    private static async Task<bool> VisibleAsync(IAdminLookups lookups, string token, JsonNode record, CancellationToken ct)
    {
        var call = new JsonObject
        {
            ["start"] = new JsonObject { ["type"] = record["type"]!.DeepClone(), ["key"] = record["key"]!.DeepClone() },
            ["path"] = new JsonArray(),
            ["read"] = record["compared"]!.DeepClone(),
        };
        var answer = await lookups.LookupAsync(token, JsonSerializer.SerializeToElement(call), ct);
        return answer.TryGetProperty("kind", out var kind) && kind.GetString() == "answered";
    }

    private static Task<ExecutorReply> EndAsync(IAdminExecutors executors, string group, string id, string person, string how, CancellationToken ct) =>
        executors.SendAsync(group, HttpMethod.Post, $"questions/{id}/end", new JsonObject { ["requestedBy"] = person, ["how"] = how }, ct);

    private static IResult Asked(JsonNode? question) => Results.Text(new JsonObject { ["question"] = question }.ToJsonString(), "application/json");

    private static ProblemHttpResult NotServed(string group, int status) =>
        TypedResults.Problem(title: "The executor could not do that.", detail: $"The executor for group '{group}' answered {status}.", statusCode: StatusCodes.Status502BadGateway);

    private static ProblemHttpResult NoSuchQuestion() => TypedResults.Problem(title: "No such question.", detail: "You were asked no question by that id.", statusCode: StatusCodes.Status404NotFound);

    private static ProblemHttpResult Refused(string why) => TypedResults.Problem(title: "The answer is refused.", detail: why, statusCode: StatusCodes.Status400BadRequest);
}
