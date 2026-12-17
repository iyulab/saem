using System.Net;

namespace Saem.Connectors.CollectedCopy;

/// <summary>
/// The service refused or failed a read of the copy — as distinct from a read that found no row, which is an empty answer. A
/// copy that cannot answer yet (one never collected to its end, say) is this, never an empty answer.
/// </summary>
public sealed class CollectedCopyException : Exception
{
    public CollectedCopyException()
    {
    }

    public CollectedCopyException(string message)
        : base(message)
    {
    }

    public CollectedCopyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public CollectedCopyException(string message, HttpStatusCode status, string? code = null)
        : base(message)
    {
        Status = status;
        Code = code;
    }

    /// <summary>The status the service answered with, when it answered.</summary>
    public HttpStatusCode? Status { get; }

    /// <summary>The service's own name for why it did not answer (the problem's <c>code</c>), when it gave one.</summary>
    public string? Code { get; }
}
