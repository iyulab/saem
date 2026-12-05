using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Saem.Ontology;

namespace Saem.Console;

/// <summary>
/// The issuer the console trusts, the audience a token must name to be accepted here, and the console's own client at
/// that issuer — the confidential client that exchanges a person's token for one the MCP server accepts.
/// </summary>
public sealed class ConsoleIdentityOptions
{
    /// <summary>The issuer, as its tokens' <c>iss</c> names it; its discovery document is read from here.</summary>
    public string Authority { get; set; } = "";

    /// <summary>The console's own audience — not the MCP server's: a token meant for one is never accepted by the other.</summary>
    public string Audience { get; set; } = "";

    /// <summary>The console's client id at the issuer.</summary>
    public string ClientId { get; set; } = "";

    /// <summary>The console's client secret at the issuer.</summary>
    public string ClientSecret { get; set; } = "";

    /// <summary>Whether the issuer must be reached over HTTPS. Off only for a local development issuer.</summary>
    public bool RequireHttpsMetadata { get; set; } = true;
}

/// <summary>
/// Which of the identity provider's groups hold which console role (saem D-88 C3). saem keeps the mapping and nothing
/// else about a person (D-31): who belongs to a group is the provider's to say.
/// </summary>
public sealed class ConsoleRoleOptions
{
    /// <summary>The groups whose members keep the ontology: read and, later, change the declarations.</summary>
    public List<string> Builders { get; set; } = [];

    /// <summary>The groups whose members may read who read what. Apart from the builders, since that record is personal data.</summary>
    public List<string> Auditors { get; set; } = [];
}

/// <summary>The console's roles, as the API names them.</summary>
public static class ConsoleRoles
{
    /// <summary>Keeps the ontology.</summary>
    public const string Builder = "builder";

    /// <summary>Reads who read what.</summary>
    public const string Auditor = "auditor";

    /// <summary>The policy every console endpoint requires: one role or the other.</summary>
    public const string AnyRole = "console";
}

/// <summary>
/// Wires the console: a bearer token for the console's own audience, from the configured issuer, and the person's roles
/// from the groups the token names. There is no browser session and no page: the console is an API. Configuration lives under <c>Saem:Console</c>: <c>Ontology</c> (the catalog file),
/// <c>Identity</c> (<see cref="ConsoleIdentityOptions"/>) and <c>Roles</c> (<see cref="ConsoleRoleOptions"/>). Nothing here names a source
/// or a store: the console reads neither (saem D-89).
/// </summary>
public static class SaemConsole
{
    /// <summary>Where the console answers that it is up, without a token (a probe carries none).</summary>
    public const string HealthPath = "/health";

    /// <summary>Adds the console's services, read from <paramref name="configuration"/>.</summary>
    public static IServiceCollection AddSaemConsole(this IServiceCollection services, IConfiguration configuration)
    {
        var console = configuration.GetSection("Saem:Console");
        services.AddOptions<ConsoleIdentityOptions>()
            .Bind(console.GetSection("Identity"))
            .Validate(
                i => !string.IsNullOrEmpty(i.Authority) && !string.IsNullOrEmpty(i.Audience) && !string.IsNullOrEmpty(i.ClientId),
                "Saem:Console:Identity names the trusted issuer (Authority), the console's audience (Audience) and its client there (ClientId, and ClientSecret when the issuer asks the client for one).")
            .ValidateOnStart();
        services.AddOptions<ConsoleCatalogOptions>()
            .Bind(console)
            .Validate(c => !string.IsNullOrEmpty(c.Ontology), "Saem:Console:Ontology names the catalog file the console shows.")
            .Validate(
                c => (c.Draft.Length > 0) == (c.Confirmations.Length > 0) && !string.Equals(c.Draft, c.Ontology, StringComparison.Ordinal),
                "Saem:Console:Draft (a file other than the catalog) and Saem:Console:Confirmations are set together or not at all.")
            .Validate(
                c => c.Proposals.Length == 0 || c.Draft.Length > 0,
                "Saem:Console:Proposals are the proposals of the pass that wrote the draft: it needs Saem:Console:Draft.")
            .Validate(
                c => c.SettledRecords.Length == 0 || c.Proposals.Length > 0,
                "Saem:Console:SettledRecords records what the review took of the pass's proposals: it needs Saem:Console:Proposals.")
            .ValidateOnStart();
        services.AddSingleton<IOntologyCatalog>(provider => new FileOntologyCatalog(provider.GetRequiredService<IOptions<ConsoleCatalogOptions>>().Value.Ontology));
        services.Configure<ConsoleLookupOptions>(console.GetSection("Lookup"));
        services.AddOptions<ConsoleExecutors>()
            .Configure(executors =>
            {
                foreach (var group in console.GetSection("Executors").GetChildren())
                {
                    executors[group.Key] = new ConsoleExecutorOptions { Address = group["Address"] ?? "", Secret = group["Secret"] ?? "", AllowPlainHttp = bool.TryParse(group["AllowPlainHttp"], out var plain) && plain };
                }
            })
            .Validate(executors => executors.Problem() is null, "Saem:Console:Executors names each group's executor: an https Address (plain http only to this machine, or with AllowPlainHttp set) and a Secret of at least 24 characters.")
            .ValidateOnStart();
        services.AddHttpClient(nameof(HttpConsoleExecutors));
        services.AddSingleton<IConsoleExecutors, HttpConsoleExecutors>();
        services.Configure<ConsoleCheckOptions>(console);
        services.AddHttpClient(nameof(ConsoleIssuer));
        services.AddSingleton<ConsoleIssuer>();
        services.AddSingleton<IConsoleLookups, McpConsoleLookups>();
        services.AddOptions<ConsoleRoleOptions>()
            .Bind(console.GetSection("Roles"))
            .Validate(r => r.Builders.Count > 0, "Saem:Console:Roles:Builders names at least one group; a console no one may use is a mistake, not a lock.")
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<ConsoleIdentityOptions>>((jwt, identity) =>
            {
                var id = identity.Value;
                jwt.Authority = id.Authority;
                jwt.Audience = id.Audience;
                jwt.RequireHttpsMetadata = id.RequireHttpsMetadata;
                jwt.MapInboundClaims = false;
                jwt.TokenValidationParameters.NameClaimType = "sub";
                jwt.TokenValidationParameters.RoleClaimType = ClaimTypes.Role;
                jwt.TokenValidationParameters.ValidateAudience = true;
            });
        services.AddTransient<IClaimsTransformation, GroupRoles>();
        services.AddAuthorizationBuilder()
            .AddPolicy(ConsoleRoles.AnyRole, policy => policy.RequireAuthenticatedUser().RequireRole(ConsoleRoles.Builder, ConsoleRoles.Auditor))
            .AddPolicy(ConsoleRoles.Builder, policy => policy.RequireAuthenticatedUser().RequireRole(ConsoleRoles.Builder));
        return services;
    }

