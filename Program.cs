using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using WindowsAutomationMCP;

// MCP uses stdio for the protocol — redirect all logging to stderr so it
// doesn't corrupt the message stream.
Console.OutputEncoding = System.Text.Encoding.UTF8;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging
    .ClearProviders()
    .AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

builder.Services
    .AddSingleton<StaRunner>()
    .AddSingleton<AutomationSessionManager>()
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithTools<AutomationTools>()
    .WithTools<DatabaseTools>();

await builder.Build().RunAsync();
