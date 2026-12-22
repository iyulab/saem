using System.Net;

namespace Saem.Connectors.OData;

/// <summary>
/// The service refused or failed a read, its model does not hold what the declarations name, or it gave no token — as distinct
/// from a read that found no row, which is an empty answer. It names sets and columns, and carries none of the service's words.
/// </summary>
public sealed class ODataSourceException : Exception
{
    public ODataSourceException()
    {
    }

    public ODataSourceException(string message)
        : base(message)
    {
    }

    public ODataSourceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public ODataSourceException(string message, HttpStatusCode status)
        : base(message)
    {
        Status = status;
    }

    /// <summary>The status the service answered with, when it answered.</summary>
    public HttpStatusCode? Status { get; }
}
