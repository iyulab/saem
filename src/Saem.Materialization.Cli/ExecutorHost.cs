using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Saem.Materialization.Cli;

/// <summary>
/// The executor kept running: one group's passes and checks, asked for over HTTP by the administration
/// admin API, which holds no key to the group's store and no account at its sources. A caller is whoever presents one of
/// the executor's secrets; who it says it asks for (<c>requestedBy</c>) is the admin API's word, recorded and not checked.
/// </summary>
internal static class ExecutorHost
{
    /// <summary>How large a request may be: it names a kind and a person, nothing more.</summary>
    private const int MaxRequestBytes = 4096;

    private const int MaxRequestedByLength = 256;

    /// <summary>Where the executor answers that it is up, without a secret.</summary>
    public const string HealthPath = "/health";

    /// <summary>The executor, built and not yet started.</summary>
    /// <param name="listen">The address to serve on.</param>
    /// <param name="secrets">The bearer secrets a caller may present; there are at most two, so one is replaced without refusing callers.</param>
    /// <param name="kinds">The kinds of job it does, by the name a request gives.</param>
    /// <param name="jobsPath">A file the jobs are kept in besides memory, for the executor that starts after this one; none keeps them in memory only.</param>
    /// <param name="questions">The questions it puts to people, one at a time, beside its jobs; none serves none.</param>
    public static WebApplication Build(
        Uri listen, IReadOnlyList<string> secrets, IReadOnlyDictionary<string, JobWork> kinds, TimeProvider? time = null, string? jobsPath = null, ExecutorQuestions? questions = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(listen.GetLeftPart(UriPartial.Authority));
        // Each request is not worth a line: what is worth one is a job that fails or the host that stops.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        var app = builder.Build();
        var store = new JobStore(time ?? TimeProvider.System, app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Saem.Executor"), path: jobsPath);
        var stopped = app.Lifetime.ApplicationStopping;
        // A job still writing when the executor is told to stop is asked to stop, and given time to leave the store consistent.
        stopped.Register(() => store.DrainAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult());
        var digests = secrets.Select(s => SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToArray();

        app.Use(async (http, next) =>
        {
            // A container orchestrator's probe carries no secret and learns nothing but that the host is up.
            if (http.Request.Path == HealthPath && HttpMethods.IsGet(http.Request.Method))
            {
                http.Response.StatusCode = StatusCodes.Status200OK;
                return;
            }

            if (!Presents(http.Request, digests))
            {
                http.Response.Headers.WWWAuthenticate = "Bearer";
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await next(http);
        });

        app.MapPost("/jobs", async (HttpContext http, CancellationToken aborted) =>
        {
            http.Features.GetRequiredFeature<IHttpMaxRequestBodySizeFeature>().MaxRequestBodySize = MaxRequestBytes;
            JobRequest? request;
            try
            {
                var body = await http.Request.ReadFromJsonAsync<JsonElement>(aborted);

                // A member nobody reads is a typo, a field of another version, or an attempt to be someone else (requestedby): it is
                // refused and named, never taken for «nothing said». Names are compared as written — the body is read by exactly these.
                if (Unread(body) is { } unread)
                {
                    return Results.BadRequest(new { error = $"{unread} is not read here; the members are: kind, requestedBy, arguments (identity, first, second, same — or, for an answer, answer)." });
                }

                request = body.Deserialize<JobRequest>(JsonSerializerOptions.Web);
            }
            catch (Exception e) when (e is JsonException or BadHttpRequestException or InvalidOperationException)
            {
                return Results.BadRequest(new { error = "The request is a JSON object with a kind and requestedBy." });
            }

            if (request?.Kind is not { Length: > 0 } kind || !kinds.TryGetValue(kind, out var work))
            {
                return Results.BadRequest(new { error = $"kind is one of: {string.Join(", ", kinds.Keys.Order(StringComparer.Ordinal))}." });
            }

            if (request.RequestedBy is not { Length: > 0 and <= MaxRequestedByLength } requestedBy || requestedBy.Any(char.IsControl))
            {
                return Results.BadRequest(new { error = $"requestedBy names who asked, in up to {MaxRequestedByLength} characters." });
            }

            if (!store.TryStart(kind, requestedBy, request.Arguments ?? new JobArguments(), work, stopped, out var job))
            {
                return Results.Json(new { error = "Another job is running.", running = job }, statusCode: StatusCodes.Status409Conflict);
            }

            return Results.Json(job, statusCode: StatusCodes.Status202Accepted);
        });
        app.MapGet("/jobs", () => store.Recent());
        app.MapGet("/jobs/{id}", (string id) => store.Get(id) is { } job ? Results.Json(job) : Results.NotFound());
        app.MapPost("/jobs/{id}/cancel", (string id) => store.Cancel(id) switch
        {
            null => Results.NotFound(),
            false => Results.Json(new { error = "The job is not running." }, statusCode: StatusCodes.Status409Conflict),
            true => Results.Accepted(),
        });

        // A question is a moment's read and write, not a job: a person answering does not wait for a pass, nor a pass for them.
        if (questions is not null)
        {
            var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Saem.Executor");
            app.MapPost("/questions/next", (HttpContext http, CancellationToken aborted) => QuestionAsync(http, log, ["requestedBy"], (person, _) => questions.NextAsync(person, aborted), aborted));
            app.MapPost("/questions/{id}/end", (string id, HttpContext http, CancellationToken aborted) =>
                QuestionAsync(http, log, ["requestedBy", "how"], (person, body) => questions.EndAsync(id, person, body.TryGetProperty("how", out var how) && how.ValueKind == JsonValueKind.String ? how.GetString() : null, aborted), aborted));
        }

        return app;
    }

    private static async Task<IResult> QuestionAsync(HttpContext http, ILogger log, string[] members, Func<string, JsonElement, Task<IResult>> serve, CancellationToken aborted)
    {
        http.Features.GetRequiredFeature<IHttpMaxRequestBodySizeFeature>().MaxRequestBodySize = MaxRequestBytes;
        JsonElement body;
        try
        {
            body = await http.Request.ReadFromJsonAsync<JsonElement>(aborted);
        }
        catch (Exception e) when (e is JsonException or BadHttpRequestException or InvalidOperationException)
        {
            return Results.BadRequest(new { error = "The request is a JSON object." });
        }

        if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Any(m => !members.Contains(m.Name, StringComparer.Ordinal)))
        {
            return Results.BadRequest(new { error = $"The request is a JSON object of: {string.Join(", ", members)}." });
        }

        if (!body.TryGetProperty("requestedBy", out var by) || by.ValueKind != JsonValueKind.String || by.GetString() is not { Length: > 0 and <= MaxRequestedByLength } person || person.Any(char.IsControl))
        {
            return Results.BadRequest(new { error = $"requestedBy names who asked, in up to {MaxRequestedByLength} characters." });
        }

        try
        {
            return await serve(person, body);
        }
        catch (Exception e) when (e is not OperationCanceledException || !aborted.IsCancellationRequested)
        {
            // What failed names the store or a file of the deployment: kept in the log.
            QuestionFailed(log, e);
            return Results.Json(new { error = "The question could not be served; the executor's log says why." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static readonly Action<ILogger, Exception?> QuestionFailed =
        LoggerMessage.Define(LogLevel.Error, new EventId(20, nameof(QuestionFailed)), "A question could not be served.");

    private static bool Presents(HttpRequest request, byte[][] digests)
    {
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(header["Bearer ".Length..].Trim()));
        var matches = false;

        // Every secret is compared, whichever matches first, so the time taken says nothing about which one is right.
        foreach (var digest in digests)
        {
            matches |= CryptographicOperations.FixedTimeEquals(presented, digest);
        }

        return matches;
    }

    private const int NameShown = 64;

    private static readonly string[] RequestMembers = ["kind", "requestedBy", "arguments"];

    private static readonly string[] ArgumentMembers = ["identity", "first", "second", "same", "answer"];

    /// <summary>The first member of a request (or of its arguments) that nobody reads, shortened to be shown.</summary>
    private static string? Unread(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var member in body.EnumerateObject())
        {
            if (!RequestMembers.Contains(member.Name, StringComparer.Ordinal))
            {
                return Shown(member.Name);
            }
        }

        if (body.TryGetProperty("arguments", out var arguments) && arguments.ValueKind == JsonValueKind.Object)
        {
            foreach (var member in arguments.EnumerateObject())
            {
                if (!ArgumentMembers.Contains(member.Name, StringComparer.Ordinal))
                {
                    return Shown(member.Name);
                }
            }
        }

        return null;

        static string Shown(string name) => name.Length > NameShown ? name[..NameShown] + "…" : name;
    }

    private sealed record JobRequest(string? Kind, string? RequestedBy, JobArguments? Arguments);
}
