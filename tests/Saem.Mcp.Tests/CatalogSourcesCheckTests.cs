using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Saem.Ontology;
using Xunit;

namespace Saem.Mcp.Tests;

/// <summary>The start-up check says what the deployment cannot answer — and says it only when it cannot: a system any kind of source is set for is configured.</summary>
public sealed class CatalogSourcesCheckTests : IDisposable
{
    private const string Catalog = """
        [
          { "kind": "entityType", "name": "Item", "system": "erp", "table": "items", "key": "item_no", "fields": { "name": "item_name" } },
          { "kind": "entityType", "name": "WorkOrder", "system": "mes", "table": "work_orders", "key": "wo_no", "fields": { "item": "item_code" } },
          { "kind": "relation", "name": "orders_item", "from": "WorkOrder", "via": "item", "to": "Item" }
        ]
        """;

    private readonly string _file = Path.GetTempFileName();

    public void Dispose() => File.Delete(_file);

    private async Task<List<string>> WarningsAsync(SourceOptions sources, string catalog = Catalog)
    {
        await File.WriteAllTextAsync(_file, catalog, TestContext.Current.CancellationToken);
        var logger = new Capturing();
        await new CatalogSourcesCheck(new FileOntologyCatalog(_file), Options.Create(sources), logger).StartAsync(TestContext.Current.CancellationToken);
        return logger.Warnings;
    }

    [Fact]
    public async Task A_system_with_no_source_of_any_kind_is_warned_about()
    {
        var sources = new SourceOptions();
        sources.Postgres["erp"] = "Host=erp";

        var warnings = await WarningsAsync(sources);

        Assert.Single(warnings);
        Assert.Contains("'mes'", warnings[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_system_whose_source_logs_in_with_the_persons_token_is_configured_too()
    {
        var sources = new SourceOptions();
        sources.Postgres["erp"] = "Host=erp";
        sources.MySqlToken["mes"] = new MySqlTokenSourceOptions { ConnectionString = "Server=mes;Database=mes", Audience = "mes-aud" };

        Assert.Empty(await WarningsAsync(sources));
    }

    /// <summary>Two ways to one table are told apart by what the copy says it is a copy of, so a copy that does not say is pointed out.</summary>
    [Fact]
    public async Task A_type_read_from_a_collected_copy_that_does_not_say_what_it_is_a_copy_of_is_warned_about()
    {
        var sources = new SourceOptions();
        sources.Postgres["mes"] = "Host=mes";
        sources.CollectedCopies["erp"] = new CollectedCopyOptions { Url = "http://copies", Key = "k" };

        Assert.Contains("'Item'", Assert.Single(await WarningsAsync(sources)), StringComparison.Ordinal);
        Assert.Empty(await WarningsAsync(sources, Catalog.Replace("\"table\": \"items\",", "\"table\": \"items\", \"copyOf\": { \"system\": \"plan\", \"table\": \"Items\" },", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_table_of_a_projected_system_with_no_form_type_is_warned_about()
    {
        var sources = new SourceOptions();
        sources.Postgres["erp"] = "Host=erp";
        sources.Postgres["mes"] = "Host=mes";
        var mes = new ProjectionSourceOptions { Url = "http://formbase" };
        sources.Projections["mes"] = mes;

        var warnings = await WarningsAsync(sources);

        var warning = Assert.Single(warnings);
        Assert.Contains("'mes'.'work_orders'", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_projected_system_whose_tables_all_name_a_form_type_is_not_warned_about()
    {
        var sources = new SourceOptions();
        sources.Postgres["erp"] = "Host=erp";
        sources.Postgres["mes"] = "Host=mes";
        var mes = new ProjectionSourceOptions { Url = "http://formbase" };
        mes.FormTypes["work_orders"] = "work-order";
        sources.Projections["mes"] = mes;

        Assert.Empty(await WarningsAsync(sources));
    }

    private sealed class Capturing : ILogger<CatalogSourcesCheck>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
