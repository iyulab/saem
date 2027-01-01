using Xunit;

namespace Saem.Mcp.Tests;

/// <summary>
/// A server that cannot serve what its settings say does not start, and says which setting it is: found later, it is found by the
/// first person who asks, as an error that is not theirs.
/// </summary>
public sealed class SettingsCheckTests
{
    private static Dictionary<string, string?> Settings(params string[] more)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Saem:Identity:Authority"] = TestServer.Issuer,
            ["Saem:Identity:Audience"] = TestServer.Audience,
            ["Saem:Sources:OData:plan:Url"] = "https://plan.test/odata/",
            ["Saem:Sources:OData:plan:TokenEndpoint"] = "/token",
            ["Saem:Sources:OData:plan:ClientId"] = "saem",
            ["Saem:Sources:OData:plan:ClientSecret"] = "not-to-be-told",
            ["Saem:Sources:Declared:plan:Group"] = "plant",
        };
        foreach (var pair in more)
        {
            var (name, value) = (pair.Split('=', 2)[0], pair.Split('=', 2)[1]);
            settings[name] = value;
        }

        return settings;
    }

    [Fact]
    public async Task Settings_that_name_everything_start()
    {
        await using var server = await TestServer.StartAsync("[]", Settings("Saem:Sources:Declared:plan:Accounts:0=nightly", "Saem:Admin:Ontology=x.json"));

        Assert.NotNull(server.Endpoint);
    }

    [Theory]
    [InlineData("Saem:Sources:Declared:plan:Group=", "Sources:Declared:plan:Group")] // a source that cannot tell people apart, declared to no one
    [InlineData("Saem:Sources:Declared:plan:Acounts:0=nightly", "Acounts")]
    [InlineData("Saem:Source:Sqlite:log=/data/log.db", "Saem:Source")]
    [InlineData("Saem:Sources:Sqllite:log=/data/log.db", "Sqllite")]
    [InlineData("Saem:Records:MaxRecord=5", "MaxRecord")]
    [InlineData("Saem:Identity:Authority=http://issuer.test/rig", "HTTPS")]
    [InlineData("Saem:Sources:Projections:forms:Url=formbase", "Projections:forms:Url")]
    [InlineData("Saem:Materialization:Groups:g:Url=http://store.test/", "BaseIri")]
    public async Task A_setting_that_cannot_be_served_or_is_none_is_named_at_start(string setting, string named)
    {
        var refused = await Record.ExceptionAsync(() => TestServer.StartAsync("[]", Settings(setting)));

        Assert.NotNull(refused);
        Assert.Contains(named, refused.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("not-to-be-told", refused.ToString(), StringComparison.Ordinal);
    }
}
