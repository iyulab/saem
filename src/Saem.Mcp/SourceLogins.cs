using Microsoft.Extensions.Options;
using Saem.Connectors.CollectedCopy;
using Saem.Connectors.MorphDb;
using Saem.Connectors.MySql;
using Saem.Connectors.OData;
using Saem.Connectors.Postgres;
using Saem.Connectors.Sqlite;
using Saem.Query;

namespace Saem.Mcp;

/// <summary>
/// How a request's person logs in to the source systems. Each source logs the person in the way it
/// can: a source that takes the person's token gets one exchanged for it; one that cannot yet takes a
/// password login of the person's own. The tool does not change between the two.
/// </summary>
public interface ISourceLogins
{
    /// <summary>
    /// The sessions <paramref name="person"/> reads through for one lookup, one opener per source system
    /// they can log in to. <paramref name="token"/> is the token the request presented, from which a
    /// source's own token is exchanged. Each session carries <paramref name="lookupId"/> where the source
    /// can log it, so the source's record of the login can be matched to the request.
    /// </summary>
    ISourceSessions SessionsFor(Person person, PresentedToken token, string lookupId);
}

/// <summary>Where the deployment's source systems are, and how each person logs in to them.</summary>
public sealed class SourceOptions
{
    /// <summary>PostgreSQL sources, by the system name the ontology declares: connection strings without a login.</summary>
    public Dictionary<string, string> Postgres { get; } = new(StringComparer.Ordinal);

