using Saem.Tests.Shared;
using Xunit;

namespace Saem.Connectors.Sqlite.Tests;

public class TwoColumnKeyTests
{
    /// <summary>An entity two columns name together is asked for, led to, and led from by both — in a file whose steps repeat each column's values.</summary>
    [Fact]
    public async Task An_entity_two_columns_name_is_asked_for_led_to_and_led_from()
    {
        var ct = TestContext.Current.CancellationToken;
        var steps = string.Join(", ", TwoColumnKeyQuestions.Steps.Select(s => $"({s.Line}, {s.Op}, '{s.Name}')"));
        var results = string.Join(", ", TwoColumnKeyQuestions.Results.Select(r => $"('{r.Id}', {r.Line}, {r.Op?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "NULL"}, {r.Good})"));
        using var file = new SqliteFile($"""
            CREATE TABLE steps (line_id INTEGER, op_no INTEGER, name TEXT, PRIMARY KEY (line_id, op_no));
            CREATE TABLE results (id TEXT PRIMARY KEY, line_id INTEGER, op_no INTEGER, good INTEGER);
            INSERT INTO steps VALUES {steps};
            INSERT INTO steps VALUES (9, NULL, 'unnumbered');
            INSERT INTO results VALUES {results};
            """);

        await TwoColumnKeyQuestions.AskAsync(TwoColumnKeyQuestions.Ontology("steps", "results"), new SqliteSource(file.Path).Open(), ct);
    }
}
