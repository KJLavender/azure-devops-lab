using Azure.Monitor.OpenTelemetry.AspNetCore;
using Incidents.Notifier;

AppContext.SetSwitch("Azure.Experimental.EnableActivitySource", true);

var builder = WebApplication.CreateBuilder(args);

var options = builder.Configuration.GetSection("EventHub").Get<NotifierOptions>() ?? new NotifierOptions();
builder.Services.AddSingleton(options);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<NotificationHandler>();
builder.Services.AddHostedService<EventHubListener>();
builder.Services.AddHealthChecks();

if (!string.IsNullOrWhiteSpace(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
    builder.Services.AddOpenTelemetry().UseAzureMonitor();

var app = builder.Build();

app.MapHealthChecks("/health");
app.MapGet("/", () => new
{
    service = "notifier",
    version = app.Configuration["APP_VERSION"] ?? "local",
    listening = options.IsConfigured
});
// 看最近收到的通知（方便展示，正式環境可以拿掉）
app.MapGet("/notifications", (NotificationHandler handler) => handler.Recent);

app.Run();

public partial class Program;
