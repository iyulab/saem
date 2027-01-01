using System.Security.Claims;
using System.Text.Json;

namespace Saem.Mcp;

/// <summary>
/// Who a request is for, as its token says: the person (<c>sub</c>), the groups the issuer puts them in
/// (<c>groups</c>) and, when an agent obtained the token on that person's behalf, the agent (the
/// <c>sub</c> of the RFC 8693 <c>act</c> claim). Read from the validated token only — never from the
/// tool's arguments. The groups decide which materialized partitions the person reads: the
/// identity provider says who is in which group, saem keeps no table of people.
/// </summary>
/// <param name="Subject">The person the lookup is run for.</param>
/// <param name="Actor">The agent acting for them, or <see langword="null"/> when the person called directly.</param>
public sealed record Person(string Subject, string? Actor)
{
    /// <summary>The person's groups, in name order; empty when the token names none.</summary>
    public IReadOnlyList<string> Groups { get; init; } = [];

    /// <summary>
    /// Whether the token can be one a service account obtained for itself (client credentials): nobody acts for anybody in it, and
    /// where it says which application it was issued to (<c>client_id</c>, or <c>azp</c>), that is the subject. A person's token says
    /// the application they signed in through, which is not the person.
    /// </summary>
    public bool IsForItself { get; init; }

    /// <summary>
    /// The delegation the agent acts under: the token the issuer gave it for this person (its <c>jti</c>) and the issuer
    /// (<c>iss</c>) — named by the authority that granted it, not asserted by the agent. Null when the person called
    /// directly, or the token has no id.
    /// </summary>
    public Delegation? Delegation { get; init; }

    /// <summary>
    /// Reads the person from a validated token's claims, or returns <see langword="null"/> when the token names nobody:
    /// it has no <c>sub</c>, or it has an <c>act</c> claim that does not name an agent. A delegation that cannot be read
    /// is not a direct call — read as one, the call would run as the person with the agent gone from the audit.
    /// </summary>
    public static Person? From(ClaimsPrincipal? user)
    {
        var subject = user?.FindFirst("sub")?.Value;
        if (string.IsNullOrEmpty(subject))
        {
            return null;
        }

        string? actor = null;
        if (user!.FindFirst("act") is { } act && (actor = ActorOf(act.Value)) is null)
        {
            return null;
        }

        return new Person(subject, actor)
        {
            Groups = [.. user.FindAll("groups").Select(c => c.Value).Where(g => g.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            IsForItself = actor is null && user.FindAll("client_id").Concat(user.FindAll("azp")).All(c => c.Value == subject),
            Delegation = actor is not null && user.FindFirst("jti")?.Value is { Length: > 0 } id ? new Delegation(id, user.FindFirst("iss")?.Value) : null,
        };
    }

    /// <summary>The same person, actor and groups.</summary>
    public bool Equals(Person? other) =>
        other is not null && Subject == other.Subject && Actor == other.Actor && Groups.SequenceEqual(other.Groups, StringComparer.Ordinal);

    public override int GetHashCode() => HashCode.Combine(Subject, Actor, Groups.Count);

    private static string? ActorOf(string? act)
    {
        if (string.IsNullOrEmpty(act))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(act);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("sub", out var sub)
                && sub.ValueKind == JsonValueKind.String
                && sub.GetString() is { Length: > 0 } agent
                ? agent
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>A delegation an agent acts under, as the token that carries it names it.</summary>
/// <param name="Id">The token's id (<c>jti</c>), the same for every call made with it.</param>
/// <param name="Issuer">Who issued it (<c>iss</c>), or null when the token does not say.</param>
public sealed record Delegation(string Id, string? Issuer);
