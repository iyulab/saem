using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Saem.Ontology;

namespace Saem.Admin;

/// <summary>
/// The issuer the admin API trusts, the audience a token must name to be accepted here, and the admin API's own client at
/// that issuer — the confidential client that exchanges a person's token for one the MCP server accepts.
/// </summary>
public sealed class AdminIdentityOptions
{
    /// <summary>The issuer, as its tokens' <c>iss</c> names it; its discovery document is read from here.</summary>
    public string Authority { get; set; } = "";

    /// <summary>The admin API's own audience — not the MCP server's: a token meant for one is never accepted by the other.</summary>
    public string Audience { get; set; } = "";

    /// <summary>The admin API's client id at the issuer.</summary>
    public string ClientId { get; set; } = "";

    /// <summary>The admin API's client secret at the issuer.</summary>
    public string ClientSecret { get; set; } = "";

    /// <summary>Whether the issuer must be reached over HTTPS. Off only for a local development issuer.</summary>
    public bool RequireHttpsMetadata { get; set; } = true;
}

/// <summary>
/// Which of the identity provider's groups hold which admin role. saem keeps the mapping and nothing
/// else about a person: who belongs to a group is the provider's to say.
/// </summary>
public sealed class AdminRoleOptions
{
    /// <summary>The groups whose members keep the ontology: read and, later, change the declarations.</summary>
    public List<string> Builders { get; set; } = [];

    /// <summary>The groups whose members may read who read what. Apart from the builders, since that record is personal data.</summary>
    public List<string> Auditors { get; set; } = [];

    /// <summary>
    /// The groups whose members read the declarations in force and nothing else — an application that shows or counts the
    /// organization's things by the ontology's definitions, under its own identity. No record is read with this role.
    /// </summary>
    public List<string> Readers { get; set; } = [];
}

/// <summary>The admin roles, as the API names them.</summary>
public static class AdminRoles
{
    /// <summary>Keeps the ontology.</summary>
    public const string Builder = "builder";

    /// <summary>Reads who read what.</summary>
    public const string Auditor = "auditor";

    /// <summary>Reads the declarations in force, and nothing else.</summary>
    public const string Reader = "reader";

    /// <summary>The policy an admin API endpoint requires unless it says otherwise: builder or auditor. A reader does not meet it.</summary>
    public const string AnyRole = "admin";

    /// <summary>The policy of the few endpoints a reader may ask too: the declarations in force, and who the caller is.</summary>
    public const string Definitions = "definitions";

    /// <summary>
    /// The policy of the endpoints that put questions to people: anyone the token names. It is no role — which questions a
    /// person is asked is bounded by the groups their token names and by the records the MCP server shows them.
    /// </summary>
    public const string Anyone = "anyone";
}

/// <summary>
/// Wires the admin API: a bearer token for the admin API's own audience, from the configured issuer, and the person's roles
/// from the groups the token names. There is no browser session and no page. Configuration lives under <c>Saem:Admin</c>: <c>Ontology</c> (the catalog file),
/// <c>Identity</c> (<see cref="AdminIdentityOptions"/>) and <c>Roles</c> (<see cref="AdminRoleOptions"/>). Nothing here names a source
/// or a store: the admin API reads neither.
/// </summary>
public static class SaemAdmin
{
    /// <summary>Where the admin API answers that it is up, without a token (a probe carries none).</summary>
    public const string HealthPath = "/health";

