using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Saem.Console.Tests;

/// <summary>The console's issuer client with its token endpoint answered by <c>handler</c> — no discovery, no network.</summary>
internal static class TestIssuer
{
    public const string IssuerName = "https://issuer.test";

    public const string TokenEndpoint = "https://issuer.test/token";

    /// <param name="handler">Answers the issuer's endpoints.</param>
    /// <param name="clientId">The console's client at the issuer.</param>
    /// <param name="clientSecret">The console's secret there.</param>
    public static ConsoleIssuer For(HttpMessageHandler handler, string clientId = "saem-console", string clientSecret = "")
    {
        var configuration = new OpenIdConnectConfiguration { Issuer = IssuerName, TokenEndpoint = TokenEndpoint };
        return new(
            new Clients(handler),
            new Monitor(new JwtBearerOptions { ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration) }),
            Options.Create(new ConsoleIdentityOptions { ClientId = clientId, ClientSecret = clientSecret }));
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Monitor(JwtBearerOptions options) : IOptionsMonitor<JwtBearerOptions>
    {
        public JwtBearerOptions CurrentValue => options;

        public JwtBearerOptions Get(string? name) => options;

        public IDisposable? OnChange(Action<JwtBearerOptions, string?> listener) => null;
    }
}
