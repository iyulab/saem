using System.Net.Http.Headers;

namespace Saem.Materialization.Cli;

/// <summary>The client a run speaks to the group's Formbase with.</summary>
internal static class GroupStore
{
    /// <summary>A client for <paramref name="store"/>, sending <paramref name="token"/> (one of the store's access keys) as a bearer token when there is one.</summary>
    public static HttpClient Client(Uri store, string? token)
    {
        // No clock of the client's own: what a pass asks of the store takes as long as the pass has rows to change — projecting
        // what it filed above all — and a call given up on at a fixed time is abandoned in the store and asked again from the
        // start by the next pass, which gives up at the same place. A call ends when the store answers, when the connection
        // breaks, or when the job is cancelled.
        var client = new HttpClient { BaseAddress = store, Timeout = Timeout.InfiniteTimeSpan };
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }
}
