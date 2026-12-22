using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Saem.Admin;

/// <summary>
/// Where a group's executor listens and the secret that lets the admin API ask it for work. The secret is a
/// credential to ask an executor, not to the group's store or its sources: those stay with the executor.
/// </summary>
public sealed class AdminExecutorOptions
{
    /// <summary>The executor's address, e.g. <c>https://executor.plant.example:8443/</c>.</summary>
    public string Address { get; set; } = "";

    /// <summary>One of the executor's secrets (<c>SAEM_EXECUTOR_SECRET</c> there).</summary>
    public string Secret { get; set; } = "";

    /// <summary>
    /// Whether the admin API may ask this executor over plain <c>http</c> though it is not on this machine. The secret travels in every
    /// request, so it goes in the clear only where the network between the two is one the deployment trusts — a container network on one
    /// host, say — and the setting says so.
    /// </summary>
    public bool AllowPlainHttp { get; set; }
}

/// <summary>The executors the admin API may ask, by the group each one serves (<c>Saem:Admin:Executors:&lt;group&gt;</c>).</summary>
public sealed class AdminExecutors : Dictionary<string, AdminExecutorOptions>
{
    /// <summary>The shortest secret an executor takes.</summary>
    public const int MinimumSecretLength = 24;

    public AdminExecutors()
        : base(StringComparer.OrdinalIgnoreCase)
    {
    }

    /// <summary>Why the settings cannot be used, or <see langword="null"/>.</summary>
    internal string? Problem() => this
        .Select(e => !Uri.TryCreate(e.Value.Address, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")
            ? $"Saem:Admin:Executors:{e.Key}:Address takes an http(s) address."
            : address.Scheme == "http" && !address.IsLoopback && !e.Value.AllowPlainHttp
                ? $"Saem:Admin:Executors:{e.Key}:Address is plain http to a host that is not this machine, and the secret goes with every request: use https, or set Saem:Admin:Executors:{e.Key}:AllowPlainHttp to true where the network between the admin API and the executor is trusted."
            : e.Value.Secret.Length < MinimumSecretLength ? $"Saem:Admin:Executors:{e.Key}:Secret must be at least {MinimumSecretLength} characters." : null)
        .FirstOrDefault(p => p is not null);
}

/// <summary>An executor's answer to the admin API: its status, and the JSON it sent, if any.</summary>
public sealed record ExecutorReply(int Status, JsonNode? Body);

/// <summary>The executor of a group could not be asked, or did not take the admin API's secret.</summary>
public sealed class ExecutorUnavailableException(string message) : Exception(message);

/// <summary>Asks the executor of a group for work.</summary>
public interface IAdminExecutors
{
    /// <summary>The groups the admin API has an executor for.</summary>
    IReadOnlyCollection<string> Groups { get; }

    /// <summary>One request to the executor of <paramref name="group"/>, under its <c>/jobs</c> surface.</summary>
    /// <exception cref="ExecutorUnavailableException">The executor did not answer, answered with something else, or refused the secret.</exception>
    Task<ExecutorReply> SendAsync(string group, HttpMethod method, string path, JsonNode? body, CancellationToken cancellationToken);
}

/// <summary>The executors over HTTP, each asked with its own bearer secret.</summary>
internal sealed class HttpAdminExecutors(IHttpClientFactory clients, IOptions<AdminExecutors> executors) : IAdminExecutors
{
    /// <summary>How long an executor has to answer: a request names a job and returns at once, so a long wait is a fault.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    public IReadOnlyCollection<string> Groups => executors.Value.Keys;

    public async Task<ExecutorReply> SendAsync(string group, HttpMethod method, string path, JsonNode? body, CancellationToken cancellationToken)
    {
        var executor = executors.Value.TryGetValue(group, out var found) ? found : throw new ArgumentException($"No executor is set for group '{group}'.", nameof(group));
        using var request = new HttpRequestMessage(method, new Uri(new Uri(executor.Address.EndsWith('/') ? executor.Address : executor.Address + "/"), path));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", executor.Secret);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
        }

        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(Patience);
        try
        {
            using var http = clients.CreateClient(nameof(HttpAdminExecutors));
            using var response = await http.SendAsync(request, patience.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new ExecutorUnavailableException($"The executor for group '{group}' refused the admin API's secret; check Saem:Admin:Executors:{group}:Secret.");
            }

            var text = await response.Content.ReadAsStringAsync(patience.Token).ConfigureAwait(false);
            return new ExecutorReply((int)response.StatusCode, string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text));
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new ExecutorUnavailableException($"The executor for group '{group}' did not answer.");
        }
    }
}

