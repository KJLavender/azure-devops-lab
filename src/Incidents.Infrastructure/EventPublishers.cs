using Azure.Identity;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using Incidents.Infrastructure.Outbox;
using Microsoft.Extensions.Logging;

namespace Incidents.Infrastructure;

/// <summary>本機開發用：沒有 Event Hub 時，只把事件寫進 log。</summary>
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
/// 雲端用：把事件送到 Azure Event Hub。
/// 用 Managed Identity 登入（DefaultAzureCredential），程式和設定裡都沒有連線字串。
/// </summary>
public sealed class EventHubEventPublisher : IEventPublisher, IAsyncDisposable
{
    private readonly EventHubProducerClient _client;
    private readonly ILogger<EventHubEventPublisher> _logger;

    public EventHubEventPublisher(EventHubOptions options, ILogger<EventHubEventPublisher> logger)
    {
        _client = new EventHubProducerClient(
            options.FullyQualifiedNamespace, options.Name, new DefaultAzureCredential());
        _logger = logger;
    }

    public async Task PublishAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken ct)
    {
        // 同一個 Incident 用同一個 partition key，事件順序才不會亂。
        // GroupBy 會保留原本的順序（outbox 的流水號）。
        foreach (var group in messages.GroupBy(m => m.IncidentId))
        {
            using var batch = await _client.CreateBatchAsync(
                new CreateBatchOptions { PartitionKey = group.Key.ToString() }, ct);

            foreach (var m in group)
            {
                var data = new EventData(m.Payload)
                {
                    ContentType = "application/json",
                    MessageId = m.Id.ToString(),
                };
                data.Properties["eventType"] = m.Type;
                // 接上建立事件時的 trace，Application Insights 才看得到完整的一條路徑
                if (m.TraceParent is not null)
                    data.Properties["Diagnostic-Id"] = m.TraceParent;
                if (!batch.TryAdd(data))
                    throw new InvalidOperationException("事件太大，放不進同一個 batch。");
            }

            await _client.SendAsync(batch, ct);
            _logger.LogInformation("Sent {Count} event(s) for incident {IncidentId} to Event Hub",
                batch.Count, group.Key);
        }
    }

    public ValueTask DisposeAsync() => _client.DisposeAsync();
}

public sealed class EventHubOptions
{
    public string FullyQualifiedNamespace { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(FullyQualifiedNamespace) && !string.IsNullOrWhiteSpace(Name);
}
