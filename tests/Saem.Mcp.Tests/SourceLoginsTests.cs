using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Saem.Connectors.OData;
using Xunit;

namespace Saem.Mcp.Tests;

/// <summary>How a person's token is kept, exchanged and handed to a source that takes one.</summary>
public class SourceLoginsTests
{
    private sealed class Recorder(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request, body));
            return answer(request, body);
        }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

    private static readonly TokenExchangeOptions Exchange = new()
    {
        TokenEndpoint = "http://issuer.test/token",
        ClientId = "saem",
        ClientSecret = "s3cret",
    };

    [Fact]
    public void A_presented_token_never_prints()
    {
        var token = PresentedToken.FromAuthorization("Bearer eyJhbGciOi.payload.sig")!;

        Assert.Equal("eyJhbGciOi.payload.sig", token.Value);
        Assert.Equal("[token]", token.ToString());
        Assert.DoesNotContain("eyJ", $"{token}", StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Basic dXNlcjpwYXNz")]
    [InlineData("Bearer ")]
    public void Without_a_bearer_token_there_is_none(string? header) =>
        Assert.Null(PresentedToken.FromAuthorization(header));

    [Fact]
    public async Task An_exchange_asks_the_issuer_for_the_audience_as_saem_with_the_persons_token_as_subject()
    {
        var recorder = new Recorder((_, _) => Json(new { access_token = "for-morphdb", issued_token_type = "urn:ietf:params:oauth:token-type:access_token" }));
        var exchange = new TokenExchange(new HttpClient(recorder), Exchange);

        var token = await exchange.ForAsync(new PresentedToken("alice-token"), "morphdb", TestContext.Current.CancellationToken);

        Assert.Equal("for-morphdb", token);
        var (request, body) = Assert.Single(recorder.Requests);
        Assert.Equal("http://issuer.test/token", request.RequestUri!.ToString());
        Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
        Assert.Equal("saem:s3cret", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)));
        var form = body.Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        Assert.Equal("urn:ietf:params:oauth:grant-type:token-exchange", form["grant_type"]);
        Assert.Equal("alice-token", form["subject_token"]);
        Assert.Equal("urn:ietf:params:oauth:token-type:access_token", form["subject_token_type"]);
        Assert.Equal("morphdb", form["audience"]);
    }

    [Fact]
    public async Task A_refused_exchange_is_an_error_that_carries_the_issuers_reason_and_not_the_token()
    {
        var recorder = new Recorder((_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":"invalid_grant"}"""),
        });
        var exchange = new TokenExchange(new HttpClient(recorder), Exchange);

        var refused = await Assert.ThrowsAsync<TokenExchangeException>(
            async () => await exchange.ForAsync(new PresentedToken("alice-token"), "morphdb", TestContext.Current.CancellationToken));

        Assert.Contains("invalid_grant", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("alice-token", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_morphdb_source_is_read_with_a_token_exchanged_for_its_audience()
    {
        var recorder = new Recorder((request, _) => request.RequestUri!.Host == "issuer.test"
            ? Json(new { access_token = "exchanged-for-forms" })
            : Json(new { data = Array.Empty<object>(), pagination = new { hasNext = false } }));
        var options = new SourceOptions { TokenExchange = Exchange };
        options.MorphDb["forms"] = new MorphDbSourceOptions { Url = "http://forms.test", ProjectId = Guid.NewGuid(), Audience = "forms-aud" };
        var logins = new ConfiguredSourceLogins(Options.Create(options), new Clients(recorder));

        var sessions = logins.SessionsFor(new Person("alice", null), new PresentedToken("alice-token"), "lookup-1");
        await using (var session = await sessions.OpenAsync("forms", TestContext.Current.CancellationToken))
        {
            await session.ReadAsync("t", "k", "v", [], TestContext.Current.CancellationToken);
        }

        Assert.Equal(2, recorder.Requests.Count);
        var (exchange, body) = recorder.Requests[0];
        Assert.Equal("issuer.test", exchange.RequestUri!.Host);
        Assert.Contains("audience=forms-aud", body, StringComparison.Ordinal);
        var read = recorder.Requests[1].Request;
        Assert.Equal("http://forms.test/api/data/t?filter=k%3Aeq%3A\"v\"&select=k&page=1&pageSize=1000", read.RequestUri!.ToString());
        Assert.Equal("exchanged-for-forms", read.Headers.Authorization!.Parameter);
    }

    [Fact]
    public void A_morphdb_source_without_an_audience_or_an_exchange_is_refused_at_start()
    {
        var noAudience = new SourceOptions { TokenExchange = Exchange };
        noAudience.MorphDb["forms"] = new MorphDbSourceOptions { Url = "http://forms.test", ProjectId = Guid.NewGuid() };
        Assert.Throws<InvalidOperationException>(() => new ConfiguredSourceLogins(Options.Create(noAudience), new Clients(new HttpClientHandler())));

        var noExchange = new SourceOptions();
        noExchange.MorphDb["forms"] = new MorphDbSourceOptions { Url = "http://forms.test", ProjectId = Guid.NewGuid(), Audience = "a" };
        Assert.Throws<InvalidOperationException>(() => new ConfiguredSourceLogins(Options.Create(noExchange), new Clients(new HttpClientHandler())));
    }

    [Fact]
    public async Task A_mysql_token_source_is_logged_in_to_with_a_token_exchanged_for_its_audience()
    {
        var recorder = new Recorder((_, _) => Json(new { access_token = "exchanged-for-erp" }));
        var options = new SourceOptions { TokenExchange = Exchange };
        // Nothing listens there: the session cannot open, but the exchange comes first and is what this shows.
        options.MySqlToken["erp"] = new MySqlTokenSourceOptions { ConnectionString = "Server=127.0.0.1;Port=1;Database=erp", Audience = "erp-aud" };
        var logins = new ConfiguredSourceLogins(Options.Create(options), new Clients(recorder));

        var sessions = logins.SessionsFor(new Person("alice", null), new PresentedToken("alice-token"), "lookup-1");
        await Assert.ThrowsAnyAsync<Exception>(async () => await sessions.OpenAsync("erp", TestContext.Current.CancellationToken));

        var (exchange, body) = Assert.Single(recorder.Requests);
        Assert.Equal("issuer.test", exchange.RequestUri!.Host);
        Assert.Contains("audience=erp-aud", body, StringComparison.Ordinal);
        Assert.Contains("subject_token=alice-token", body, StringComparison.Ordinal);
    }

    [Fact]
    public void A_mysql_token_source_without_an_audience_a_connection_or_an_exchange_is_refused_at_start()
    {
        var noAudience = new SourceOptions { TokenExchange = Exchange };
        noAudience.MySqlToken["erp"] = new MySqlTokenSourceOptions { ConnectionString = "Server=erp;Database=erp" };
        Assert.Throws<InvalidOperationException>(() => new ConfiguredSourceLogins(Options.Create(noAudience), new Clients(new HttpClientHandler())));

        var noConnection = new SourceOptions { TokenExchange = Exchange };
        noConnection.MySqlToken["erp"] = new MySqlTokenSourceOptions { Audience = "a" };
        Assert.Throws<InvalidOperationException>(() => new ConfiguredSourceLogins(Options.Create(noConnection), new Clients(new HttpClientHandler())));

        var noExchange = new SourceOptions();
        noExchange.MySqlToken["erp"] = new MySqlTokenSourceOptions { ConnectionString = "Server=erp;Database=erp", Audience = "a" };
        Assert.Throws<InvalidOperationException>(() => new ConfiguredSourceLogins(Options.Create(noExchange), new Clients(new HttpClientHandler())));
    }

    [Fact]
    public void A_mysql_system_that_takes_a_password_and_a_token_is_refused()
    {
        var twice = new SourceOptions { TokenExchange = Exchange };
        twice.MySql["erp"] = "Server=erp;Database=erp";
        twice.MySqlToken["erp"] = new MySqlTokenSourceOptions { ConnectionString = "Server=erp;Database=erp", Audience = "a" };

        Assert.Throws<InvalidOperationException>(() => new ConfiguredSourceLogins(Options.Create(twice), new Clients(new HttpClientHandler())));
    }

    [Fact]
    public void A_system_configured_as_two_sources_is_refused()
    {
        var twice = new SourceOptions { TokenExchange = Exchange };
        twice.Postgres["forms"] = "Host=forms;Database=postgres";
        twice.MorphDb["forms"] = new MorphDbSourceOptions { Url = "http://forms.test", ProjectId = Guid.NewGuid(), Audience = "a" };

        Assert.Throws<InvalidOperationException>(() => new ConfiguredSourceLogins(Options.Create(twice), new Clients(new HttpClientHandler())));
    }

    private static string SqliteFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "saem-declared-" + Guid.NewGuid().ToString("N") + ".db");
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE notes (id INTEGER, body TEXT); INSERT INTO notes VALUES (1, 'kept');";
        command.ExecuteNonQuery();
        return path;
    }

    /// <summary>
    /// A source that cannot tell people apart is attached by declaring the one group that may see it whole: its members read it, anyone else
    /// is shown nothing of it — the same as a source showing a person no row of theirs, and not an error about how they log in.
    /// </summary>
    [Fact]
    public async Task A_declared_source_is_read_by_its_groups_members_and_shows_anyone_else_nothing()
    {
        var path = SqliteFile();
        try
        {
            var options = new SourceOptions();
            options.Sqlite["log"] = path;
            options.Declared["log"] = new DeclaredSourceOptions { Group = "plant" };
            var logins = new ConfiguredSourceLogins(Options.Create(options), new Clients(new HttpClientHandler()));

            var member = logins.SessionsFor(new Person("alice", null) { Groups = ["office", "plant"] }, new PresentedToken("t"), "lookup-1");
            await using (var session = await member.OpenAsync("log", TestContext.Current.CancellationToken))
            {
                var row = Assert.Single(await session.ReadAsync("notes", "id", "1", ["body"], TestContext.Current.CancellationToken));
                Assert.Equal("kept", row.Values["body"].GetString());
            }

            var outsider = logins.SessionsFor(new Person("bob", null) { Groups = ["office"] }, new PresentedToken("t"), "lookup-2");
            Assert.Equal(("plant", null), (member.VisibleTo("log"), outsider.VisibleTo("log")));
            await using (var session = await outsider.OpenAsync("log", TestContext.Current.CancellationToken))
            {
                Assert.Empty(await session.ReadAsync("notes", "id", "1", ["body"], TestContext.Current.CancellationToken));
                Assert.Empty(await session.FindAsync("notes", "id", "body", "kept", ["body"], 10, TestContext.Current.CancellationToken));
                await foreach (var _ in session.ScanAsync("notes", "id", ["body"], TestContext.Current.CancellationToken))
                {
                    Assert.Fail("A person outside the declared group is shown no row.");
                }
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A service account a source is declared to reads it by the token it obtained for itself, which names no groups. A token of a person is
    /// not taken for it, even one whose subject is spelled the same; and the group, where one is declared, is still who the answer is open to.
    /// </summary>
    [Theory]
    [InlineData("plant", "sub=report", "plant")]
    [InlineData("", "sub=report", "report")]
    [InlineData("", "sub=report client_id=report azp=report", "report")]
    [InlineData("plant", "sub=alice client_id=web groups=plant", "plant")]
    [InlineData("plant", "sub=other", null)]
    [InlineData("", "sub=Report", null)]
    [InlineData("", "sub=alice client_id=report", null)]
    [InlineData("", "sub=alice azp=report", null)]
    [InlineData("", "sub=report client_id=web", null)]
    [InlineData("", "sub=report azp=web", null)]
    [InlineData("", "sub=report act={\"sub\":\"agent\"}", null)]
    public async Task A_declared_source_is_read_by_the_service_accounts_named_and_by_no_persons_token(string group, string claims, string? visibleTo)
    {
        var path = SqliteFile();
        try
        {
            var configured = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sqlite:log"] = path,
                ["Declared:log:Group"] = group,
                ["Declared:log:Accounts:0"] = "report",
            }).Build().Get<SourceOptions>()!;
            var logins = new ConfiguredSourceLogins(Options.Create(configured), new Clients(new HttpClientHandler()));
            var person = Person.From(new ClaimsPrincipal(new ClaimsIdentity(claims.Split(' ').Select(c => c.Split('=', 2)).Select(c => new Claim(c[0], c[1])), "test")))!;

            var sessions = logins.SessionsFor(person, new PresentedToken("t"), "lookup-1");

            Assert.Equal(visibleTo, sessions.VisibleTo("log"));
            await using var session = await sessions.OpenAsync("log", TestContext.Current.CancellationToken);
            Assert.Equal(visibleTo is null ? 0 : 1, (await session.ReadAsync("notes", "id", "1", ["body"], TestContext.Current.CancellationToken)).Count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Refused at start: a SQLite source declared for no group, one declared with a login it cannot take, a declaration of a source that tells
    /// people apart (a token source), a password source declared and also given logins per person, and a declared password source with no login.
    /// </summary>
    [Fact]
    public void A_declaration_that_would_lose_or_blur_who_may_see_a_source_is_refused_at_start()
    {
        static void Refused(SourceOptions options) =>
            Assert.Throws<InvalidOperationException>(() => new ConfiguredSourceLogins(Options.Create(options), new Clients(new HttpClientHandler())));

        var undeclared = new SourceOptions();
        undeclared.Sqlite["log"] = "/data/log.db";
        Refused(undeclared);

        var unnamedAccount = new SourceOptions();
        unnamedAccount.Sqlite["log"] = "/data/log.db";
        unnamedAccount.Declared["log"] = new DeclaredSourceOptions { Group = "plant", Accounts = { " " } };
        Refused(unnamedAccount);

        var undeclaredCopy = new SourceOptions();
        undeclaredCopy.CollectedCopies["ops"] = new CollectedCopyOptions { Url = "http://copy.test", Key = "k" };
        Refused(undeclaredCopy);

        var keylessCopy = new SourceOptions();
        keylessCopy.CollectedCopies["ops"] = new CollectedCopyOptions { Url = "http://copy.test" };
        keylessCopy.Declared["ops"] = new DeclaredSourceOptions { Group = "plant" };
        Refused(keylessCopy);

        var copyWithLogin = new SourceOptions();
        copyWithLogin.CollectedCopies["ops"] = new CollectedCopyOptions { Url = "http://copy.test", Key = "k" };
        copyWithLogin.Declared["ops"] = new DeclaredSourceOptions { Group = "plant", Login = new PasswordLogin { User = "u", Password = "p" } };
        Refused(copyWithLogin);

        static SourceOptions OData(string secret, DeclaredSourceOptions? declared)
        {
            var options = new SourceOptions();
            options.OData["plan"] = new ODataSourceOptions { Url = "http://plan.test/$data", TokenEndpoint = "/token", ClientId = "saem", ClientSecret = secret };
            if (declared is not null)
            {
                options.Declared["plan"] = declared;
            }

            return options;
        }

        Refused(OData("s", null));
        Refused(OData("", new DeclaredSourceOptions { Group = "plant" }));
        Refused(OData("s", new DeclaredSourceOptions { Group = "plant", Login = new PasswordLogin { User = "u", Password = "p" } }));

        var withLogin = new SourceOptions();
        withLogin.Sqlite["log"] = "/data/log.db";
        withLogin.Declared["log"] = new DeclaredSourceOptions { Group = "plant", Login = new PasswordLogin { User = "u", Password = "p" } };
        Refused(withLogin);

        var tokenSource = new SourceOptions { TokenExchange = Exchange };
        tokenSource.MorphDb["forms"] = new MorphDbSourceOptions { Url = "http://forms.test", ProjectId = Guid.NewGuid(), Audience = "a" };
        tokenSource.Declared["forms"] = new DeclaredSourceOptions { Group = "plant" };
        Refused(tokenSource);

        var both = new SourceOptions();
        both.Postgres["erp"] = "Host=erp.test;Database=erp";
        both.Declared["erp"] = new DeclaredSourceOptions { Group = "plant", Login = new PasswordLogin { User = "svc", Password = "p" } };
        both.PasswordLogins["erp"] = new() { ["alice"] = new PasswordLogin { User = "alice", Password = "p" } };
        Refused(both);

        var noLogin = new SourceOptions();
        noLogin.Postgres["erp"] = "Host=erp.test;Database=erp";
        noLogin.Declared["erp"] = new DeclaredSourceOptions { Group = "plant" };
        Refused(noLogin);
    }

    /// <summary>A collected copy is read with its application key for the declared group's members; the service is not asked at all for anyone else.</summary>
    [Fact]
    public async Task A_collected_copy_is_read_with_its_key_by_its_group_and_never_asked_for_anyone_else()
    {
        var asked = new List<string?>();
        var service = new Recorder((request, _) =>
        {
            asked.Add(request.Headers.Authorization?.Parameter);
            return Json(new { currentAsOf = "2026-12-17T01:02:03Z", items = new[] { new { content = new { Id = "1", Body = "kept" } } }, more = false });
        });
        var options = new SourceOptions();
        options.CollectedCopies["ops"] = new CollectedCopyOptions { Url = "http://copy.test", Key = "app-key" };
        options.Declared["ops"] = new DeclaredSourceOptions { Group = "plant" };
        var logins = new ConfiguredSourceLogins(Options.Create(options), new Clients(service));

        await using (var session = await logins.SessionsFor(new Person("bob", null) { Groups = ["office"] }, new PresentedToken("t"), "l1").OpenAsync("ops", TestContext.Current.CancellationToken))
        {
            Assert.Empty(await session.ReadAsync("Notes", "Id", "1", ["Body"], TestContext.Current.CancellationToken));
        }

        Assert.Empty(asked);

        await using (var session = await logins.SessionsFor(new Person("alice", null) { Groups = ["plant"] }, new PresentedToken("t"), "l2").OpenAsync("ops", TestContext.Current.CancellationToken))
        {
            Assert.Equal("kept", Assert.Single(await session.ReadAsync("Notes", "Id", "1", ["Body"], TestContext.Current.CancellationToken)).Values["Body"].GetString());
        }

        Assert.Equal(["app-key"], asked);
    }

    [Fact]
    public async Task An_OData_service_is_read_with_its_account_for_its_groups_members_only()
    {
        var asked = new List<string>();
        var service = new Recorder((request, _) =>
        {
            asked.Add(request.RequestUri!.AbsolutePath);
            return request.RequestUri.AbsolutePath switch
            {
                "/token" => Json(new { access_token = "issued", expires_in = 600 }),
                "/$data/$metadata" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        <edmx:Edmx Version="4.0" xmlns:edmx="http://docs.oasis-open.org/odata/ns/edmx"><edmx:DataServices><Schema Namespace="S" xmlns="http://docs.oasis-open.org/odata/ns/edm">
                        <EntityType Name="Order"><Key><PropertyRef Name="Id"/></Key><Property Name="Id" Type="Edm.Int32"/><Property Name="Due" Type="Edm.Date"/></EntityType>
                        <EntityContainer Name="C"><EntitySet Name="Orders" EntityType="S.Order"/></EntityContainer></Schema></edmx:DataServices></edmx:Edmx>
                        """),
                },
                _ => Json(new { value = new[] { new { Id = 7, Due = "2026-12-30" } } }),
            };
        });
        var options = new SourceOptions();
        options.OData["plan"] = new ODataSourceOptions { Url = "http://plan.test/$data", TokenEndpoint = "/token", ClientId = "saem", ClientSecret = "s" };
        options.Declared["plan"] = new DeclaredSourceOptions { Group = "plant" };
        var logins = new ConfiguredSourceLogins(Options.Create(options), new Clients(service));

        await using (var session = await logins.SessionsFor(new Person("bob", null) { Groups = ["office"] }, new PresentedToken("t"), "l1").OpenAsync("plan", TestContext.Current.CancellationToken))
        {
            Assert.Empty(await session.ReadAsync("Orders", "Id", "7", ["Due"], TestContext.Current.CancellationToken));
        }

        Assert.Empty(asked);

        await using (var session = await logins.SessionsFor(new Person("alice", null) { Groups = ["plant"] }, new PresentedToken("t"), "l2").OpenAsync("plan", TestContext.Current.CancellationToken))
        {
            Assert.Equal("2026-12-30", Assert.Single(await session.ReadAsync("Orders", "Id", "7", ["Due"], TestContext.Current.CancellationToken)).Values["Due"].GetString());
        }

        Assert.Equal(["/token", "/$data/$metadata", "/$data/Orders"], asked);
    }

    /// <summary>
    /// An application that shows each person their own rows is asked as that person: every request carries the token exchanged for it, the
    /// metadata too, and what one person's metadata names is not used for another.
    /// </summary>
    [Fact]
    public async Task An_OData_service_that_takes_the_persons_token_is_read_as_each_person()
    {
        var asked = new List<string>();
        var service = new Recorder((request, body) =>
        {
            if (request.RequestUri!.Host == "issuer.test")
            {
                return Json(new { access_token = body.Contains("subject_token=alice", StringComparison.Ordinal) ? "plan-alice" : "plan-bob" });
            }

            var who = request.Headers.Authorization!.Parameter!;
            asked.Add($"{who} {request.RequestUri.AbsolutePath}");
            return request.RequestUri.AbsolutePath == "/$data/$metadata"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"""
                        <edmx:Edmx Version="4.0" xmlns:edmx="http://docs.oasis-open.org/odata/ns/edmx"><edmx:DataServices><Schema Namespace="S" xmlns="http://docs.oasis-open.org/odata/ns/edm">
                        <EntityType Name="Trip"><Key><PropertyRef Name="Id"/></Key><Property Name="Id" Type="Edm.Int32"/>{(who == "plan-alice" ? "<Property Name=\"Cost\" Type=\"Edm.Int32\"/>" : "")}</EntityType>
                        <EntityContainer Name="C"><EntitySet Name="Trips" EntityType="S.Trip"/></EntityContainer></Schema></edmx:DataServices></edmx:Edmx>
                        """),
                }
                : who == "plan-alice" ? Json(new { value = new[] { new { Id = 7, Cost = 30 } } }) : Json(new { value = Array.Empty<object>() });
        });
        var options = new SourceOptions { TokenExchange = Exchange };
        options.OData["plan"] = new ODataSourceOptions { Url = "http://plan.test/$data", Audience = "plan-aud" };
        var logins = new ConfiguredSourceLogins(Options.Create(options), new Clients(service));

        var alice = logins.SessionsFor(new Person("alice", null) { Groups = ["plant"] }, new PresentedToken("alice"), "l1");
        await using (var session = await alice.OpenAsync("plan", TestContext.Current.CancellationToken))
        {
            Assert.Equal(30, Assert.Single(await session.ReadAsync("Trips", "Id", "7", ["Cost"], TestContext.Current.CancellationToken)).Values["Cost"].GetInt32());
        }

        var bob = logins.SessionsFor(new Person("bob", null) { Groups = ["plant"] }, new PresentedToken("bob"), "l2");
        await using (var session = await bob.OpenAsync("plan", TestContext.Current.CancellationToken))
        {
            Assert.Empty(await session.ReadAsync("Trips", "Id", "7", [], TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<ODataSourceException>(async () => await session.ReadAsync("Trips", "Id", "7", ["Cost"], TestContext.Current.CancellationToken));
        }

        // The service decided what bob is shown, so nothing says that there is no such row.
        Assert.Null(bob.VisibleTo("plan"));
        Assert.True(bob.OnlyAsPerson("plan"));
        Assert.Equal(["plan-alice /$data/$metadata", "plan-alice /$data/Trips", "plan-bob /$data/$metadata", "plan-bob /$data/Trips"], asked.Distinct());
        Assert.Equal(2, service.Requests.Count(r => r.Request.RequestUri!.Host == "issuer.test"));
        Assert.Contains("audience=plan-aud", service.Requests[0].Body, StringComparison.Ordinal);
    }

    /// <summary>A service that will not let the person in is a failure, never «no such row»; the next person is asked for as if nothing had happened.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task An_OData_service_that_refuses_the_persons_token_fails_the_read(HttpStatusCode status)
    {
        var reads = 0;
        var service = new Recorder((request, _) =>
        {
            if (request.RequestUri!.Host == "issuer.test")
            {
                return Json(new { access_token = "exchanged" });
            }

            reads++;
            return new HttpResponseMessage(status);
        });
        var options = new SourceOptions { TokenExchange = Exchange };
        options.OData["plan"] = new ODataSourceOptions { Url = "http://plan.test/$data", Audience = "plan-aud" };
        var logins = new ConfiguredSourceLogins(Options.Create(options), new Clients(service));

        foreach (var person in new[] { "alice", "bob" })
        {
            var before = reads;
            await using var session = await logins.SessionsFor(new Person(person, null), new PresentedToken(person), "l").OpenAsync("plan", TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<ODataSourceException>(async () => await session.ReadAsync("Trips", "Id", "7", [], TestContext.Current.CancellationToken));
            Assert.True(reads > before);
        }
    }

    [Fact]
    public void An_OData_source_read_as_the_person_and_also_with_an_account_a_declaration_or_no_exchange_is_refused_at_start()
    {
        static void Refused(ODataSourceOptions service, bool exchange = true, bool declared = false)
        {
            var options = exchange ? new SourceOptions { TokenExchange = Exchange } : new SourceOptions();
            options.OData["plan"] = service;
            if (declared)
            {
                options.Declared["plan"] = new DeclaredSourceOptions { Group = "plant" };
            }

            Assert.Throws<InvalidOperationException>(() => new ConfiguredSourceLogins(Options.Create(options), new Clients(new HttpClientHandler())));
        }

        Refused(new ODataSourceOptions { Url = "http://plan.test", Audience = "a", ClientId = "saem" });
        Refused(new ODataSourceOptions { Url = "http://plan.test", Audience = "a" }, declared: true);
        Refused(new ODataSourceOptions { Url = "http://plan.test", Audience = "a" }, exchange: false);
        Refused(new ODataSourceOptions { Audience = "a" });
    }

    [Fact]
    public async Task A_declared_password_source_gives_its_groups_members_its_one_login_and_needs_none_per_person()
    {
        var options = new SourceOptions();
        options.Postgres["erp"] = "Host=127.0.0.1;Port=1;Database=erp;Timeout=2";
        options.Declared["erp"] = new DeclaredSourceOptions { Group = "plant", Login = new PasswordLogin { User = "svc", Password = "p" } };
        var logins = new ConfiguredSourceLogins(Options.Create(options), new Clients(new HttpClientHandler()));

        // Neither person has a login of their own. The member's session goes to the source (here: nothing listens) rather than failing as
        // «no login»; the outsider's never reaches it and sees nothing.
        var member = logins.SessionsFor(new Person("alice", null) { Groups = ["plant"] }, new PresentedToken("t"), "l");
        var reached = await Assert.ThrowsAnyAsync<Exception>(async () => await member.OpenAsync("erp", TestContext.Current.CancellationToken));
        Assert.IsNotType<Saem.Query.NoSourceLoginException>(reached);

        var outsider = logins.SessionsFor(new Person("bob", null), new PresentedToken("t"), "l");
        await using var session = await outsider.OpenAsync("erp", TestContext.Current.CancellationToken);
        Assert.Empty(await session.ReadAsync("t", "k", "1", [], TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// A declared PostgreSQL source's one login still names each session after its lookup (<c>application_name=saem/&lt;id&gt;</c>), so the
    /// source's own log can be matched to the request — read here from the startup message the driver sends to a listener standing in for it.
    /// </summary>
    [Fact]
    public async Task A_declared_sources_session_is_named_after_its_lookup()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var startup = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken);
            var buffer = new byte[4096];
            var read = await client.GetStream().ReadAsync(buffer, TestContext.Current.CancellationToken);
            return Encoding.ASCII.GetString(buffer, 0, read);
        });

        var options = new SourceOptions();
        options.Postgres["erp"] = $"Host=127.0.0.1;Port={port};Database=erp;SSL Mode=Disable;Timeout=3";
        options.Declared["erp"] = new DeclaredSourceOptions { Group = "plant", Login = new PasswordLogin { User = "svc", Password = "p" } };
        var logins = new ConfiguredSourceLogins(Options.Create(options), new Clients(new HttpClientHandler()));

        var member = logins.SessionsFor(new Person("alice", null) { Groups = ["plant"] }, new PresentedToken("t"), "lookup-7");
        await Assert.ThrowsAnyAsync<Exception>(async () => await member.OpenAsync("erp", TestContext.Current.CancellationToken));

        var message = await startup;
        Assert.Contains("application_name\0saem/lookup-7\0", message, StringComparison.Ordinal);
        Assert.Contains("user\0svc\0", message, StringComparison.Ordinal);
    }
}
