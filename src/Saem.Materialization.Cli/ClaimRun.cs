namespace Saem.Materialization.Cli;

/// <summary>
/// <c>saem-materialize claim</c>: an operator's word that a store is a group's, where the store cannot say so itself — it
/// was written before stores named their group, or its group was renamed.
/// </summary>
internal static class ClaimRun
{
    public const string Usage = """
        saem-materialize claim — say that a store is a group's.

        Usage:
          saem-materialize claim --group <name> --store <url> [--from <name>] [--store-namespace <name>]

          --group <name>                 The group, as people's tokens name it in their groups claim.
          --store <url>                  The Formbase that is this group's.
          --from <name>                  The group the store names now, when it names another: a group that was renamed
                                         keeps its store.
          --store-namespace <name>       The Formbase namespace; omitted, the instance's own.

        Environment:
          SAEM_STORE_TOKEN               One of the store Formbase's access keys, sent as a bearer token.

        A store names its group, and a pass, a comparison or a lookup set up with another group's store is refused. The
        first pass marks a store that holds nothing. A store that holds something and names no group is not marked by a
        pass — its edges could be another group's, which the pass would retire — so its operator claims it once. Nothing
        else in the store changes.
        """;

    /// <exception cref="MaterializeUsageException">The command line is incomplete or malformed.</exception>
    public static ClaimOptions Parse(IReadOnlyList<string> args, Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(environment);

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg is not ("--group" or "--store" or "--from" or "--store-namespace"))
            {
                throw new MaterializeUsageException($"Unknown argument '{arg}'.");
            }

            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                throw new MaterializeUsageException($"{arg} needs a value.");
            }

            if (!values.TryAdd(arg, args[++i]))
            {
                throw new MaterializeUsageException($"{arg} is given more than once.");
            }
        }

        return new ClaimOptions(
            Required("--group"),
            MaterializeOptions.HttpAddress(Required("--store"), "--store"),
            values.GetValueOrDefault("--from"),
            values.GetValueOrDefault("--store-namespace"),
            environment(MaterializeOptions.StoreTokenVariable) is { Length: > 0 } token ? token : null);

        string Required(string name) =>
            values.TryGetValue(name, out var value) ? value : throw new MaterializeUsageException($"{name} is required.");
    }

    /// <exception cref="GroupMarkException">The store names another group than <c>--from</c> says.</exception>
    public static async Task RunAsync(ClaimOptions options, HttpClient store, TextWriter output, CancellationToken cancellationToken)
    {
        var before = await new GroupMark(options.Group, store, options.StoreNamespace).ClaimAsync(options.From, cancellationToken).ConfigureAwait(false);
        await output.WriteLineAsync(
            before == options.Group ? $"group {options.Group}: the store is already this group's."
            : before is null ? $"group {options.Group}: the store named no group and is now this group's."
            : $"group {options.Group}: the store was the group {before}'s and is now this group's.", cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>What one <c>saem-materialize claim</c> is told.</summary>
internal sealed record ClaimOptions(string Group, Uri Store, string? From, string? StoreNamespace, string? StoreToken);
