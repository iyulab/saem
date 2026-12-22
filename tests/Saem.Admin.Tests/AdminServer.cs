using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Saem.Admin.Tests;

/// <summary>The admin API on a loopback port, trusting a test issuer whose signing key the test holds.</summary>
internal sealed class AdminServer : IAsyncDisposable
{
    internal const string Issuer = "https://issuer.test/rig";
    internal const string Audience = "saem-admin";

    private static readonly SymmetricSecurityKey Key = new(Encoding.UTF8.GetBytes("a-test-only-signing-key-of-at-least-256-bits!!"));

    private readonly WebApplication _app;

    private AdminServer(WebApplication app) => _app = app;

    /// <summary>The catalog file the admin API reads — the test may rewrite it; it is read on every request.</summary>
    public string OntologyFile { get; private init; } = "";

    public Uri Address => new(_app.Urls.First() + "/");

    /// <summary>Every route the admin API maps, as the host registers them.</summary>
    public IReadOnlyList<Microsoft.AspNetCore.Routing.RouteEndpoint> Endpoints =>
        _app.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>().ToList();

    /// <summary>
    /// The admin API with the identity and roles settings only — no source and no store is configured, so whatever it
    /// serves it serves without either.
    /// </summary>
    public static async Task<AdminServer> StartAsync(string? builders = "ontology-builders", string? liveIssuer = null, string ontologyJson = "[]", Action<IServiceCollection>? configure = null, IReadOnlyDictionary<string, string?>? settings = null)
    {
        var ontologyFile = Path.GetTempFileName();
        await File.WriteAllTextAsync(ontologyFile, ontologyJson);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Saem:Admin:Identity:Authority"] = liveIssuer ?? Issuer,
            ["Saem:Admin:Identity:RequireHttpsMetadata"] = liveIssuer is null ? "true" : "false",
            ["Saem:Admin:Identity:Audience"] = Audience,
            ["Saem:Admin:Identity:ClientId"] = "saem-admin",
            ["Saem:Admin:Identity:ClientSecret"] = "rig-local-only",
            ["Saem:Admin:Roles:Auditors:0"] = "privacy-office",
            ["Saem:Admin:Roles:Readers:0"] = "ontology-readers",
            ["Saem:Admin:Ontology"] = ontologyFile,
        });
        if (settings is not null)
        {
            builder.Configuration.AddInMemoryCollection(settings);
        }

        if (builders is not null)
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Saem:Admin:Roles:Builders:0"] = builders });
        }
        builder.Services.AddSaemAdmin(builder.Configuration);
        configure?.Invoke(builder.Services);
        if (liveIssuer is null)
        {
            builder.Services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, jwt =>
            {
                var configuration = new OpenIdConnectConfiguration { Issuer = Issuer, TokenEndpoint = Issuer + "/token" };
                configuration.SigningKeys.Add(Key);
                jwt.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
            });
        }

        var app = builder.Build();
        app.MapSaemAdmin();
        await app.StartAsync();
        return new AdminServer(app) { OntologyFile = ontologyFile };
    }

    public HttpClient Client(string? token = null, HttpMessageHandler? handler = null)
    {
        var client = handler is null ? new HttpClient { BaseAddress = Address } : new HttpClient(handler) { BaseAddress = Address };
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    public static string Token(string subject, string[]? groups = null, string audience = Audience, Dictionary<string, object>? more = null, DateTime? expires = null) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            Claims = new Dictionary<string, object>(more ?? []) { ["sub"] = subject, ["groups"] = groups ?? [] },
            NotBefore = DateTime.UtcNow.AddHours(-1),
            Expires = expires ?? DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256),
        });

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        File.Delete(OntologyFile);
    }
}
