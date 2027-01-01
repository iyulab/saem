using Saem.Admin;

var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.AddSaemAdmin(builder.Configuration);

var app = builder.Build();
app.MapSaemAdmin();
try
{
    await app.StartAsync();
}
#pragma warning disable CA1031 // Whatever kept it from starting, the person starting it is told in one line, the last of the log.
catch (Exception e)
#pragma warning restore CA1031
{
    // Disposed first: the host's own account of it, with the stack, is written by then.
    await app.DisposeAsync();
    await Console.Error.WriteLineAsync($"The admin API did not start: {e.GetBaseException().Message}");
    return 1;
}

await app.WaitForShutdownAsync();
return 0;
