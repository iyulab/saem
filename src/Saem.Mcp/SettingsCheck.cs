using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Saem.Query;

namespace Saem.Mcp;

/// <summary>
/// At start, refuses settings no request could be served by, or that would be passed over in silence: a source, a group's store
/// or a projection that is not wholly named, an issuer that cannot be asked, and a name under <c>Saem</c> that is no setting — a declaration
/// misspelled is a declaration not made. Each of them is otherwise found by the first person who asks. What it is given is built when
/// the host starts, and building it is the check.
/// </summary>
internal sealed class SettingsCheck(IConfiguration configuration, ISourceLogins sources, IGroupStores stores, IProjectionStates projections, IOptionsMonitor<JwtBearerOptions> bearer) : IHostedService
{
    // Admin is the admin API's own, which a deployment may keep in the same file.
    private static readonly string[] Names = ["Ontology", "Identity", "Sources", "Materialization", "Lookup", "Records", "Audit", "Admin"];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = (sources, stores, projections, bearer.Get(JwtBearerDefaults.AuthenticationScheme));
        var unknown = configuration.GetSection("Saem").GetChildren().Select(s => s.Key).Except(Names, StringComparer.OrdinalIgnoreCase).ToList();
        return unknown.Count == 0
            ? Task.CompletedTask
            : throw new InvalidOperationException($"No such setting: {string.Join(", ", unknown.Select(n => "Saem:" + n))}. Under Saem there are {string.Join(", ", Names)}.");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