    /// <summary>The bearer token the request presents, or <see langword="null"/> when it presents none.</summary>
    internal static string? PresentedBearer(HttpRequest request) =>
        request.Headers.Authorization.ToString() is { } header && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header["Bearer ".Length..].Trim()
            : null;

    /// <summary>Maps the console's API under <c>/api</c>, and the health probe.</summary>
    public static WebApplication MapSaemConsole(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.Use(async (http, next) =>
        {
            // The console answers with JSON and never with a page: nothing it sends is to be run, framed or sniffed as one.
            var headers = http.Response.Headers;
            headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            await next(http);
        });

        app.UseAuthentication();
        app.UseAuthorization();

        // A container orchestrator's probe: it says the host is up and nothing else — no catalog, no person.
        app.MapGet(HealthPath, () => Results.Ok()).AllowAnonymous();

        var api = app.MapGroup("/api").RequireAuthorization(ConsoleRoles.AnyRole);
        CatalogApi.Map(api);
        CatalogConfirmApi.Map(api);
        AuthoringReviewApi.Map(api);
        OverviewApi.Map(api);
        ExecutorsApi.Map(api);

        // A local graph is a lookup asked as the person looking: the answer, partition reports and refusals included, as
        // the MCP server gives it to that person — the console adds nothing and reads no source (saem D-89 ①).
        api.MapPost("/graph/local", async (HttpContext http, IConsoleLookups lookups, JsonElement call, CancellationToken ct) =>
        {
            var presented = PresentedBearer(http.Request) ?? "";
            try
            {
                return Results.Json(await lookups.LookupAsync(presented, call, ct));
            }
            catch (LookupUnavailableException e)
            {
                return TypedResults.Problem(title: "The lookup could not be asked.", detail: e.Message, statusCode: StatusCodes.Status502BadGateway);
            }
        }).RequireAuthorization(ConsoleRoles.Builder);
        api.MapGet("/me", (ClaimsPrincipal user) => TypedResults.Ok(new Caller(
            user.FindFirstValue("sub") ?? "",
            [.. user.FindAll(ClaimTypes.Role).Select(c => c.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)])));
        return app;
    }
}

/// <summary>Who the console takes the caller to be.</summary>
/// <param name="Subject">The person, as the token's <c>sub</c> names them.</param>
/// <param name="Roles">The console roles their groups hold.</param>
public sealed record Caller(string Subject, IReadOnlyList<string> Roles);

/// <summary>
/// Gives the caller the console roles their token's groups hold — and only those: a role claim the token carries itself
/// is dropped, so no issuer setting can grant a console role the mapping does not. A group the mapping does not name
/// holds none.
/// </summary>
internal sealed class GroupRoles(IOptions<ConsoleRoleOptions> roles) : IClaimsTransformation
{
    public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        if (principal.Identity is not ClaimsIdentity { IsAuthenticated: true })
        {
            return Task.FromResult(principal);
        }

        // The principal may be transformed more than once per request: each time from the token's own claims, into an identity of its own.
        // (ClaimsPrincipal.Clone() would share the identity with the principal it copies, so the one handed in would be changed too.)
        var source = (ClaimsIdentity)principal.Identity!;
        var identity = new ClaimsIdentity(
            source.Claims.Where(c => c.Type != source.RoleClaimType), source.AuthenticationType, source.NameClaimType, source.RoleClaimType);
        var mapped = new ClaimsPrincipal([identity, .. principal.Identities.Skip(1)]);

        var groups = identity.FindAll("groups").Select(c => c.Value).ToHashSet(StringComparer.Ordinal);
        foreach (var (role, holders) in new[] { (ConsoleRoles.Builder, roles.Value.Builders), (ConsoleRoles.Auditor, roles.Value.Auditors) })
        {
            if (holders.Any(groups.Contains))
            {
                identity.AddClaim(new Claim(identity.RoleClaimType, role));
            }
        }

        return Task.FromResult(mapped);
    }
}
