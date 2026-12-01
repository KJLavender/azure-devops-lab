using Azure.Identity;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using Incidents.Application;
using Incidents.Contracts;
using Incidents.Domain;
using Microsoft.Extensions.Logging;

namespace Incidents.Infrastructure;

internal static class EventMapping
{
    public static IncidentStatusChangedMessage ToMessage(this IncidentStatusChanged e) =>
        new(e.IncidentId, e.From?.ToString(), e.To.ToString(), e.OccurredAt);
}

/// <summary>本機開發用：沒有 Event Hub 時，只把事件寫進 log。</summary>
public sealed class LoggingEventPublisher(ILogger<LoggingEventPublisher> logger) : IEventPublisher
{
    public Task PublishAsync(IReadOnlyList<IncidentStatusChanged> events, CancellationToken ct)
    {
        foreach (var e in events)
            logger.LogInformation("Event (local only): {Json}", e.ToMessage().ToJson());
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

    public async Task PublishAsync(IReadOnlyList<IncidentStatusChanged> events, CancellationToken ct)
    {
        // 同一個 Incident 用同一個 partition key，事件順序才不會亂。
        foreach (var group in events.GroupBy(e => e.IncidentId))
        {
            using var batch = await _client.CreateBatchAsync(
                new CreateBatchOptions { PartitionKey = group.Key.ToString() }, ct);

            foreach (var e in group)
            {
                var data = new EventData(e.ToMessage().ToJson()) { ContentType = "application/json" };
                data.Properties["eventType"] = IncidentStatusChangedMessage.EventType;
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
