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

    public CollectedCopyException(string message, HttpStatusCode status, string? code = null, string? fault = null)
        : base(message)
    {
        Status = status;
        Code = code;
        Fault = fault;
    }

    /// <summary>The status the service answered with, when it answered.</summary>
    public HttpStatusCode? Status { get; }

    /// <summary>The service's own name for why it did not answer (the problem's <c>code</c>), when it gave one.</summary>
    public string? Code { get; }

    /// <summary>
    /// What the service says is wrong with a read it does not answer as asked (the problem's <c>fault</c>), when it says:
    /// the read is not one the dataset offers, is not written as the service reads it, or asks for more than one read gives.
    /// </summary>
    public string? Fault { get; }
}
