using Azure.Identity;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Incidents.Database;
using Incidents.Notifier;
using Incidents.Notifier.Data;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

AppContext.SetSwitch("Azure.Experimental.EnableActivitySource", true);

var builder = WebApplication.CreateBuilder(args);

var options = builder.Configuration.GetSection("ServiceBus").Get<NotifierOptions>() ?? new NotifierOptions();
builder.Services.AddSingleton(options);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<NotificationHandler>();
builder.Services.AddHostedService<ServiceBusListener>();

// 通知和「處理過哪些事件」存在 Notifier 自己的資料庫（ConnectionStrings:Notifier）
var connectionString = DatabaseSetup.ResolveConnectionString(builder.Configuration, builder.Environment, "Notifier");
if (connectionString is not null)
{
    builder.Services.AddSingleton(new StorageInfo(StorageInfo.SqlServer));
    builder.Services.AddSqlServerDbContext<NotifierDbContext>(connectionString);
    builder.Services.AddScoped<INotificationStore, SqlNotificationStore>();
}
else
{
    builder.Services.AddSingleton(new StorageInfo(StorageInfo.InMemory));
    builder.Services.AddSingleton<INotificationStore, InMemoryNotificationStore>();
}

builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", tags: ["ready"]);

if (!string.IsNullOrWhiteSpace(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
    // Application Insights 關掉了金鑰上傳，要用 Managed Identity（AZURE_CLIENT_ID 指定哪一個）登入才能送
    builder.Services.AddOpenTelemetry().UseAzureMonitor(o => o.Credential = new DefaultAzureCredential());

var app = builder.Build();

// `dotnet Incidents.Notifier.dll migrate`：只更新資料表，做完就結束
if (args.Contains("migrate"))
    return await DatabaseSetup.MigrateAsync<NotifierDbContext>(app.Services, app.Logger);

app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = c => !c.Tags.Contains("ready") });
app.MapHealthChecks("/health/ready");
app.MapGet("/", (StorageInfo storage) => new
{
    service = "notifier",
    version = app.Configuration["APP_VERSION"] ?? "local",
    listening = options.IsConfigured,
    storage = storage.Kind,
});
// 看最近收到的通知（方便展示，正式環境可以拿掉）
app.MapGet("/notifications", (INotificationStore store, CancellationToken ct) => store.RecentAsync(100, ct));

app.Run();
return 0;

/// <summary>資料庫連得到才算 ready；用記憶體時直接回 Healthy。</summary>
sealed class DatabaseHealthCheck(IServiceProvider services) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetService<NotifierDbContext>();
        if (db is null) return HealthCheckResult.Healthy("in-memory storage");
        return await db.Database.CanConnectAsync(ct)
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("cannot connect to the database");
    }
}

public partial class Program;
