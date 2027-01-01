using Saem.Mcp;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSaemMcp(builder.Configuration);

var app = builder.Build();
app.MapSaemMcp();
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
    await Console.Error.WriteLineAsync($"The MCP server did not start: {e.GetBaseException().Message}");
    return 1;
}

await app.WaitForShutdownAsync();
return 0;

/// <summary>The host's entry point, named so a test can start the same host.</summary>
public partial class Program;
