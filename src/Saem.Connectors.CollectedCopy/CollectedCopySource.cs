using Saem.Query;

namespace Saem.Connectors.CollectedCopy;

/// <summary>
/// One service that answers reads from its own copy of tables it collected from other systems. The service gives each
/// application a key and cannot tell people apart, so a session sees every row the key may read — which is why a deployment
/// attaches one only by declaring the group that may see it whole. A system whose rules differ from person to person is not
/// read this way: its own rules are in no copy.
/// <para>
/// The service is asked <c>GET datasets/{table}/items</c> with a bearer key, conditions as <c>{column}=eq.{value}</c> and pages
/// followed by <c>after</c>; a page holds <c>items</c> (each with its <c>content</c>), <c>next</c>, <c>more</c> and
/// <c>currentAsOf</c>, the time up to which the copy has caught up with its source.
/// </para>
/// </summary>
public sealed class CollectedCopySource
{
    private readonly HttpClient _http;

    /// <summary>
    /// A source at <paramref name="http"/>'s base address. The caller owns the client and shares it across lookups; the key is
    /// given with <see cref="As"/>, so a client that already carries an <c>Authorization</c> header is refused.
    /// </summary>
    /// <exception cref="ArgumentException">The client has no base address, or carries a credential.</exception>
    public CollectedCopySource(HttpClient http)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (http.BaseAddress is null)
        {
            throw new ArgumentException("A source's client says where the service is: set its base address.", nameof(http));
        }

        if (http.DefaultRequestHeaders.Authorization is not null)
        {
            throw new ArgumentException("A source's client says where it is, not who reads: leave out the Authorization header.", nameof(http));
        }

        _http = http;
    }

    /// <summary>Opens sessions with the application key <paramref name="key"/> returns, asked for once when the session opens.</summary>
    public SourceOpener As(SecretProvider key)
    {
        ArgumentNullException.ThrowIfNull(key);

        return async cancellationToken =>
        {
            var presented = await key(cancellationToken).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(presented)
                ? throw new CollectedCopyException("The key provider returned no key; the session was not opened.")
                : new CollectedCopySession(_http, presented);
        };
    }
}
