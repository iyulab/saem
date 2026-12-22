using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Saem.Admin.Tests;

/// <summary>
/// A builder asks a group's executor for work through the admin API, which checks the request,
/// names the caller as who asked, holds no key to the group's store, and cuts from a check what the executor's account
/// read and the builder may not.
/// </summary>
public sealed class ExecutorsApiTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static async Task<(AdminServer Server, HttpClient Builder, FakeExecutors Executors)> StartAsync(FakeExecutors? executors = null)
    {
        executors ??= new FakeExecutors();
        var server = await AdminServer.StartAsync(configure: services => services.AddSingleton<IAdminExecutors>(executors));
        return (server, server.Client(AdminServer.Token("alice", ["ontology-builders"])), executors);
    }

    [Fact]
    public async Task The_groups_with_an_executor_are_listed_for_builders_only()
    {
        var (server, builder, _) = await StartAsync();
        await using var scope = server;
        using var auditor = server.Client(AdminServer.Token("ann", ["privacy-office"]));
        using var nobody = server.Client();

        var groups = await builder.GetFromJsonAsync<JsonElement>("api/executors", TestContext.Current.CancellationToken);

        Assert.Equal(["plant", "yard"], groups.EnumerateArray().Select(g => g.GetProperty("group").GetString()!));
        Assert.Equal(HttpStatusCode.Forbidden, (await auditor.GetAsync("api/executors", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await nobody.GetAsync("api/executors", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task A_job_is_asked_in_the_name_of_the_caller()
    {
        var (server, builder, executors) = await StartAsync();
        await using var scope = server;

        using var response = await builder.PostAsJsonAsync("api/executors/plant/jobs", new { kind = "pass" }, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var sent = Assert.Single(executors.Requests);
        Assert.Equal(("plant", "POST", "jobs"), (sent.Group, sent.Method, sent.Path));
        Assert.Equal("alice", sent.Body!["requestedBy"]!.GetValue<string>());
        Assert.Equal("pass", sent.Body["kind"]!.GetValue<string>());
        Assert.Empty(sent.Body["arguments"]!.AsObject());
    }

    [Fact]
    public async Task A_fit_and_a_judgment_carry_what_they_take()
    {
        var (server, builder, executors) = await StartAsync();
        await using var scope = server;

        await builder.PostAsJsonAsync("api/executors/plant/jobs", new { kind = "fit", arguments = new { identity = "same_order" } }, TestContext.Current.CancellationToken);
        await builder.PostAsJsonAsync(
            "api/executors/plant/jobs", new { kind = "judge", arguments = new { identity = "same_order", first = "wo/1", second = "wo/2", same = false } }, TestContext.Current.CancellationToken);

        Assert.Equal("""{"identity":"same_order"}""", executors.Requests[0].Body!["arguments"]!.ToJsonString());
        Assert.Equal("""{"identity":"same_order","first":"wo/1","second":"wo/2","same":false}""", executors.Requests[1].Body!["arguments"]!.ToJsonString());

        await builder.PostAsJsonAsync(
            "api/executors/plant/jobs", new { kind = "answer", arguments = new { identity = "same_order", first = "wo/1", second = "wo/2", answer = "cannotTell" } }, TestContext.Current.CancellationToken);
        Assert.Equal("""{"identity":"same_order","first":"wo/1","second":"wo/2","answer":"cannotTell"}""", executors.Requests[2].Body!["arguments"]!.ToJsonString());
    }

    [Theory]
    [InlineData("""{"kind":"nothing"}""")]
    [InlineData("""{}""")]
    [InlineData("""{"kind":"fit"}""")]
    [InlineData("""{"kind":"fit","arguments":{"identity":""}}""")]
    [InlineData("""{"kind":"judge","arguments":{"identity":"i","first":"a","second":"b"}}""")]
    [InlineData("""{"kind":"judge","arguments":{"identity":"i","first":"a","same":true}}""")]
    [InlineData("""{"kind":"judge","arguments":{"identity":"i","first":"a","second":"b","same":"yes"}}""")]
    [InlineData("""{"kind":"answer","arguments":{"identity":"i","first":"a","second":"b"}}""")]
    [InlineData("""{"kind":"answer","arguments":{"identity":"i","first":"a","second":"b","answer":"maybe"}}""")]
    [InlineData("""{"kind":"answer","arguments":{"identity":"i","first":"a","second":"b","same":true}}""")]
    // A member nobody reads is a typo or an attempt to be someone else, and either way not a thing to take for «nothing said».
    [InlineData("""{"kind":"pass","requestedBy":"mallory"}""")]
    [InlineData("""{"kind":"pass","argumnets":{}}""")]
    [InlineData("""{"kind":"pass","arguments":{"identity":"i"}}""")]
    [InlineData("""{"kind":"fit","arguments":{"identity":"i","first":"a"}}""")]
    [InlineData("""{"kind":"judge","arguments":{"identity":"i","first":"a","second":"b","same":true,"secnod":"c"}}""")]
    public async Task A_request_the_executor_could_not_do_is_refused_before_it_is_asked(string body)
    {
        var (server, builder, executors) = await StartAsync();
        await using var scope = server;

        using var response = await builder.PostAsync(
            "api/executors/plant/jobs", new StringContent(body, System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(executors.Requests);
    }

    [Fact]
    public async Task A_group_without_an_executor_and_a_job_id_that_is_not_one_are_not_found_and_nothing_is_asked()
    {
        var (server, builder, executors) = await StartAsync();
        await using var scope = server;

        var statuses = new[]
        {
            (await builder.GetAsync("api/executors/nowhere/jobs", TestContext.Current.CancellationToken)).StatusCode,
            (await builder.GetAsync("api/executors/plant/jobs/..%2fsecrets", TestContext.Current.CancellationToken)).StatusCode,
            (await builder.PostAsync("api/executors/plant/jobs/not-an-id/cancel", null, TestContext.Current.CancellationToken)).StatusCode,
        };

        Assert.All(statuses, s => Assert.Equal(HttpStatusCode.NotFound, s));
        Assert.Empty(executors.Requests);
    }

    /// <summary>
    /// A check's lines cite records by key, which the builder may not be able to read at the source, so they are not passed on as
    /// printed. What the check found is still said: the same lines, made from the report without the records.
    /// </summary>
    [Fact]
    public async Task A_check_is_shown_without_the_records_it_cites_and_says_what_it_found()
    {
        var executors = new FakeExecutors
        {
            Reply = new ExecutorReply(200, JsonNode.Parse(
                """
                {"id":"0123456789abcdef0123456789abcdef","kind":"check","state":"failed","exitCode":1,
                 "output":"  FAIL Item [duplicateKey] rows share a key of 'item_code' — e.g. I-100, I-200\n  ok   Item [read] 3 row(s) read\n1 declaration finding(s) do not hold for the rows this account reads.\n",
                 "report":"{\"holds\":false,\"findings\":[{\"type\":\"Item\",\"relation\":null,\"kind\":\"duplicateKey\",\"violation\":true,\"what\":\"rows share a key of 'item_code'\",\"count\":2,\"records\":[\"I-100\",\"I-200\"]},{\"type\":\"WorkOrder\",\"relation\":\"orders_item\",\"kind\":\"resolved\",\"violation\":false,\"what\":\"3 of 3 value(s) name an 'Item'\",\"count\":0,\"records\":[]}]}"}
                """)),
        };
        var (server, builder, _) = await StartAsync(executors);
        await using var scope = server;

        var job = await builder.GetFromJsonAsync<JsonElement>("api/executors/plant/jobs/0123456789abcdef0123456789abcdef", TestContext.Current.CancellationToken);

        Assert.Equal(
            "  FAIL Item [duplicateKey] rows share a key of 'item_code' (2)\n  ok   WorkOrder.orders_item [resolved] 3 of 3 value(s) name an 'Item'\n1 declaration finding(s) do not hold for the rows the group's account reads.\n",
            job.GetProperty("output").GetString());
        Assert.True(job.GetProperty("outputWithheld").GetBoolean());
        var finding = job.GetProperty("report").GetProperty("findings")[0];
        Assert.Equal(2, finding.GetProperty("recordsCited").GetInt32());
        Assert.False(finding.TryGetProperty("records", out _));
        Assert.DoesNotContain("I-100", job.GetRawText());
    }

    /// <summary>A check whose report cannot be read has nothing to make its lines from: they stay withheld, and the job says so.</summary>
    [Fact]
    public async Task A_check_whose_report_cannot_be_read_shows_no_lines()
    {
        var executors = new FakeExecutors
        {
            Reply = new ExecutorReply(200, JsonNode.Parse(
                """
                {"id":"0123456789abcdef0123456789abcdef","kind":"check","state":"failed","output":"  FAIL Item [duplicateKey] rows share a key — e.g. I-100\n","report":"not json"}
                """)),
        };
        var (server, builder, _) = await StartAsync(executors);
        await using var scope = server;

        var job = await builder.GetFromJsonAsync<JsonElement>("api/executors/plant/jobs/0123456789abcdef0123456789abcdef", TestContext.Current.CancellationToken);

        Assert.Equal("", job.GetProperty("output").GetString());
        Assert.True(job.GetProperty("outputWithheld").GetBoolean());
        Assert.DoesNotContain("I-100", job.GetRawText());
    }

    [Theory]
    [InlineData("candidates")]
    [InlineData("status")]
    public async Task A_read_of_the_store_is_asked_with_no_arguments_and_its_report_comes_back_as_json(string kind)
    {
        var executors = new FakeExecutors
        {
            Reply = new ExecutorReply(200, JsonNode.Parse(
                """
                {"id":"0123456789abcdef0123456789abcdef","kind":"KIND","state":"succeeded","output":"group plant: 1\n",
                 "report":"{\"candidates\":[{\"identity\":\"same_order\",\"first\":\"wo/1\",\"second\":\"wo/2\",\"score\":9.5}],\"status\":{\"asOf\":null,\"relations\":[],\"identities\":[]}}"}
                """.Replace("KIND", kind, StringComparison.Ordinal))),
        };
        var (server, builder, requests) = await StartAsync(executors);
        await using var scope = server;

        await builder.PostAsJsonAsync("api/executors/plant/jobs", new { kind }, TestContext.Current.CancellationToken);
        var job = await builder.GetFromJsonAsync<JsonElement>("api/executors/plant/jobs/0123456789abcdef0123456789abcdef", TestContext.Current.CancellationToken);

        Assert.Equal("{\"kind\":\"" + kind + "\",\"requestedBy\":\"alice\",\"arguments\":{}}", requests.Requests[0].Body!.ToJsonString());
        Assert.Equal(JsonValueKind.Object, job.GetProperty("report").ValueKind);
        Assert.Equal("group plant: 1\n", job.GetProperty("output").GetString());
        Assert.False(job.TryGetProperty("outputWithheld", out _));
    }

    [Fact]
    public async Task What_a_pass_printed_comes_back_as_it_is_and_a_busy_executor_names_the_job_in_the_way()
    {
        var executors = new FakeExecutors
        {
            Reply = new ExecutorReply(409, JsonNode.Parse("""{"error":"Another job is running.","running":{"id":"0123456789abcdef0123456789abcdef","kind":"pass","state":"running","output":"group g: 3 edge(s)"}}""")),
        };
        var (server, builder, _) = await StartAsync(executors);
        await using var scope = server;

        using var response = await builder.PostAsJsonAsync("api/executors/plant/jobs", new { kind = "pass" }, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("group g: 3 edge(s)", body.GetProperty("running").GetProperty("output").GetString());
    }

    [Fact]
    public async Task An_executor_that_cannot_be_asked_is_a_bad_gateway_that_says_so_without_its_secret()
    {
        var executors = new FakeExecutors { Fail = new ExecutorUnavailableException("The executor for group 'plant' did not answer.") };
        var (server, builder, _) = await StartAsync(executors);
        await using var scope = server;

        using var response = await builder.GetAsync("api/executors/plant/jobs", TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("did not answer", text);
    }

    [Fact]
    public async Task The_executor_is_asked_over_http_with_its_own_bearer_secret_and_a_refusal_does_not_repeat_it()
    {
        var secret = "the-plant-executor-secret-123456";
        var handler = new StubHandler(request => request.Headers.Authorization?.Parameter == secret
            ? new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("""{"id":"x"}""") }
            : new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var options = new AdminExecutors { ["plant"] = new() { Address = "https://executor.plant.test:8443", Secret = secret }, ["yard"] = new() { Address = "https://yard.test/", Secret = "another-secret-of-24-characters" } };
        var executors = new HttpAdminExecutors(new StubClients(handler), Options.Create(options));

        var reply = await executors.SendAsync("plant", HttpMethod.Post, "jobs", new JsonObject { ["kind"] = "pass" }, TestContext.Current.CancellationToken);
        var refused = await Assert.ThrowsAsync<ExecutorUnavailableException>(() => executors.SendAsync("yard", HttpMethod.Get, "jobs", null, TestContext.Current.CancellationToken));

        Assert.Equal(202, reply.Status);
        Assert.Equal(new Uri("https://executor.plant.test:8443/jobs"), handler.Requests[0]);
        Assert.DoesNotContain("another-secret", refused.Message);
        Assert.Contains("Saem:Admin:Executors:yard:Secret", refused.Message);
    }

    [Fact]
    public async Task An_executor_that_is_down_is_unavailable()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("connection refused"));
        var executors = new HttpAdminExecutors(
            new StubClients(handler), Options.Create(new AdminExecutors { ["plant"] = new() { Address = "https://e.test/", Secret = "the-plant-executor-secret-123456" } }));

        var down = await Assert.ThrowsAsync<ExecutorUnavailableException>(() => executors.SendAsync("plant", HttpMethod.Get, "jobs", null, TestContext.Current.CancellationToken));

        Assert.Contains("did not answer", down.Message);
    }

    [Theory]
    [InlineData("not-an-address", "short-secret", "http(s) address")]
    [InlineData("ftp://e.test/", "the-plant-executor-secret-123456", "http(s) address")]
    [InlineData("https://e.test/", "short", "at least 24")]
    [InlineData("http://executor.plant.example:8080/", "the-plant-executor-secret-123456", "AllowPlainHttp")]
    [InlineData("http://executor-g-plant:8080", "the-plant-executor-secret-123456", "AllowPlainHttp")]
    public void Settings_that_cannot_reach_an_executor_are_named(string address, string secret, string message)
    {
        var options = new AdminExecutors { ["plant"] = new() { Address = address, Secret = secret } };

        Assert.Contains(message, options.Problem());
    }

    /// <summary>The secret travels in a request: it goes in the clear only to this machine, or where the settings say the network between is trusted.</summary>
    [Theory]
    [InlineData("https://executor.plant.example:8443/", false)]
    [InlineData("http://localhost:8080/", false)]
    [InlineData("http://127.0.0.1:8080/", false)]
    [InlineData("http://[::1]:8080/", false)]
    [InlineData("http://executor-g-plant:8080", true)]
    [InlineData("http://executor.plant.example:8080/", true)]
    public void An_executor_is_reached_over_https_or_on_this_machine_or_where_plain_http_is_allowed(string address, bool allowPlainHttp)
    {
        var options = new AdminExecutors { ["plant"] = new() { Address = address, Secret = "the-plant-executor-secret-123456", AllowPlainHttp = allowPlainHttp } };

        Assert.Null(options.Problem());
    }

    private sealed class FakeExecutors : IAdminExecutors
    {
        public List<(string Group, string Method, string Path, JsonNode? Body)> Requests { get; } = [];

        public ExecutorReply Reply { get; init; } = new(202, JsonNode.Parse("""{"id":"0123456789abcdef0123456789abcdef","state":"running"}"""));

        public Exception? Fail { get; init; }

        public IReadOnlyCollection<string> Groups => ["yard", "plant"];

        public Task<ExecutorReply> SendAsync(string group, HttpMethod method, string path, JsonNode? body, CancellationToken cancellationToken)
        {
            Requests.Add((group, method.Method, path, body));
            return Fail is null ? Task.FromResult(Reply) : Task.FromException<ExecutorReply>(Fail);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(answer(request));
        }
    }

    private sealed class StubClients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Theory]
    [InlineData("""{"kind":"pass","requestedBy":"mallory"}""", "requestedBy")]
    [InlineData("""{"kind":"judge","arguments":{"identity":"i","first":"a","second":"b","same":true,"secnod":"c"}}""", "secnod")]
    public async Task A_refusal_for_a_member_nobody_reads_names_it(string body, string member)
    {
        var (server, builder, executors) = await StartAsync();
        await using var scope = server;

        using var response = await builder.PostAsync(
            "api/executors/plant/jobs", new StringContent(body, System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(member, (await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Empty(executors.Requests);
    }
}