    /// <summary>Adds the admin API's services, read from <paramref name="configuration"/>.</summary>
    public static IServiceCollection AddSaemAdmin(this IServiceCollection services, IConfiguration configuration)
    {
        var admin = configuration.GetSection("Saem:Admin");
        services.AddOptions<AdminIdentityOptions>()
            .Bind(admin.GetSection("Identity"), binder => binder.ErrorOnUnknownConfiguration = true)
            .Validate(
                i => !i.RequireHttpsMetadata || string.IsNullOrEmpty(i.Authority) || i.Authority.StartsWith("https://", StringComparison.OrdinalIgnoreCase),
                "Saem:Admin:Identity:Authority is reached over https, or RequireHttpsMetadata is set to false for a local development issuer.")
            .Validate(
                i => !string.IsNullOrEmpty(i.Authority) && !string.IsNullOrEmpty(i.Audience) && !string.IsNullOrEmpty(i.ClientId),
                "Saem:Admin:Identity names the trusted issuer (Authority), the admin API's audience (Audience) and its client there (ClientId, and ClientSecret when the issuer asks the client for one).")
            .ValidateOnStart();
        services.AddOptions<AdminCatalogOptions>()
            .Bind(admin)
            .Validate(c => !string.IsNullOrEmpty(c.Ontology), "Saem:Admin:Ontology names the catalog file the admin API shows.")
            .Validate(
                c => (c.Draft.Length > 0) == (c.Confirmations.Length > 0) && !string.Equals(c.Draft, c.Ontology, StringComparison.Ordinal),
                "Saem:Admin:Draft (a file other than the catalog) and Saem:Admin:Confirmations are set together or not at all.")
            .Validate(
                c => c.Proposals.Length == 0 || c.Draft.Length > 0,
                "Saem:Admin:Proposals are the proposals of the pass that wrote the draft: it needs Saem:Admin:Draft.")
            .Validate(
                c => c.SettledRecords.Length == 0 || c.Proposals.Length > 0,
                "Saem:Admin:SettledRecords records what the review took of the pass's proposals: it needs Saem:Admin:Proposals.")
            .ValidateOnStart();
        services.AddSingleton<IOntologyCatalog>(provider => new FileOntologyCatalog(provider.GetRequiredService<IOptions<AdminCatalogOptions>>().Value.Ontology));
        services.Configure<AdminLookupOptions>(admin.GetSection("Lookup"));
        services.AddOptions<AdminExecutors>()
            .Configure(executors =>
            {
                foreach (var group in admin.GetSection("Executors").GetChildren())
                {
                    executors[group.Key] = new AdminExecutorOptions { Address = group["Address"] ?? "", Secret = group["Secret"] ?? "", AllowPlainHttp = bool.TryParse(group["AllowPlainHttp"], out var plain) && plain };
                }
            })
            .Validate(executors => executors.Problem() is null, "Saem:Admin:Executors names each group's executor: an https Address (plain http only to this machine, or with AllowPlainHttp set) and a Secret of at least 24 characters.")
            .ValidateOnStart();
        services.AddHttpClient(nameof(HttpAdminExecutors));
        services.AddSingleton<IAdminExecutors, HttpAdminExecutors>();
        services.Configure<AdminCheckOptions>(admin);
        services.AddHttpClient(nameof(AdminIssuer));
        services.AddSingleton<AdminIssuer>();
        services.AddSingleton<IAdminLookups, McpAdminLookups>();
        services.AddOptions<AdminRoleOptions>()
            .Bind(admin.GetSection("Roles"), binder => binder.ErrorOnUnknownConfiguration = true)
            .Validate(r => r.Builders.Count > 0, "Saem:Admin:Roles:Builders names at least one group; an admin API that no one may use is a mistake, not a lock.")
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<AdminIdentityOptions>>((jwt, identity) =>
            {
                var id = identity.Value;
                jwt.Authority = id.Authority;
                jwt.Audience = id.Audience;
                jwt.RequireHttpsMetadata = id.RequireHttpsMetadata;
                jwt.MapInboundClaims = false;
                jwt.TokenValidationParameters.NameClaimType = "sub";
                jwt.TokenValidationParameters.RoleClaimType = ClaimTypes.Role;
                jwt.TokenValidationParameters.ValidateAudience = true;
                // A token past its expiry is not the person's say any more. The minute is for clocks that differ, not the library's five.
                jwt.TokenValidationParameters.ClockSkew = TimeSpan.FromMinutes(1);
            });
        services.AddTransient<IClaimsTransformation, GroupRoles>();
        services.AddAuthorizationBuilder()
            .AddPolicy(AdminRoles.AnyRole, policy => policy.RequireAuthenticatedUser().RequireRole(AdminRoles.Builder, AdminRoles.Auditor))
            .AddPolicy(AdminRoles.Definitions, policy => policy.RequireAuthenticatedUser().RequireRole(AdminRoles.Builder, AdminRoles.Auditor, AdminRoles.Reader))
            .AddPolicy(AdminRoles.Anyone, policy => policy.RequireAuthenticatedUser().RequireClaim("sub"))
            .AddPolicy(AdminRoles.Builder, policy => policy.RequireAuthenticatedUser().RequireRole(AdminRoles.Builder));
        return services;
    }

