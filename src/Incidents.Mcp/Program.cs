using Azure.Core;
using Azure.Identity;
using Incidents.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// MCP server（stdio）：AI 工具（VS Code Copilot、Claude 等）透過 stdin/stdout 呼叫這裡的工具，
// 工具再去呼叫 Incident API。商業規則還是由 API 把關，這裡只負責轉接。
var builder = Host.CreateApplicationBuilder(args);

// stdout 是 MCP 協定專用的，任何 log 都要寫到 stderr，不然會把協定弄壞。
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

var http = builder.Services.AddHttpClient<IncidentApiClient>(http => IncidentApiClient.Configure(
    http,
    builder.Configuration["INCIDENT_API_URL"],
    builder.Configuration["APIM_SUBSCRIPTION_KEY"],
    builder.Configuration["INCIDENT_DEMO_ROLES"]));

// 連雲端的 API 時要登入：設定 INCIDENT_API_SCOPE（例如 api://<client-id>/.default），
// 就用目前登入的身分（az login 或 VS Code 的 Azure 帳號）拿 token。本機 Demo 不用設。
var scope = builder.Configuration["INCIDENT_API_SCOPE"];
if (!string.IsNullOrWhiteSpace(scope))
{
    builder.Services.AddSingleton<TokenCredential>(new DefaultAzureCredential());
    http.AddHttpMessageHandler(sp => new BearerTokenHandler(sp.GetRequiredService<TokenCredential>(), scope));
}

builder.Services.AddMcpServer()
    .WithStdioServerTransport()
    .WithIncidentTools();

await builder.Build().RunAsync();
