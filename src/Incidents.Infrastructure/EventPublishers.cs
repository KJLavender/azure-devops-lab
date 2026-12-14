using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Incidents.Infrastructure.Outbox;
using Microsoft.Extensions.Logging;

namespace Incidents.Infrastructure;

/// <summary>本機開發用：沒有 Service Bus 時，只把事件寫進 log。</summary>
public sealed class LoggingEventPublisher(ILogger<LoggingEventPublisher> logger) : IEventPublisher
{
    public Task PublishAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken ct)
    {
        foreach (var m in messages)
            logger.LogInformation("Event (local only): {Json}", m.Payload);
        return Task.CompletedTask;
    }
}

/// <summary>
/// 雲端用：把事件送到 Azure Service Bus 的 topic。
/// 用 Managed Identity 登入（DefaultAzureCredential），程式和設定裡都沒有連線字串。
/// <list type="bullet">
/// <item>MessageId = EventId：topic 開了重複偵測，outbox 重送同一個事件時，Service Bus 會直接丟掉重複的那個。</item>
/// <item>SessionId = IncidentId：同一張單的事件會照順序交給同一個接收者處理。</item>
/// </list>
/// </summary>
public sealed class ServiceBusEventPublisher : IEventPublisher, IAsyncDisposable
{
    private readonly ServiceBusClient _client;
    private readonly ServiceBusSender _sender;
    private readonly ILogger<ServiceBusEventPublisher> _logger;

    public ServiceBusEventPublisher(ServiceBusOptions options, ILogger<ServiceBusEventPublisher> logger)
    {
        _client = new ServiceBusClient(options.FullyQualifiedNamespace, new DefaultAzureCredential());
        _sender = _client.CreateSender(options.TopicName);
        _logger = logger;
    }

    public async Task PublishAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken ct)
    {
        // 一次送出整批，依 outbox 的流水號排好順序
        var batch = messages.Select(m =>
        {
            var message = new ServiceBusMessage(m.Payload)
            {
                MessageId = m.Id.ToString(),
                SessionId = m.IncidentId.ToString(),
                ContentType = "application/json",
                Subject = m.Type,
            };
            // 接上建立事件時的 trace，Application Insights 才看得到完整的一條路徑
            if (m.TraceParent is not null)
                message.ApplicationProperties["Diagnostic-Id"] = m.TraceParent;
            return message;
        }).ToList();

        await _sender.SendMessagesAsync(batch, ct);
        _logger.LogInformation("Sent {Count} event(s) to Service Bus", batch.Count);
    }

    public async ValueTask DisposeAsync()
    {
        await _sender.DisposeAsync();
        await _client.DisposeAsync();
    }
}

public sealed class ServiceBusOptions
{
    /// <summary>例如 incident-dev-sb-xxxx.servicebus.windows.net</summary>
    public string FullyQualifiedNamespace { get; set; } = "";
    public string TopicName { get; set; } = "";
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(FullyQualifiedNamespace) && !string.IsNullOrWhiteSpace(TopicName);
}
