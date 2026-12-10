using Incidents.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// MCP server（stdio）：AI 工具（VS Code Copilot、Claude 等）透過 stdin/stdout 呼叫這裡的工具，
// 工具再去呼叫 Incident API。商業規則還是由 API 把關，這裡只負責轉接。
var builder = Host.CreateApplicationBuilder(args);

// stdout 是 MCP 協定專用的，任何 log 都要寫到 stderr，不然會把協定弄壞。
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

builder.Services.AddHttpClient<IncidentApiClient>(http => IncidentApiClient.Configure(
    http,
    builder.Configuration["INCIDENT_API_URL"],
    builder.Configuration["APIM_SUBSCRIPTION_KEY"]));

builder.Services.AddMcpServer()
    .WithStdioServerTransport()
    .WithIncidentTools();

await builder.Build().RunAsync();
