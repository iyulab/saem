using System.Net;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using Xunit;

namespace Saem.Mcp.Tests;

/// <summary>
/// An ontology that cannot be read — a file being replaced, a comma too many — is the server's trouble and not the caller's: every door says so in
/// its own form, names nothing of the file, and leaves the reason in the log beside the record of who asked.
/// </summary>
public sealed class UnreadableOntologyTests
{
    [Theory]
    [InlineData("/lookup", """{"start":{"type":"Item","key":"1"},"path":[],"read":["name"]}""")]
    [InlineData("/records", """{"type":"Item","read":["name"]}""")]
    public async Task A_call_over_http_is_told_the_server_cannot_serve_it(string path, string body)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync("[{", new FakeLogins(new()));
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(server.Endpoint, path)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new("Bearer", TestServer.Token("alice"));

        using var reply = await http.SendAsync(request, ct);

        var said = await reply.Content.ReadAsStringAsync(ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, reply.StatusCode);
        Assert.Equal("unavailable", JsonElement.Parse(said).GetProperty("reason").GetString());
        Assert.DoesNotContain("ontology file", said, StringComparison.Ordinal);
        Assert.Contains(server.Logs.Lines, l => l.Contains("\"errorType\":\"ontology\"", StringComparison.Ordinal) && l.Contains("\"subject\":\"alice\"", StringComparison.Ordinal));
        Assert.Contains(server.Logs.Lines, l => l.Contains("the ontology cannot be read", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_mcp_client_that_lists_the_tools_is_told_the_same()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await TestServer.StartAsync("[{", new FakeLogins(new()));
        await using var client = await server.ClientAsync(TestServer.Token("alice"), ct);

        var refused = await Assert.ThrowsAnyAsync<McpException>(async () => await client.ListToolsAsync(cancellationToken: ct));

        Assert.Contains("The ontology cannot be read at the moment", refused.Message, StringComparison.Ordinal);
    }
}