    /// <summary>MySQL sources, by the system name the ontology declares: connection strings without a login.</summary>
    public Dictionary<string, string> MySql { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// MySQL sources that take the person's token as the login, by the system name the ontology declares. The
    /// source's account for a person is named by the token's subject (<see cref="MySqlTokenSourceOptions"/>), so
    /// it needs no per-person configuration either.
    /// </summary>
    public Dictionary<string, MySqlTokenSourceOptions> MySqlToken { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// MorphDB sources, by the system name the ontology declares. Each is read with a token exchanged
    /// for its audience (<see cref="TokenExchange"/>), so it needs no per-person configuration.
    /// </summary>
    public Dictionary<string, MorphDbSourceOptions> MorphDb { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The systems whose tables are a Formbase's projections, by system name: an answer read from such a table, or
    /// refused at it, says when its projection is behind the documents (<see cref="ProjectionSourceOptions"/>).
    /// </summary>
    public Dictionary<string, ProjectionSourceOptions> Projections { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// SQLite sources, by the system name the ontology declares: the path of the database file. SQLite has no logins, so
    /// each must also be declared under <see cref="Declared"/> — the group that may see it whole.
    /// </summary>
    public Dictionary<string, string> Sqlite { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Copies collected from other systems and served over HTTP, by the system name the ontology declares. The service gives an
    /// application a key and knows no people, so each must also be declared under <see cref="Declared"/> — the group that may see
    /// it whole. Data meant for different groups is configured as one system for each, with a key that reads only its own.
    /// </summary>
    public Dictionary<string, CollectedCopyOptions> CollectedCopies { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Applications read through their own OData (v4) interface, by the system name the ontology declares. One that names an
    /// <see cref="ODataSourceOptions.Audience"/> is read as the person asking, with a token exchanged for it (<see cref="TokenExchange"/>),
    /// and decides itself what that person is shown. One read with an account is read the same whoever asks, so it must also be declared
    /// under <see cref="Declared"/> — the group that may see whole what the account reads. An application that shows people different
    /// rows is not attached with an account that sees them all.
    /// </summary>
    public Dictionary<string, ODataSourceOptions> OData { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Sources that cannot tell one person from another, by system name — one login reads everything, so there are no
    /// person's rules for saem to read through. Each is attached only by declaring who may see it whole, a group or
    /// service accounts (<see cref="DeclaredSourceOptions"/>): they read it through the declared login, and anyone else is shown
    /// nothing of it. A source that does tell people apart is not declared; it is read as each person.
    /// </summary>
    public Dictionary<string, DeclaredSourceOptions> Declared { get; } = new(StringComparer.Ordinal);

    /// <summary>Where a person's token is exchanged for a source's; required when any source takes a token.</summary>
    public TokenExchangeOptions TokenExchange { get; set; } = new();

    /// <summary>
    /// The interim password logins, by system and then by person. The person's token cannot yet reach
    /// a PostgreSQL source (the driver does not speak <c>OAUTHBEARER</c>), and a MySQL source takes it only
    /// when it is configured under <see cref="MySqlToken"/>; so each person logs in with a login of their own
    /// that the source maps to their role.
    /// </summary>
    // TODO(upstream: npgsql/npgsql#6156): replace with token exchange for PostgreSQL once the driver can present a bearer token.
    public Dictionary<string, Dictionary<string, PasswordLogin>> PasswordLogins { get; } = new(StringComparer.Ordinal);
}

/// <summary>One MorphDB source: the service, the project it reads, and the audience its tokens name.</summary>
public sealed class MorphDbSourceOptions
{
    /// <summary>The service's base address.</summary>
    public string Url { get; set; } = "";

    /// <summary>The project the ontology's tables live in.</summary>
    public Guid ProjectId { get; set; }

    /// <summary>The audience the service accepts (its <c>Security:Tokens:Audience</c>).</summary>
    public string Audience { get; set; } = "";
}

/// <summary>One collected copy: the service that answers from it, and the application key it is read with.</summary>
public sealed class CollectedCopyOptions
{
    /// <summary>The service's base address.</summary>
    public string Url { get; set; } = "";

    /// <summary>The key the service gave this application.</summary>
    public string Key { get; set; } = "";
}

/// <summary>One application's OData interface, and who reads it: the person asking (<see cref="Audience"/>), or an account it gave saem.</summary>
public sealed class ODataSourceOptions
{
    /// <summary>The service root: the address its entity sets and <c>$metadata</c> are under.</summary>
    public string Url { get; set; } = "";

    /// <summary>The audience the service accepts in a person's token. Named instead of an account, never with one.</summary>
    public string Audience { get; set; } = "";

    /// <summary>Where the account is exchanged for a token (client credentials): an address, or a path on the service's own host.</summary>
    public string TokenEndpoint { get; set; } = "";

    /// <summary>The account's id.</summary>
    public string ClientId { get; set; } = "";

    /// <summary>The account's secret.</summary>
    public string ClientSecret { get; set; } = "";
}

/// <summary>
/// One MySQL source that logs a person in with a token exchanged for it (the server's OpenID Connect login):
/// where it is, and the audience its tokens must carry. The account a session logs in as is named by the
/// token's subject — the source's account for that person is created for that subject.
/// </summary>
public sealed class MySqlTokenSourceOptions
{
    /// <summary>The connection string without a login: server, port, database, TLS.</summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>The audience the source accepts.</summary>
    public string Audience { get; set; } = "";
}

/// <summary>
/// The declaration that a source is visible whole to one group, to named service accounts, or to both — made by whoever answers
/// for its data, because the source itself cannot say who may see what. The group is the one a person's token names (its
/// <c>groups</c> claim).
/// </summary>
public sealed class DeclaredSourceOptions
{
    /// <summary>The one group whose members may read the source; no default — a source declared for no group and no account is not attached.</summary>
    public string Group { get; set; } = "";

    /// <summary>
    /// The service accounts that may read the source besides the group's members, by the subject of the token each obtains for
    /// itself (client credentials) — with most issuers the client's id. For an application that reads as itself, whose token
    /// names no groups. A person's token is not taken for an account's (<see cref="Person.IsForItself"/>).
    /// </summary>
    public List<string> Accounts { get; } = [];

    /// <summary>The login the source is read with, for a source that takes one (PostgreSQL, MySQL); none for a SQLite file, a collected copy or an OData service, whose own settings say how it is read.</summary>
    public PasswordLogin? Login { get; set; }
}

/// <summary>A login to one source: the user name and the password.</summary>
public sealed class PasswordLogin
{
    /// <summary>The source's user name for the person.</summary>
    public string User { get; set; } = "";

    /// <summary>The password.</summary>
    public string Password { get; set; } = "";
}

/// <summary>
/// Logs each person in to each configured source the way that source can: MorphDB with a token exchanged
/// from the request's, a MySQL source and an OData service configured for tokens the same way, PostgreSQL and the other MySQL sources with
/// the person's own password login. A person without a
/// login for a password source gets no opener for it, so a lookup that reaches that system fails rather
/// than reading as someone else. A declared source (<see cref="SourceOptions.Declared"/>) is read through its one login for
/// the declared group's members, and shows everyone else nothing — as a source shows a person rows that are not theirs.
/// </summary>
internal sealed class ConfiguredSourceLogins : ISourceLogins
{
    private delegate SourceOpener Login(string user, SecretProvider secret, string applicationName);

    private readonly Dictionary<string, Login> _passwordSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (MorphDbSource Source, string Audience)> _tokenSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ODataSource Source, string Audience)> _oDataTokenSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (MySqlSource Source, string Audience)> _mySqlTokenSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DeclaredSourceOptions To, Func<string, SourceOpener> Open)> _declaredSources = new(StringComparer.Ordinal);
    private readonly HashSet<string> _onlyAsPerson;
    private readonly SourceOptions _options;
    private readonly TokenExchange? _exchange;

    public ConfiguredSourceLogins(IOptions<SourceOptions> options, IHttpClientFactory httpClients)
    {
        _options = options.Value;
        foreach (var (system, connectionString) in _options.Postgres)
        {
            Add(system, () => _passwordSources.TryAdd(system, new PostgresSource(connectionString).As));
        }

        foreach (var (system, connectionString) in _options.MySql)
        {
            Add(system, () => _passwordSources.TryAdd(system, new MySqlSource(connectionString).As));
        }

        foreach (var (system, morphDb) in _options.MorphDb)
        {
            if (string.IsNullOrWhiteSpace(morphDb.Audience))
            {
                throw new InvalidOperationException($"The MorphDB source '{system}' names no audience: say which audience its tokens must carry.");
            }

            var http = httpClients.CreateClient("MorphDb:" + system);
            http.BaseAddress = new Uri(morphDb.Url.EndsWith('/') ? morphDb.Url : morphDb.Url + "/");
            Add(system, () => _tokenSources.TryAdd(system, (new MorphDbSource(http, morphDb.ProjectId), morphDb.Audience)));
        }

        foreach (var (system, mySql) in _options.MySqlToken)
        {
            if (string.IsNullOrWhiteSpace(mySql.ConnectionString) || string.IsNullOrWhiteSpace(mySql.Audience))
            {
                throw new InvalidOperationException($"The MySQL source '{system}' takes a token: name its connection string and the audience its tokens must carry.");
            }

            Add(system, () => _mySqlTokenSources.TryAdd(system, (new MySqlSource(mySql.ConnectionString), mySql.Audience)));
        }

        foreach (var (system, path) in _options.Sqlite)
        {
            Add(system, () => true);
            var file = new SqliteSource(path);
            _declaredSources[system] = (DeclaredTo(system), _ => file.Open());
        }

        foreach (var (system, copy) in _options.CollectedCopies)
        {
            if (string.IsNullOrWhiteSpace(copy.Url) || string.IsNullOrWhiteSpace(copy.Key))
            {
                throw new InvalidOperationException($"The collected copy '{system}' is read with a key: name the service's address and the key it gave this application.");
            }

            Add(system, () => true);
            var http = httpClients.CreateClient("CollectedCopy:" + system);
            http.BaseAddress = new Uri(copy.Url.EndsWith('/') ? copy.Url : copy.Url + "/");
            var key = copy.Key;
            var open = new CollectedCopySource(http).As(_ => ValueTask.FromResult(key));
            _declaredSources[system] = (DeclaredTo(system), _ => open);
        }

        foreach (var (system, service) in _options.OData)
        {
            string[] account = [service.TokenEndpoint, service.ClientId, service.ClientSecret];
            var asPerson = !string.IsNullOrWhiteSpace(service.Audience);
            if (string.IsNullOrWhiteSpace(service.Url) || (asPerson ? !account.All(string.IsNullOrWhiteSpace) : account.Any(string.IsNullOrWhiteSpace)))
            {
                throw new InvalidOperationException(
                    $"The OData source '{system}' names its service root and who reads it: the audience a person's token must carry, or an account (the token endpoint, the account's id and secret) — one or the other.");
            }

            HttpClient Client()
            {
                var client = httpClients.CreateClient("OData:" + system);
                client.BaseAddress = new Uri(service.Url.EndsWith('/') ? service.Url : service.Url + "/");
                return client;
            }

            if (asPerson)
            {
                Add(system, () => _oDataTokenSources.TryAdd(system, (new ODataSource(Client()), service.Audience)));
                continue;
            }

            Add(system, () => true);
            var secret = service.ClientSecret;
            var open = new ODataSource(Client()).AsAccount(service.TokenEndpoint, service.ClientId, _ => ValueTask.FromResult(secret));
            _declaredSources[system] = (DeclaredTo(system), _ => open);
        }

        foreach (var (system, declared) in _options.Declared)
        {
            if (_declaredSources.ContainsKey(system) && _options.OData.ContainsKey(system))
            {
                if (declared.Login is not null)
                {
                    throw new InvalidOperationException($"The OData source '{system}' is declared with a login, and it is read with its own account: leave the login out.");
                }

                continue;
            }

            if (_options.CollectedCopies.ContainsKey(system))
            {
                if (declared.Login is not null)
                {
                    throw new InvalidOperationException($"The collected copy '{system}' is declared with a login, and it is read with its key: leave the login out.");
                }

                continue;
            }

            if (_options.Sqlite.ContainsKey(system))
            {
                if (declared.Login is not null)
                {
                    throw new InvalidOperationException($"The SQLite source '{system}' is declared with a login, and SQLite takes none: leave the login out.");
                }

                continue;
            }

            if (!_passwordSources.Remove(system, out var login))
            {
                // A token source tells people apart by their tokens; declaring it visible whole would throw that away.
                throw new InvalidOperationException(
                    $"The source '{system}' is declared visible to a group, and it is not a PostgreSQL, MySQL or SQLite source, a collected copy or an OData source read with an account, configured here: only a source that cannot tell people apart is declared.");
            }

            if (_options.PasswordLogins.ContainsKey(system))
            {
                throw new InvalidOperationException($"The source '{system}' is declared visible to a group and also has logins per person: it is one or the other.");
            }

            if (declared.Login is not { User.Length: > 0, Password.Length: > 0 } credential)
            {
                throw new InvalidOperationException($"The declared source '{system}' names no login: give the user name and password it is read with.");
            }

            var password = credential.Password;
            // Named per lookup like any other session, so the source's log still says which lookup the declared login was used for.
            _declaredSources[system] = (DeclaredTo(system), lookupId => login(credential.User, _ => ValueTask.FromResult(password), SessionName(lookupId)));
        }

        // No account of a group is given to saem for these, so no materialization pass reads them.
        _onlyAsPerson = [.. _oDataTokenSources.Keys];
        if (_tokenSources.Count > 0 || _mySqlTokenSources.Count > 0 || _oDataTokenSources.Count > 0)
        {
            _exchange = new TokenExchange(httpClients.CreateClient(nameof(TokenExchange)), _options.TokenExchange);
        }
    }

    private DeclaredSourceOptions DeclaredTo(string system)
    {
        if (!_options.Declared.TryGetValue(system, out var declared) || (declared.Group.Length == 0 && declared.Accounts.Count == 0))
        {
            throw new InvalidOperationException(
                $"The source '{system}' cannot tell people apart and is declared visible to no group: declare the group that may see it whole (Sources:Declared:{system}:Group), or the service accounts (Sources:Declared:{system}:Accounts), or leave it out.");
        }

        return declared.Accounts.Any(string.IsNullOrWhiteSpace)
            ? throw new InvalidOperationException($"The source '{system}' is declared visible to a service account without a name (Sources:Declared:{system}:Accounts): give the subject its token carries.")
            : declared;
    }

    private void Add(string system, Func<bool> add)
    {
        if (_passwordSources.ContainsKey(system) || _tokenSources.ContainsKey(system) || _mySqlTokenSources.ContainsKey(system) || _oDataTokenSources.ContainsKey(system) || _declaredSources.ContainsKey(system) || !add())
        {
            throw new InvalidOperationException($"The source system '{system}' is configured twice; a system is one source.");
        }
    }

    public ISourceSessions SessionsFor(Person person, PresentedToken token, string lookupId)
    {
        var openers = new Dictionary<string, SourceOpener>(StringComparer.Ordinal);
        foreach (var (system, login) in _passwordSources)
        {
            if (_options.PasswordLogins.TryGetValue(system, out var logins)
                && logins.TryGetValue(person.Subject, out var credential))
            {
                var password = credential.Password;
                openers.Add(system, login(credential.User, _ => ValueTask.FromResult(password), SessionName(lookupId)));
            }
        }

        foreach (var (system, (source, audience)) in _tokenSources)
        {
            openers.Add(system, source.As(ct => _exchange!.ForAsync(token, audience, ct)));
        }

        foreach (var (system, (source, audience)) in _oDataTokenSources)
        {
            openers.Add(system, source.As(ct => _exchange!.ForAsync(token, audience, ct)));
        }

        foreach (var (system, (source, audience)) in _mySqlTokenSources)
        {
            // The account is the person's subject; the token is fetched when the session opens, because it is short-lived.
            openers.Add(system, source.As(person.Subject, ct => _exchange!.ForAsync(token, audience, ct), SessionName(lookupId)));
        }

        // What a member of the declared group or a declared account reads is all there is, and only they are told so: to anyone else nothing is shown, and nothing said of why.
        var whole = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (system, (to, open)) in _declaredSources)
        {
            // Anyone it is not declared to is shown nothing — not an error about the deployment, and not the source's rows.
            var account = person.IsForItself && to.Accounts.Contains(person.Subject, StringComparer.Ordinal);
            if (account || (to.Group.Length > 0 && person.Groups.Contains(to.Group, StringComparer.Ordinal)))
            {
                openers.Add(system, open(lookupId));
                // The group it is open to, also where an account asked: that is who the answer may be shown to. An account
                // alone is named itself, and is no group.
                whole.Add(system, to.Group.Length > 0 ? to.Group : person.Subject);
            }
            else
            {
                openers.Add(system, NothingVisibleSession.Open);
            }
        }

        return new PersonSessions(openers, whole, _onlyAsPerson);
    }

    /// <summary>How a session names itself in the source's log: the server, and the lookup it reads for.</summary>
    internal static string SessionName(string lookupId) => "saem/" + lookupId;
}
