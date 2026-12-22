using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Xunit;

namespace Saem.Admin.Tests;

/// <summary>
/// The admin API takes a person from the identity provider's token — for the admin API's own audience —
/// and their roles from the groups the token names; a person in neither mapped group is turned away.
/// </summary>
public sealed class AdminAccessTests : IAsyncLifetime
{
    private AdminServer _server = null!;

    public async ValueTask InitializeAsync() => _server = await AdminServer.StartAsync();

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task A_person_in_a_mapped_group_is_told_who_they_are_and_the_roles_their_groups_hold()
    {
        using var client = _server.Client(AdminServer.Token("alice", ["ontology-builders", "privacy-office", "sales"]));

        var me = await client.GetFromJsonAsync<Caller>("api/me", TestContext.Current.CancellationToken);

        Assert.Equal("alice", me!.Subject);
        Assert.Equal([AdminRoles.Auditor, AdminRoles.Builder], me.Roles);
    }

    [Fact]
    public async Task The_health_probe_answers_without_a_session_and_says_nothing_else()
    {
        using var anonymous = _server.Client();

        using var response = await anonymous.GetAsync("health", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task No_token_is_unauthorized_and_a_token_in_no_mapped_group_is_forbidden()
    {
        using var anonymous = _server.Client();
        using var outsider = _server.Client(AdminServer.Token("carol", ["sales"]));

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/me", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync("api/me", TestContext.Current.CancellationToken)).StatusCode);
    }

    /// <summary>
    /// "No token is unauthorized" held to the routes as the host maps them, not to the one named above: a route that
    /// answers a caller presenting nothing is an unlisted member of the public surface. The probe an orchestrator asks
    /// (<c>/health</c>, which says the host is up and nothing else) is the only route that is not behind a token.
    /// </summary>
    [Fact]
    public async Task Every_mapped_route_but_the_health_probe_is_unauthorized_without_a_token()
    {
        using var anonymous = _server.Client();
        var answered = new List<string>();
        var probed = 0;
        foreach (var (route, status) in await WalkAsync(anonymous))
        {
            probed++;
            if (status != HttpStatusCode.Unauthorized)
            {
                answered.Add($"{route} -> {(int)status}");
            }
        }

        Assert.True(probed >= 10, $"the admin API maps more than a handful of route and method pairs; a walk that found {probed} is not walking the host");
        Assert.Empty(answered);
    }

    /// <summary>
    /// A reader — an application under its own identity — reads the definitions and nothing else, held to every route the
    /// host maps: a route added later is closed to a reader until it is put among these.
    /// </summary>
    [Fact]
    public async Task A_reader_reads_the_declarations_in_force_and_no_other_route()
    {
        using var reader = _server.Client(AdminServer.Token("the-application", ["ontology-readers"]));

        var walked = await WalkAsync(reader);

        Assert.Equal(
            ["GET /api/catalog", "GET /api/catalog/graph", "GET /api/me"],
            walked.Where(w => w.Status == HttpStatusCode.OK).Select(w => w.Route).Order(StringComparer.Ordinal));
        Assert.All(walked.Where(w => w.Status != HttpStatusCode.OK), w => Assert.Equal((w.Route, HttpStatusCode.Forbidden), w));
        var me = await reader.GetFromJsonAsync<Caller>("api/me", TestContext.Current.CancellationToken);
        Assert.Equal([AdminRoles.Reader], me!.Roles);
    }

    /// <summary>Every mapped route and method but the health probe, asked once with the least body it takes.</summary>
    private async Task<IReadOnlyList<(string Route, HttpStatusCode Status)>> WalkAsync(HttpClient client)
    {
        var walked = new List<(string, HttpStatusCode)>();
        foreach (var endpoint in _server.Endpoints)
        {
            var path = string.Concat(endpoint.RoutePattern.PathSegments.Select(segment =>
                "/" + string.Concat(segment.Parts.Select(part => part switch
                {
                    RoutePatternLiteralPart literal => literal.Content,
                    RoutePatternParameterPart => "probe",
                    _ => string.Empty,
                }))));
            if (path is SaemAdmin.HealthPath)
            {
                continue;
            }

            foreach (var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"])
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), path.TrimStart('/'));
                if (method is "POST" or "PUT" or "PATCH")
                {
                    request.Content = JsonContent.Create(new { });
                }

                using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
                walked.Add(($"{method} {path}", response.StatusCode));
            }
        }

        return walked;
    }

    [Fact]
    public async Task A_role_the_token_carries_itself_is_not_an_admin_api_role()
    {
        using var client = _server.Client(AdminServer.Token(
            "mallory", ["sales"], more: new() { [System.Security.Claims.ClaimTypes.Role] = AdminRoles.Builder, ["role"] = AdminRoles.Builder }));

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("api/me", TestContext.Current.CancellationToken)).StatusCode);
    }

    /// <summary>A minute is allowed for clocks that differ; two minutes past its expiry a token is nobody's.</summary>
    [Fact]
    public async Task A_token_past_its_expiry_is_not_accepted()
    {
        using var expired = _server.Client(AdminServer.Token("alice", ["ontology-builders"], expires: DateTime.UtcNow.AddMinutes(-2)));
        using var justNow = _server.Client(AdminServer.Token("alice", ["ontology-builders"], expires: DateTime.UtcNow.AddSeconds(-5)));

        Assert.Equal(HttpStatusCode.Unauthorized, (await expired.GetAsync("api/me", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await justNow.GetAsync("api/me", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task A_token_meant_for_the_mcp_server_is_not_accepted_here()
    {
        using var client = _server.Client(AdminServer.Token("alice", ["ontology-builders"], audience: "saem"));

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("api/me", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task An_admin_api_no_group_may_use_does_not_start()
    {
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => AdminServer.StartAsync(builders: null));

        Assert.Contains("Builders names at least one group", refused.Message, StringComparison.Ordinal);
    }
}
