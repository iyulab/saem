using Microsoft.Extensions.Hosting;
using Saem.Connectors.MorphDb;
using Saem.Connectors.OData;
using Saem.Connectors.Postgres;
using Saem.Materialization;
using Saem.Materialization.Cli;
using Saem.Ontology;
using Saem.Query;

if (args is [] or ["--help"] or ["-h"])
{
    Console.WriteLine(MaterializeOptions.Usage);
    return args is [] ? 2 : 0;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

if (args is ["serve", .. var serveArgs])
{
    if (serveArgs is [] or ["--help"] or ["-h"])
    {
        Console.WriteLine(ServeOptions.Usage);
        return serveArgs is [] ? 2 : 0;
    }

    try
    {
        var serve = ServeOptions.Parse(serveArgs, Environment.GetEnvironmentVariable);
        using var questions = ExecutorQuestions.ForFiles(serve.Run, Environment.GetEnvironmentVariable);
        await using var executor = ExecutorHost.Build(serve.Listen, serve.Secrets, ExecutorJobs.ForFiles(serve.Run, Environment.GetEnvironmentVariable), jobsPath: serve.JobsPath,
            questions: questions);
        await executor.StartAsync(cancellation.Token);
        await executor.WaitForShutdownAsync(cancellation.Token);
        return 0;
    }
    catch (MaterializeUsageException e)
    {
        Console.Error.WriteLine(e.Message);
        Console.Error.WriteLine("Run saem-materialize serve --help for the arguments.");
        return 2;
    }
}

if (args is ["check", .. var checkArgs])
{
    if (checkArgs is [] or ["--help"] or ["-h"])
    {
        Console.WriteLine(CheckRun.Usage);
        return checkArgs is [] ? 2 : 0;
    }

    try
    {
        var (catalog, sourcesFile, beforeFile, reportFile) = CheckRun.Parse(checkArgs);
        var declared = await new FileOntologyCatalog(catalog).GetAsync(cancellation.Token);
        var before = beforeFile is null ? null : await new FileOntologyCatalog(beforeFile).GetAsync(cancellation.Token);
        using var accounts = GroupSources.Load(await File.ReadAllTextAsync(sourcesFile, cancellation.Token), Environment.GetEnvironmentVariable, group: null);
        await using var report = reportFile is null ? null : File.Create(reportFile);
        return await CheckRun.RunAsync(declared, accounts.Openers, Console.Out, cancellation.Token, before, report, onlyAsPerson: accounts.OnlyAsPerson) ? 0 : 1;
    }
    catch (MaterializeUsageException e)
    {
        Console.Error.WriteLine(e.Message);
        Console.Error.WriteLine("Run saem-materialize check --help for the arguments.");
        return 2;
    }
    catch (Exception e) when (e is OntologyDeclarationException or IOException)
    {
        Console.Error.WriteLine(e.Message);
        return 1;
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
    {
        Console.Error.WriteLine("Cancelled.");
        return 130;
    }
}

if (args is ["draft", .. var draftArgs])
{
    if (draftArgs is [] or ["--help"] or ["-h"])
    {
        Console.WriteLine(DraftRun.Usage);
        return draftArgs is [] ? 2 : 0;
    }

    try
    {
        var (sourcesFile, system, outFile, tables) = DraftRun.Parse(draftArgs);
        using var accounts = GroupSources.Load(await File.ReadAllTextAsync(sourcesFile, cancellation.Token), Environment.GetEnvironmentVariable, group: null);
        var draft = await DraftRun.RunAsync(accounts.Openers, system, tables, Console.Out, cancellation.Token);
        await using (var file = new StreamWriter(new FileStream(outFile, FileMode.CreateNew)))
        {
            await file.WriteAsync(OntologyFile.ToIndentedJson([.. draft.EntityTypes.Values]));
        }

        Console.WriteLine($"Wrote {draft.EntityTypes.Count} entity type(s) to {outFile}. Name things as people do, add the relations, leave out what nobody is to ask for; then check it.");
        return 0;
    }
    catch (MaterializeUsageException e)
    {
        Console.Error.WriteLine(e.Message);
        Console.Error.WriteLine("Run saem-materialize draft --help for the arguments.");
        return 2;
    }
    catch (Exception e) when (e is OntologyDeclarationException or ODataSourceException or HttpRequestException or IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine(e.Message);
        return 1;
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
    {
        Console.Error.WriteLine("Cancelled.");
        return 130;
    }
}

if (args is ["claim", .. var claimArgs])
{
    if (claimArgs is [] or ["--help"] or ["-h"])
    {
        Console.WriteLine(ClaimRun.Usage);
        return claimArgs is [] ? 2 : 0;
    }

    try
    {
        var claim = ClaimRun.Parse(claimArgs, Environment.GetEnvironmentVariable);
        using var claimStore = GroupStore.Client(claim.Store, claim.StoreToken);
        await ClaimRun.RunAsync(claim, claimStore, Console.Out, cancellation.Token);
        return 0;
    }
    catch (MaterializeUsageException e)
    {
        Console.Error.WriteLine(e.Message);
        Console.Error.WriteLine("Run saem-materialize claim --help for the arguments.");
        return 2;
    }
    catch (Exception e) when (e is GroupMarkException or HttpRequestException)
    {
        Console.Error.WriteLine(e.Message);
        return 1;
    }
}

if (args is ["judge", .. var judgeArgs])
{
    if (judgeArgs is [] or ["--help"] or ["-h"])
    {
        Console.WriteLine(JudgeRun.Usage);
        return judgeArgs is [] ? 2 : 0;
    }

    try
    {
        var judge = JudgeRun.Parse(judgeArgs, Environment.GetEnvironmentVariable);
        var declared = await new FileOntologyCatalog(judge.CatalogPath).GetAsync(cancellation.Token);
        using var judgeStore = GroupStore.Client(judge.Store, judge.StoreToken);

        await JudgeRun.RunAsync(declared, judge, new FormbaseIdentityStore(judge.Group, judgeStore, judge.StoreNamespace), DateTimeOffset.UtcNow, Console.Out, cancellation.Token);
        return 0;
    }
    catch (MaterializeUsageException e)
    {
        Console.Error.WriteLine(e.Message);
        Console.Error.WriteLine("Run saem-materialize judge --help for the arguments.");
        return 2;
    }
    catch (Exception e) when (e is IdentityStoreException or OntologyDeclarationException or HttpRequestException or IOException)
    {
        Console.Error.WriteLine(e.Message);
        return 1;
    }
}

if (args is ["fit", .. var fitArgs])
{
    if (fitArgs is [] or ["--help"] or ["-h"])
    {
        Console.WriteLine(FitRun.Usage);
        return fitArgs is [] ? 2 : 0;
    }

    try
    {
        var (identity, fitOptions) = FitRun.Parse(fitArgs, Environment.GetEnvironmentVariable);
        var declared = await new FileOntologyCatalog(fitOptions.CatalogPath).GetAsync(cancellation.Token);
        using var fitSources = GroupSources.Load(await File.ReadAllTextAsync(fitOptions.SourcesPath, cancellation.Token), Environment.GetEnvironmentVariable, fitOptions.Group);
        using var fitStore = GroupStore.Client(fitOptions.Store, fitOptions.StoreToken);

        return await FitRun.RunAsync(
            declared, identity, fitSources.Openers, fitOptions.Group, new EntityIris(fitOptions.BaseIri),
            new FormbaseIdentityStore(fitOptions.Group, fitStore, fitOptions.StoreNamespace), DateTimeOffset.UtcNow, Console.Out, cancellation.Token) ? 0 : 1;
    }
    catch (MaterializeUsageException e)
    {
        Console.Error.WriteLine(e.Message);
        Console.Error.WriteLine("Run saem-materialize fit --help for the arguments.");
        return 2;
    }
    catch (ArgumentException e)
    {
        Console.Error.WriteLine(e.Message);
        return 2;
    }
    catch (Exception e) when (e is IdentityStoreException or OntologyDeclarationException or NoSourceLoginException or MorphDbSourceException or InsecureSourceRoleException
                              or System.Data.Common.DbException or HttpRequestException or IOException or InvalidOperationException)
    {
        Console.Error.WriteLine(e.Message);
        return 1;
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
    {
        Console.Error.WriteLine("Cancelled.");
        return 130;
    }
}

try
{
    // verify takes the pass's own arguments, and compares instead of writing.
    var verify = args is ["verify", ..];
    var options = MaterializeOptions.Parse(verify ? args[1..] : args, Environment.GetEnvironmentVariable);
    var ontology = await new FileOntologyCatalog(options.CatalogPath).GetAsync(cancellation.Token);
    using var sources = GroupSources.Load(await File.ReadAllTextAsync(options.SourcesPath, cancellation.Token), Environment.GetEnvironmentVariable, options.Group);
    using var store = GroupStore.Client(options.Store, options.StoreToken);

    var edgeStore = new FormbaseEdgeStore(options.Group, store, options.StoreNamespace);
    var identityStore = new FormbaseIdentityStore(options.Group, store, options.StoreNamespace);
    if (verify)
    {
        var verified = await MaterializeRun.VerifyAsync(sources.Materialized(ontology), sources.Openers, options.Group, new EntityIris(options.BaseIri), edgeStore, identityStore, Console.Out, cancellation.Token);
        return !verified.Agrees ? 1 : JobOutcome.ExitCodeOf(verified.Contradictory);
    }

    var write = await MaterializeRun.RunAsync(sources.Materialized(ontology), sources.Openers, options.Group, new EntityIris(options.BaseIri), edgeStore, identityStore, Console.Out, cancellation.Token, options.ChangedOnly);
    return JobOutcome.ExitCodeOf(write.Contradictory);
}
catch (MaterializeUsageException e)
{
    Console.Error.WriteLine(e.Message);
    Console.Error.WriteLine("Run saem-materialize --help for the arguments.");
    return 2;
}
catch (Exception e) when (e is EdgeStoreException or IdentityStoreException or OntologyDeclarationException or NoSourceLoginException or MorphDbSourceException or InsecureSourceRoleException
                          or System.Data.Common.DbException or HttpRequestException or IOException or InvalidOperationException)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    Console.Error.WriteLine("Cancelled.");
    return 130;
}
