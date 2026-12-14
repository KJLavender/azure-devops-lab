using Azure.Identity;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Incidents.Api;
using Incidents.Application;
using Incidents.Database;
using Incidents.Infrastructure;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Mvc;

// 讓 Azure SDK（Event Hubs）也產生 trace，才看得到 API → Event Hub → Notifier 的整條路徑。
AppContext.SetSwitch("Azure.Experimental.EnableActivitySource", true);

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddIncidentServices(builder.Configuration, builder.Environment);
// 產生 OpenAPI 3.0：.NET 10 預設是 3.1，但 APIM 匯入時看不懂 3.1 的寫法（例如 type: ["null","string"]）
builder.Services.AddOpenApi(o => o.OpenApiVersion = Microsoft.OpenApi.OpenApiSpecVersion.OpenApi3_0);
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<DomainExceptionHandler>();
// /health：程式本身活著就好（liveness，失敗會被重啟）。
// /health/ready：連得到資料庫才算準備好接流量（readiness，失敗只會暫時不分流量過來，不會重啟）。
// 資料庫短暫斷線時，如果 liveness 也檢查資料庫，所有 replica 會一起被重啟，反而更糟。
builder.Services.AddHealthChecks()
    .AddCheck<ForceFailHealthCheck>("self")
    .AddCheck<DatabaseHealthCheck>("database", tags: ["ready"]);

// 有設定 Application Insights 才送監控資料；本機和測試不送。
if (!string.IsNullOrWhiteSpace(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
    // Application Insights 關掉了金鑰上傳，要用 Managed Identity（AZURE_CLIENT_ID 指定哪一個）登入才能送
    builder.Services.AddOpenTelemetry().UseAzureMonitor(o => o.Credential = new DefaultAzureCredential());

var app = builder.Build();

// `dotnet Incidents.Api.dll migrate`：只更新資料庫的表結構，做完就結束，不啟動網站。
// 部署時先跑這個（K8s Job / Container Apps Job），再換新版本的程式。
if (args.Contains("migrate"))
    return await app.Services.MigrateDatabaseAsync(app.Logger);

app.UseExceptionHandler();
// /demo/ 是給展示用的看板（wwwroot/demo/index.html），直接呼叫同一個 API。
// /demo 會自動轉到 /demo/；根目錄 / 沒有 index.html，所以還是回傳版本資訊。
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapOpenApi();
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = c => !c.Tags.Contains("ready") });
app.MapHealthChecks("/health/ready");

var version = app.Configuration["APP_VERSION"] ?? "local";
var storage = app.Services.GetRequiredService<StorageInfo>().Kind;
app.MapGet("/", () => new { service = "incident-api", version, storage })
   .WithName("GetVersion");

var incidents = app.MapGroup("/incidents").WithTags("Incidents");

// Idempotency-Key（可選）：呼叫端重送同一個請求時帶同一把 key，就不會開出兩張單，
// 回傳的是第一次建立的那筆，並加上 Idempotent-Replayed: true。
incidents.MapPost("/", async (
    ReportIncidentRequest req,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    IncidentService svc,
    HttpResponse response,
    CancellationToken ct) =>
{
    var result = await svc.ReportAsync(req.Title, req.Description ?? "", idempotencyKey, ct);
    if (result.Replayed) response.Headers["Idempotent-Replayed"] = "true";
    return Results.Created($"/incidents/{result.Incident.Id}", result.Incident);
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
return 0;

public sealed record ReportIncidentRequest(string Title, string? Description);
public sealed record AssignRequest(string Assignee);
public sealed record ResolveRequest(string Resolution);

public partial class Program;
