using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging.Abstractions;
using Saem.Materialization.Cli;
using Xunit;

namespace Saem.Materialization.Tests;

/// <summary>
/// The executor kept running asks nothing of a caller but one of its secrets, does one job at a time, and
/// tells a caller what a job printed and how it ended.
/// </summary>
public sealed class ExecutorHostTests : IAsyncLifetime
{
    private const string Secret = "first-secret-of-at-least-24-chars";
    private const string Next = "next-secret-of-at-least-24-chars!";

    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async ValueTask InitializeAsync()
    {
        var kinds = new Dictionary<string, JobWork>(StringComparer.Ordinal)
        {
            ["echo"] = async (_, output, cancellationToken) =>
            {
                await output.WriteLineAsync("first line", cancellationToken);
                await output.WriteLineAsync("second line", cancellationToken);
                return new JobOutcome(true, """{"findings":[]}""");
            },
            ["wait"] = async (_, output, cancellationToken) =>
            {
                await output.WriteLineAsync("waiting", cancellationToken);
                await _release.Task.WaitAsync(cancellationToken);
                return new JobOutcome(true);
            },
            ["refuse"] = (_, _, _) => Task.FromResult(new JobOutcome(false)),
            ["misuse"] = (_, _, _) => throw new MaterializeUsageException("--sources is required."),
            ["crash"] = (_, _, _) => throw new ArithmeticException("a detail the caller is not told"),
            // What a client whose time ran out throws: nobody cancelled, the service asked just did not answer.
            ["unanswered"] = (_, _, _) => throw new TaskCanceledException("The request was canceled due to the configured timeout elapsing.", new TimeoutException()),
        };
        _app = ExecutorHost.Build(new Uri("http://127.0.0.1:0"), [Secret, Next], kinds);
        await _app.StartAsync(TestContext.Current.CancellationToken);
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First() + "/") };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Secret);
    }

    public async ValueTask DisposeAsync()
    {
        _release.TrySetResult();
        _http.Dispose();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task The_health_probe_answers_without_a_secret_and_nothing_else_does()
    {
        using var bare = new HttpClient { BaseAddress = _http.BaseAddress };

        using var health = await bare.GetAsync(ExecutorHost.HealthPath.TrimStart('/'), TestContext.Current.CancellationToken);
        using var jobs = await bare.GetAsync("jobs", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal("", await health.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.Unauthorized, jobs.StatusCode);
    }

    [Fact]
    public async Task A_caller_without_one_of_the_secrets_is_refused()
    {
        using var bare = new HttpClient { BaseAddress = _http.BaseAddress };
        foreach (var header in new AuthenticationHeaderValue?[] { null, new("Bearer", "not-the-secret"), new("Basic", Secret) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "jobs") { Headers = { Authorization = header } };
            using var response = await bare.SendAsync(request, TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Contains("Bearer", response.Headers.WwwAuthenticate.ToString());
        }
    }

    [Fact]
    public async Task Either_of_two_secrets_asks_for_work()
    {
        using var bare = new HttpClient { BaseAddress = _http.BaseAddress };
        using var request = new HttpRequestMessage(HttpMethod.Get, "jobs") { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", Next) } };
        using var response = await bare.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_job_runs_and_says_what_it_printed_how_it_ended_and_who_asked()
    {
        var accepted = await Post("echo", "person-1", identity: "same-person");
        Assert.Equal(HttpStatusCode.Accepted, accepted.Status);

        var job = await Finished(accepted.Id);

        Assert.Equal("succeeded", job.GetProperty("state").GetString());
        Assert.Equal(0, job.GetProperty("exitCode").GetInt32());
        Assert.Equal("first line\nsecond line\n", job.GetProperty("output").GetString()!.ReplaceLineEndings("\n"));
        Assert.Equal("person-1", job.GetProperty("requestedBy").GetString());
        Assert.Equal("same-person", job.GetProperty("arguments").GetProperty("identity").GetString());
        Assert.Equal("echo", job.GetProperty("kind").GetString());
        Assert.Equal("""{"findings":[]}""", job.GetProperty("report").GetString());
        Assert.NotEqual(JsonValueKind.Null, job.GetProperty("finishedAt").ValueKind);
    }

    [Fact]
    public async Task A_second_job_while_one_runs_is_refused_naming_the_one_in_the_way()
    {
        var first = await Post("wait", "person-1");
        var second = await Post("echo", "person-2");

        Assert.Equal(HttpStatusCode.Conflict, second.Status);
        Assert.Equal(first.Id, second.Body.GetProperty("running").GetProperty("id").GetString());

        _release.SetResult();
        Assert.Equal("succeeded", (await Finished(first.Id)).GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.Accepted, (await Post("echo", "person-2")).Status);
    }

    [Fact]
    public async Task A_running_job_is_cancelled_and_says_so()
    {
        var running = await Post("wait", "person-1");

        using var cancel = await _http.PostAsync($"jobs/{running.Id}/cancel", null, TestContext.Current.CancellationToken);
        var job = await Finished(running.Id);

        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        Assert.Equal("cancelled", job.GetProperty("state").GetString());
        Assert.Equal(130, job.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task Cancelling_a_job_that_is_finished_or_unknown_is_refused()
    {
        var done = await Post("echo", "person-1");
        await Finished(done.Id);

        using var finished = await _http.PostAsync($"jobs/{done.Id}/cancel", null, TestContext.Current.CancellationToken);
        using var unknown = await _http.PostAsync("jobs/nothing/cancel", null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, finished.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task A_job_that_does_not_hold_fails_with_status_one_and_a_usage_error_with_status_two()
    {
        var refused = await Finished((await Post("refuse", "p")).Id);
        var misused = await Finished((await Post("misuse", "p")).Id);

        Assert.Equal(("failed", 1), (refused.GetProperty("state").GetString(), refused.GetProperty("exitCode").GetInt32()));
        Assert.Equal(("failed", 2), (misused.GetProperty("state").GetString(), misused.GetProperty("exitCode").GetInt32()));
        Assert.Contains("--sources is required.", misused.GetProperty("output").GetString());
    }

    [Fact]
    public async Task An_unexpected_failure_is_reported_without_its_detail()
    {
        var job = await Finished((await Post("crash", "p")).Id);

        Assert.Equal("failed", job.GetProperty("state").GetString());
        Assert.Contains("ArithmeticException", job.GetProperty("output").GetString());
        Assert.DoesNotContain("a detail the caller is not told", job.GetProperty("output").GetString());
    }

    /// <summary>A service that did not answer in time is not a defect of the job: the caller is told to wait and ask again.</summary>
    [Fact]
    public async Task A_call_that_was_not_answered_in_time_fails_the_job_and_says_so()
    {
        var job = await Finished((await Post("unanswered", "p")).Id);

        Assert.Equal("failed", job.GetProperty("state").GetString());
        Assert.Contains("did not answer in time", job.GetProperty("output").GetString());
        Assert.DoesNotContain("unexpectedly", job.GetProperty("output").GetString());
    }

    /// <summary>
    /// What a pass asks of the store takes as long as the pass has rows to change, so the client has no clock of its own: a call
    /// given up on at a fixed time is asked again from the start by the next pass, which gives up at the same place.
    /// </summary>
    [Fact]
    public void A_call_to_the_store_has_no_clock_of_its_own()
    {
        using var client = GroupStore.Client(new Uri("http://store.invalid/"), token: null);

        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
    }

    [Theory]
    [InlineData("""{"kind":"nothing","requestedBy":"p"}""")]
    [InlineData("""{"requestedBy":"p"}""")]
    [InlineData("""{"kind":"echo"}""")]
    [InlineData("""{"kind":"echo","requestedBy":""}""")]
    [InlineData("not json")]
    public async Task A_request_that_names_no_known_kind_or_no_one_is_refused(string body)
    {
        using var response = await _http.PostAsync("jobs", new StringContent(body, System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>A member nobody reads is a typo or a field of another version — said and named, never taken for «nothing said».</summary>
    [Theory]
    [InlineData("""{"kind":"echo","requestedBy":"p","requestedby":"someone else"}""", "requestedby")]
    [InlineData("""{"kind":"echo","requestedBy":"p","arguments":{"frist":"x"}}""", "frist")]
    [InlineData("""{"kind":"echo","requestedBy":"p","arguments":{"identity":"x","same":true,"extra":1}}""", "extra")]
    public async Task A_member_nobody_reads_is_refused_and_named_and_no_job_starts(string body, string member)
    {
        using var response = await _http.PostAsync("jobs", new StringContent(body, System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(member, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        using var listed = await _http.GetAsync("jobs", TestContext.Current.CancellationToken);
        Assert.DoesNotContain("echo", await listed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_recent_jobs_are_listed_newest_first_and_an_unknown_one_is_not_found()
    {
        var first = await Post("echo", "p");
        await Finished(first.Id);
        var second = await Post("refuse", "p");
        await Finished(second.Id);

        var list = await _http.GetFromJsonAsync<JsonElement>("jobs", TestContext.Current.CancellationToken);
        using var unknown = await _http.GetAsync("jobs/nothing", TestContext.Current.CancellationToken);

        Assert.Equal([second.Id, first.Id], list.EnumerateArray().Select(j => j.GetProperty("id").GetString()!));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task What_a_job_prints_is_kept_up_to_a_limit_and_says_it_was_cut()
    {
        var store = new JobStore(TimeProvider.System, NullLogger.Instance, keep: 2, outputLimit: 10);
        Assert.True(store.TryStart("echo", "p", new JobArguments(), async (_, output, cancellationToken) =>
        {
            await output.WriteAsync("0123456789abcdef", cancellationToken);
            return new JobOutcome(true);
        }, CancellationToken.None, out var started));
        await store.DrainAsync(TimeSpan.FromSeconds(10));

        var job = store.Get(started.Id)!;

        Assert.Equal("0123456789", job.Output);
        Assert.True(job.OutputTruncated);
    }

    [Fact]
    public async Task Only_the_last_few_jobs_are_kept()
    {
        var store = new JobStore(TimeProvider.System, NullLogger.Instance, keep: 2);
        var ids = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            Assert.True(store.TryStart("echo", "p", new JobArguments(), (_, _, _) => Task.FromResult(new JobOutcome(true)), CancellationToken.None, out var job));
            ids.Add(job.Id);
            await store.DrainAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Null(store.Get(ids[0]));
        Assert.NotNull(store.Get(ids[2]));
    }

    [Fact]
    public async Task A_job_kept_in_a_file_is_answered_by_the_executor_that_starts_next()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("saem-jobs-").FullName, "jobs.json");
        var first = new JobStore(TimeProvider.System, NullLogger.Instance, path: path);
        Assert.True(first.TryStart("echo", "person-1", new JobArguments(Identity: "item"), async (_, output, cancellationToken) =>
        {
            await output.WriteLineAsync("done".AsMemory(), cancellationToken);
            return new JobOutcome(true, Report: "a report", ExitCode: 3);
        }, CancellationToken.None, out var started));
        await first.DrainAsync(TimeSpan.FromSeconds(10));
        var before = first.Get(started.Id)!;

        var next = new JobStore(TimeProvider.System, NullLogger.Instance, path: path);

        var kept = next.Get(started.Id)!;
        Assert.Equal(before with { Arguments = kept.Arguments }, kept);
        Assert.Equal("item", kept.Arguments.Identity);
        Assert.Equal(("succeeded", 3, "a report"), (kept.State, kept.ExitCode, kept.Report));
    }

    [Fact]
    public async Task A_job_its_executor_stopped_under_is_interrupted_and_does_not_hold_the_next_one_back()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("saem-jobs-").FullName, "jobs.json");
        var never = new TaskCompletionSource<JobOutcome>();
        var first = new JobStore(TimeProvider.System, NullLogger.Instance, path: path);
        Assert.True(first.TryStart("pass", "person-1", new JobArguments(), (_, _, _) => never.Task, CancellationToken.None, out var started));

        // The first executor is gone without a word: nothing finishes its job, and its file still says «running».
        var next = new JobStore(TimeProvider.System, NullLogger.Instance, path: path);

        var left = next.Get(started.Id)!;
        Assert.Equal(JobStore.Interrupted, left.State);
        Assert.Null(left.ExitCode);
        Assert.Contains("The executor stopped while this job ran", left.Output, StringComparison.Ordinal);
        Assert.False(next.Cancel(started.Id));
        Assert.True(next.TryStart("pass", "person-1", new JobArguments(), (_, _, _) => Task.FromResult(new JobOutcome(true)), CancellationToken.None, out var again));
        await next.DrainAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("succeeded", next.Get(again.Id)!.State);

        // And the one after that reads the same: the interruption was written down, not worked out again.
        var third = new JobStore(TimeProvider.System, NullLogger.Instance, path: path);
        Assert.Equal([again.Id, started.Id], third.Recent().Select(j => j.Id));
        Assert.Equal(left.Output, third.Get(started.Id)!.Output);
        never.SetResult(new JobOutcome(true));
    }

    [Fact]
    public void A_jobs_file_that_cannot_be_read_starts_the_executor_with_none()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("saem-jobs-").FullName, "jobs.json");
        File.WriteAllText(path, "{ not the jobs");

        var store = new JobStore(TimeProvider.System, NullLogger.Instance, path: path);

        Assert.Empty(store.Recent());
        Assert.True(store.TryStart("echo", "p", new JobArguments(), (_, _, _) => Task.FromResult(new JobOutcome(true)), CancellationToken.None, out _));
    }

    [Fact]
    public void Serve_takes_a_file_to_keep_the_jobs_in()
    {
        string[] run = ["--catalog", "c.json", "--sources", "s.json", "--group", "g", "--base-iri", "https://example.org/o/", "--store", "http://store:8080", "--listen", "http://127.0.0.1:8080"];
        string? Environment(string name) => name is ServeOptions.SecretVariable ? new string('s', 32) : name == "SAEM_STORE_TOKEN" ? "t" : null;

        Assert.Null(ServeOptions.Parse(run, Environment).JobsPath);
        Assert.Equal("/state/jobs.json", ServeOptions.Parse([.. run, "--jobs", "/state/jobs.json"], Environment).JobsPath);
        Assert.Throws<MaterializeUsageException>(() => ServeOptions.Parse([.. run, "--jobs"], Environment));
    }

    private async Task<(HttpStatusCode Status, string Id, JsonElement Body)> Post(string kind, string requestedBy, string? identity = null)
    {
        using var response = await _http.PostAsJsonAsync("jobs", new { kind, requestedBy, arguments = new { identity } }, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var id = body.TryGetProperty("id", out var own) ? own.GetString()! : "";
        return (response.StatusCode, id, body);
    }

    private async Task<JsonElement> Finished(string id)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var job = await _http.GetFromJsonAsync<JsonElement>($"jobs/{id}", TestContext.Current.CancellationToken);
            if (job.GetProperty("state").GetString() != "running")
            {
                return job;
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException($"Job {id} did not finish.");
    }
}
