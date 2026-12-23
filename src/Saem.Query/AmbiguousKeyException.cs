namespace Saem.Query;

/// <summary>
/// A source returned more than one row for one key of the column an entity type declares as its key. The declaration
/// and the data disagree: the source did not fail, and nothing was refused — but no row is the entity, so nothing is
/// stated. The message names the type and its key column, never the key asked for: a business key is not for a log.
/// </summary>
public sealed class AmbiguousKeyException : Exception
{
    public AmbiguousKeyException()
    {
    }

    public AmbiguousKeyException(string message)
        : base(message)
    {
    }

    public AmbiguousKeyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for <paramref name="type"/>, whose declared key column is <paramref name="keyColumn"/>.</summary>
    public AmbiguousKeyException(string type, string keyColumn)
        : base($"The ontology declares '{keyColumn}' as the key of '{type}', but the source returned more than one row for one key. "
            + "This is a mismatch between the declaration and the data — not a failure of the source and not a refusal: nothing is stated, and the declaration or the data is what to correct.")
    {
        Type = type;
        KeyColumn = keyColumn;
    }

    /// <summary>The entity type whose key is not one row's.</summary>
    public string? Type { get; }

    /// <summary>The column the type declares as its key.</summary>
    public string? KeyColumn { get; }
}