    /// <summary>The bearer token the request presents, or <see langword="null"/> when it presents none.</summary>
    internal static string? PresentedBearer(HttpRequest request) =>
        request.Headers.Authorization.ToString() is { } header && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header["Bearer ".Length..].Trim()
            : null;

    /// <summary>Maps the admin API under <c>/api</c>, and the health probe.</summary>
    public static WebApplication MapSaemAdmin(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.Use(async (http, next) =>
        {
            // The admin API answers with JSON and never with a page: nothing it sends is to be run, framed or sniffed as one.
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

        var api = app.MapGroup("/api").RequireAuthorization(AdminRoles.AnyRole).AddEndpointFilter(AdminBody.RefuseUnreadableText);
        // Mapped apart, so an endpoint added to the group above is closed to a reader until someone puts it here.
        var definitions = app.MapGroup("/api").RequireAuthorization(AdminRoles.Definitions).AddEndpointFilter(AdminBody.RefuseUnreadableText);
        CatalogApi.Map(definitions);
        CatalogConfirmApi.Map(api);
        CatalogDraftApi.Map(api);
        AuthoringReviewApi.Map(api);
        OverviewApi.Map(api);
        ExecutorsApi.Map(api);
        QuestionsApi.Map(app.MapGroup("/api").RequireAuthorization(AdminRoles.Anyone).AddEndpointFilter(AdminBody.RefuseUnreadableText));

        // A local graph is a lookup asked as the person looking: the answer, partition reports and refusals included, as
        // the MCP server gives it to that person — the admin API adds nothing and reads no source.
        api.MapPost("/graph/local", async (HttpContext http, IAdminLookups lookups, JsonElement call, CancellationToken ct) =>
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
        }).RequireAuthorization(AdminRoles.Builder);
        definitions.MapGet("/me", (ClaimsPrincipal user) => TypedResults.Ok(new Caller(
            user.FindFirstValue("sub") ?? "",
            [.. user.FindAll(ClaimTypes.Role).Select(c => c.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)])));
        return app;
    }
}

/// <summary>Who the admin API takes the caller to be.</summary>
/// <param name="Subject">The person, as the token's <c>sub</c> names them.</param>
/// <param name="Roles">The admin roles their groups hold.</param>
public sealed record Caller(string Subject, IReadOnlyList<string> Roles);

/// <summary>
/// Gives the caller the admin roles their token's groups hold — and only those: a role claim the token carries itself
/// is dropped, so no issuer setting can grant an admin role the mapping does not. A group the mapping does not name
/// holds none.
/// </summary>
internal sealed class GroupRoles(IOptions<AdminRoleOptions> roles) : IClaimsTransformation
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
        foreach (var (role, holders) in new[] { (AdminRoles.Builder, roles.Value.Builders), (AdminRoles.Auditor, roles.Value.Auditors), (AdminRoles.Reader, roles.Value.Readers) })
        {
            if (holders.Any(groups.Contains))
            {
                identity.AddClaim(new Claim(identity.RoleClaimType, role));
            }
        }

        return Task.FromResult(mapped);
    }
}
