using System.Text.Json;

namespace Saem.Admin;

/// <summary>
/// The members an admin API request body is read by. A body is read by name, so a member nobody reads is a typo
/// (<c>acknowledgeBreakng</c>), a field of another version, or an attempt to be someone else (<c>requestedBy</c>) — and in
/// every case the builder believes they said something. It is refused and named, never taken for «nothing said».
/// </summary>
internal static class AdminBody
{
    private const int NameShown = 64;

    /// <summary>The first member of <paramref name="body"/> that is not one of <paramref name="known"/> (compared as written), if it is an object.</summary>
    internal static string? Unknown(JsonElement body, IReadOnlyCollection<string> known)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var member in body.EnumerateObject())
        {
            if (!known.Contains(member.Name, StringComparer.Ordinal))
            {
                return member.Name;
            }
        }

        return null;
    }

    /// <summary>
    /// Refuses a request whose JSON body holds text that cannot be read: a string or a member name with half of a
    /// surrogate pair (<c>"\ud800"</c>) parses, and then every read of it throws. It is the sender's mistake, said once
    /// here for every route, so no handler meets it as a fault of its own.
    /// </summary>
    internal static async ValueTask<object?> RefuseUnreadableText(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        foreach (var argument in context.Arguments)
        {
            if (argument is JsonElement body && !IsReadable(body))
            {
                return TypedResults.Problem(
                    title: "The request cannot be read.",
                    detail: "The body holds half of a surrogate pair, which is not text. Send the whole character or leave it out.",
                    statusCode: StatusCodes.Status400BadRequest);
            }
        }

        return await next(context).ConfigureAwait(false);
    }

    private static bool IsReadable(JsonElement element)
    {
        try
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    _ = element.GetString();
                    return true;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        if (!IsReadable(item))
                        {
                            return false;
                        }
                    }

                    return true;
                case JsonValueKind.Object:
                    foreach (var member in element.EnumerateObject())
                    {
                        _ = member.Name;
                        if (!IsReadable(member.Value))
                        {
                            return false;
                        }
                    }

                    return true;
                default:
                    return true;
            }
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>What the refusal says: which member nobody reads, and the members that are.</summary>
    internal static string Refusal(string member, IReadOnlyCollection<string> known)
    {
        var shown = member.Length > NameShown ? member[..NameShown] + "…" : member;
        return known.Count == 0
            ? $"{shown} is not read here: this takes no members."
            : $"{shown} is not read here; the members are: {string.Join(", ", known)}.";
    }
}