/// <summary>
/// What a builder may ask a group's executor for, through the admin API: the admin API checks the
/// request, names the caller as who asked, and gives the answer back. It holds no key to the group's store and reads no
/// source — the executor, which does, is the group's.
/// </summary>
internal static partial class ExecutorsApi
{
    /// <summary>The kinds of job an executor does, as a request names them.</summary>
    internal static readonly string[] Kinds = ["verify", "check", "candidates", "status", "pass", "changed-pass", "fit", "judge", "answer"];

    /// <summary>What an answer may say of a pair.</summary>
    private static readonly string[] Answers = ["same", "different", "cannotTell"];

    /// <summary>The members a job request is read by: who asked is the caller, never a member of it.</summary>
    private static readonly string[] RequestMembers = ["kind", "arguments"];

    private const int MaxArgumentLength = 2048;

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex JobId();

    public static void Map(RouteGroupBuilder api)
    {
        var executors = api.MapGroup("/executors").RequireAuthorization(AdminRoles.Builder);

        executors.MapGet("", (IAdminExecutors known) => TypedResults.Ok(known.Groups.Order(StringComparer.OrdinalIgnoreCase).Select(g => new { group = g })));

        executors.MapGet("/{group}/jobs", (string group, IAdminExecutors known, CancellationToken ct) =>
            Relay(known, group, HttpMethod.Get, "jobs", null, ct));

        executors.MapGet("/{group}/jobs/{id}", (string group, string id, IAdminExecutors known, CancellationToken ct) =>
            JobId().IsMatch(id) ? Relay(known, group, HttpMethod.Get, $"jobs/{id}", null, ct) : Task.FromResult<IResult>(NotFound("job")));

        executors.MapPost("/{group}/jobs/{id}/cancel", (string group, string id, IAdminExecutors known, CancellationToken ct) =>
            JobId().IsMatch(id) ? Relay(known, group, HttpMethod.Post, $"jobs/{id}/cancel", null, ct) : Task.FromResult<IResult>(NotFound("job")));

        executors.MapPost("/{group}/jobs", async (string group, ClaimsPrincipal user, IAdminExecutors known, JsonElement request, CancellationToken ct) =>
        {
            if (user.FindFirstValue("sub") is not { Length: > 0 } subject)
            {
                return TypedResults.Problem(title: "The token names no one.", detail: "A job is asked in the name of the person asking, and the token has no subject.", statusCode: StatusCodes.Status403Forbidden);
            }

            return Ask(request, subject) switch
            {
                (null, var problem) => TypedResults.Problem(title: "The job is refused.", detail: problem, statusCode: StatusCodes.Status400BadRequest),
                (var body, _) => await Relay(known, group, HttpMethod.Post, "jobs", body, ct),
            };
        });
    }

    /// <summary>The request to the executor for what a builder asked — or why it cannot be asked.</summary>
    internal static (JsonObject? Body, string? Problem) Ask(JsonElement request, string subject)
    {
        if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("kind", out var kindElement) || kindElement.ValueKind != JsonValueKind.String
            || kindElement.GetString() is not { } kind || !Kinds.Contains(kind, StringComparer.Ordinal))
        {
            return (null, $"kind is one of: {string.Join(", ", Kinds)}.");
        }

        if (AdminBody.Unknown(request, RequestMembers) is { } unread)
        {
            return (null, AdminBody.Refusal(unread, RequestMembers));
        }

        var given = request.TryGetProperty("arguments", out var arguments) && arguments.ValueKind == JsonValueKind.Object ? arguments : default;
        var taken = kind switch
        {
            "fit" => [("identity", true)],
            "judge" or "answer" => [("identity", true), ("first", true), ("second", true)],
            _ => Array.Empty<(string, bool)>(),
        };
        string[] argumentMembers = kind switch
        {
            "judge" => [.. taken.Select(t => t.Item1), "same"],
            "answer" => [.. taken.Select(t => t.Item1), "answer"],
            _ => [.. taken.Select(t => t.Item1)],
        };
        if (AdminBody.Unknown(given, argumentMembers) is { } unreadArgument)
        {
            return (null, AdminBody.Refusal(unreadArgument, argumentMembers));
        }

        var kept = new JsonObject();
        foreach (var (name, needed) in taken)
        {
            var value = given.ValueKind == JsonValueKind.Object && given.TryGetProperty(name, out var found) && found.ValueKind == JsonValueKind.String ? found.GetString() : null;
            if (string.IsNullOrWhiteSpace(value) || value.Length > MaxArgumentLength)
            {
                return needed ? (null, $"{kind} needs {name}, in up to {MaxArgumentLength} characters.") : (null, null);
            }

            kept[name] = value;
        }

        if (kind == "judge")
        {
            if (given.ValueKind != JsonValueKind.Object || !given.TryGetProperty("same", out var same) || same.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return (null, "judge needs same: true when the pair is one thing, false when it is two.");
            }

            kept["same"] = same.GetBoolean();
        }

