using Azure.Monitor.OpenTelemetry.AspNetCore;
using Incidents.Api;
using Incidents.Application;
using Incidents.Infrastructure;
using Microsoft.Extensions.Diagnostics.HealthChecks;

// 讓 Azure SDK（Event Hubs）也產生 trace，才看得到 API → Event Hub → Notifier 的整條路徑。
AppContext.SetSwitch("Azure.Experimental.EnableActivitySource", true);

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddIncidentServices(builder.Configuration);
// 產生 OpenAPI 3.0：.NET 10 預設是 3.1，但 APIM 匯入時看不懂 3.1 的寫法（例如 type: ["null","string"]）
builder.Services.AddOpenApi(o => o.OpenApiVersion = Microsoft.OpenApi.OpenApiSpecVersion.OpenApi3_0);
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<DomainExceptionHandler>();
builder.Services.AddHealthChecks()
    .AddCheck<ForceFailHealthCheck>("self");

// 有設定 Application Insights 才送監控資料；本機和測試不送。
if (!string.IsNullOrWhiteSpace(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
    builder.Services.AddOpenTelemetry().UseAzureMonitor();

var app = builder.Build();

app.UseExceptionHandler();
// /demo/ 是給展示用的看板（wwwroot/demo/index.html），直接呼叫同一個 API。
// /demo 會自動轉到 /demo/；根目錄 / 沒有 index.html，所以還是回傳版本資訊。
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapOpenApi();
app.MapHealthChecks("/health");

var version = app.Configuration["APP_VERSION"] ?? "local";
app.MapGet("/", () => new { service = "incident-api", version })
   .WithName("GetVersion");

var incidents = app.MapGroup("/incidents").WithTags("Incidents");

incidents.MapPost("/", async (ReportIncidentRequest req, IncidentService svc, CancellationToken ct) =>
{
    var dto = await svc.ReportAsync(req.Title, req.Description ?? "", ct);
    return Results.Created($"/incidents/{dto.Id}", dto);
}).WithName("ReportIncident");

incidents.MapGet("/", (IncidentService svc, CancellationToken ct) => svc.ListAsync(ct))
    .WithName("ListIncidents");

incidents.MapGet("/{id:guid}", (Guid id, IncidentService svc, CancellationToken ct) => svc.GetAsync(id, ct))
    .WithName("GetIncident");

incidents.MapPost("/{id:guid}/assign", (Guid id, AssignRequest req, IncidentService svc, CancellationToken ct) =>
    svc.AssignAsync(id, req.Assignee, ct))
    .WithName("AssignIncident");

incidents.MapPost("/{id:guid}/resolve", (Guid id, ResolveRequest req, IncidentService svc, CancellationToken ct) =>
    svc.ResolveAsync(id, req.Resolution, ct))
    .WithName("ResolveIncident");

app.Run();

public sealed record ReportIncidentRequest(string Title, string? Description);
public sealed record AssignRequest(string Assignee);
public sealed record ResolveRequest(string Resolution);

public partial class Program;
