using System.Text.Json;
using Saem.Contracts;
using Saem.Ontology;
using Saem.Query;

namespace Saem.Materialization.Cli;

/// <summary>
/// <c>saem-materialize draft</c>: a first ontology file from what a source says it holds. It writes down what a person would
/// otherwise copy by hand — tables, keys, columns and which of them hold a number or a date — and leaves out what the source does not say:
/// what things are called, which columns lead to which table.
/// </summary>
internal static class DraftRun
{
    public const string Usage = """
        saem-materialize draft — write a first ontology file from what a source says it holds.

        Usage:
          saem-materialize draft --sources <file> --system <name> --out <file> [--tables <name,name,…>]

          --sources <file>               As for a pass: system -> how the account reads it (saem-materialize --help). Its
                                         secret comes from SAEM_SOURCE_SECRET_<SYSTEM>.
          --system <name>                The system to describe: one that is read over OData, whose metadata says what it holds.
          --out <file>                   Where the draft goes. A file that is there is not replaced.
          --tables <name,name,…>         Only these tables, as the source spells them; omitted, every table it lists.

        No row is read and no model is asked. Each table becomes an entity type with the table's name, its key and every
        column a field can give. What the source does not say is for a person to add before the draft is used: the
        names people use, the relations, the units — and what to leave out, since every field declared is one that can be
        asked for. Then run saem-materialize check.
        """;

    /// <summary>What a draft is told.</summary>
    /// <exception cref="MaterializeUsageException">The command line is incomplete or malformed.</exception>
    public static (string Sources, string System, string Out, IReadOnlyList<string>? Tables) Parse(IReadOnlyList<string> args)
    {
        var given = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i += 2)
        {
            if (args[i] is not ("--sources" or "--system" or "--out" or "--tables"))
            {
                throw new MaterializeUsageException($"Unknown argument '{args[i]}'.");
            }

            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                throw new MaterializeUsageException($"{args[i]} needs a value.");
            }

            if (!given.TryAdd(args[i], args[i + 1]))
            {
                throw new MaterializeUsageException($"{args[i]} is given twice.");
            }
        }

        return (given.GetValueOrDefault("--sources") ?? throw new MaterializeUsageException("--sources names how the account reads each system."),
            given.GetValueOrDefault("--system") ?? throw new MaterializeUsageException("--system names the system to describe."),
            given.GetValueOrDefault("--out") ?? throw new MaterializeUsageException("--out names the file the draft goes to."),
            given.GetValueOrDefault("--tables")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    /// <summary>The draft of <paramref name="system"/>, and a line on <paramref name="output"/> for everything left out of it.</summary>
    /// <exception cref="MaterializeUsageException">No such system is in the sources file, or its source does not say what it holds.</exception>
    public static async Task<Ontology.Ontology> RunAsync(
        IReadOnlyDictionary<string, SourceOpener> openers, string system, IReadOnlyList<string>? tables, TextWriter output, CancellationToken cancellationToken)
    {
        if (!openers.TryGetValue(system, out var open))
        {
            throw new MaterializeUsageException($"The sources file has no account for '{system}'. It has {(openers.Count == 0 ? "none" : string.Join(", ", openers.Keys))}.");
        }

        await using var session = await open(cancellationToken).ConfigureAwait(false);
        if (session is not ISelfDescribingSource source)
        {
            throw new MaterializeUsageException($"'{system}' is not a source a draft is made from: only one read over OData says what it holds.");
        }

        var listed = tables ?? await source.ListTablesAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new MaterializeUsageException($"'{system}' does not list its tables to this account: name them with --tables.");
        var types = new List<Declaration>();
        foreach (var name in listed)
        {
            var table = await source.DescribeTableAsync(name, cancellationToken).ConfigureAwait(false);
            if (table.Key.Count == 0)
            {
                await output.WriteLineAsync($"  left out {name}: the source names no key for it".AsMemory(), cancellationToken).ConfigureAwait(false);
                continue;
            }

            var type = TypeOf(system, table);
            types.Add(type);
            var without = table.Columns.Where(c => c.Holds == ColumnHolds.Other).Select(c => c.Name).ToList();
            await output.WriteLineAsync($"  {name}: key {string.Join(", ", table.Key)}, {type.Fields.Count} fields{(without.Count == 0 ? "" : $"; left out {string.Join(", ", without)}, which no field gives")}".AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        return Ontology.Ontology.Create(types);
    }

    private static EntityTypeDeclaration TypeOf(string system, DescribedTable table)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var kinds = new Dictionary<string, FieldKind>(StringComparer.Ordinal);
        var given = table.Columns.Where(c => c.Holds != ColumnHolds.Other).ToList();
        var spelled = given.CountBy(c => JsonNamingPolicy.CamelCase.ConvertName(c.Name)).ToDictionary(StringComparer.Ordinal);
        foreach (var column in given)
        {
            // Two columns may differ by the case of their first letter alone: those keep the source's spelling.
            var usual = JsonNamingPolicy.CamelCase.ConvertName(column.Name);
            var field = spelled[usual] > 1 ? column.Name : usual;
            fields.Add(field, column.Name);
            if (column.Holds is ColumnHolds.Number or ColumnHolds.Date)
            {
                kinds.Add(field, column.Holds == ColumnHolds.Number ? FieldKind.Number : FieldKind.Date);
            }
        }

        return new EntityTypeDeclaration(table.Name, system, table.Name, new KeyParts(table.Key), fields) { Kinds = kinds.Count == 0 ? null : kinds };
    }
}