        if (kind == "answer")
        {
            if (given.ValueKind != JsonValueKind.Object || !given.TryGetProperty("answer", out var said) || said.ValueKind != JsonValueKind.String || !Answers.Contains(said.GetString(), StringComparer.Ordinal))
            {
                return (null, $"answer needs answer, one of: {string.Join(", ", Answers)}.");
            }

            kept["answer"] = said.GetString();
        }

        return (new JsonObject { ["kind"] = kind, ["requestedBy"] = subject, ["arguments"] = kept }, null);
    }

    private static async Task<IResult> Relay(IAdminExecutors known, string group, HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        if (!known.Groups.Contains(group, StringComparer.OrdinalIgnoreCase))
        {
            return NotFound("executor");
        }

        try
        {
            var reply = await known.SendAsync(group, method, path, body, ct);
            return reply.Status switch
            {
                >= 200 and < 300 or 400 or 409 => Json(reply.Status, Shape(reply.Body)),
                404 => NotFound("job"),
                _ => TypedResults.Problem(title: "The executor could not do that.", detail: $"The executor for group '{group}' answered {reply.Status}.", statusCode: StatusCodes.Status502BadGateway),
            };
        }
        catch (ExecutorUnavailableException e)
        {
            return TypedResults.Problem(title: "The executor could not be asked.", detail: e.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static IResult Json(int status, JsonNode? body) =>
        body is null ? Results.StatusCode(status) : Results.Text(body.ToJsonString(), "application/json", statusCode: status);

    private static Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult NotFound(string what) => TypedResults.Problem(title: $"No such {what}.", statusCode: StatusCodes.Status404NotFound);

    /// <summary>
    /// A job as a builder sees it. A check's lines and report cite the records that broke a declaration, which the group's
    /// account read and the builder may not be able to read at the source — they are cut as they are from the report file
    /// the admin API shows (saem constitution §2), and the report is JSON, not a string holding JSON. The lines are not passed
    /// on as printed; they are made again from the report without its records (<see cref="CheckLines"/>), so a check still
    /// says what it found, and <c>outputWithheld</c> says the lines are not the executor's own.
    /// </summary>
    internal static JsonNode? Shape(JsonNode? reply)
    {
        switch (reply)
        {
            case JsonArray jobs:
                return new JsonArray([.. jobs.Select(Shape)]);
            case JsonObject job:
                var shown = (JsonObject)job.DeepClone();
                if (shown["running"] is JsonObject running)
                {
                    shown["running"] = Shape(running);
                }

                if (shown["report"] is JsonValue text && text.TryGetValue<string>(out var report))
                {
                    try
                    {
                        shown["report"] = JsonNode.Parse(report) is JsonObject parsed ? OverviewApi.WithoutRecords(parsed) : null;
                    }
                    catch (JsonException)
                    {
                        shown["report"] = null;
                    }
                }

                if (shown["kind"] is JsonValue kind && kind.TryGetValue<string>(out var named) && named == "check")
                {
                    shown["output"] = CheckLines(shown["report"] as JsonObject);
                    shown["outputWithheld"] = true;
                }

                return shown;
            default:
                return reply;
        }
    }

    /// <summary>
    /// What a check found, as its command prints it and without the records each line cites: one line a finding — whether it
    /// holds, what it is about, its kind and what was found, with how many rows a violation is about — then how many do not
    /// hold. Made from the report, never from the executor's lines, so no key a line cited can come through; empty when
    /// there is no report to make them from.
    /// </summary>
    internal static string CheckLines(JsonObject? report)
    {
        if (report?["findings"] is not JsonArray findings)
        {
            return "";
        }

        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        var lines = new System.Text.StringBuilder();
        var violations = 0;
        foreach (var finding in findings.OfType<JsonObject>())
        {
            var violation = finding["violation"] is JsonValue flag && flag.TryGetValue<bool>(out var isViolation) && isViolation;
            violations += violation ? 1 : 0;
            var subject = Text(finding["relation"]) is { } relation ? $"{Text(finding["type"])}.{relation}" : Text(finding["type"]);
            var count = violation && finding["count"] is JsonValue counted && counted.TryGetValue<int>(out var rows) ? $" ({rows})" : "";
            lines.Append(violation ? "  FAIL " : "  ok   ").Append(subject).Append(" [").Append(Text(finding["kind"])).Append("] ").Append(Text(finding["what"])).Append(count).Append('\n');
        }

        lines.Append(violations == 0
            ? "Every declaration holds for the rows the group's account reads."
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{violations} declaration finding(s) do not hold for the rows the group's account reads.")).Append('\n');
        return lines.ToString();
    }
}
