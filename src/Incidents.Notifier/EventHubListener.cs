using Azure.Identity;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Consumer;
using Azure.Storage.Blobs;

namespace Incidents.Notifier;

public sealed class NotifierOptions
{
    public string FullyQualifiedNamespace { get; set; } = "";
    public string Name { get; set; } = "";
    public string ConsumerGroup { get; set; } = EventHubConsumerClient.DefaultConsumerGroupName;
    /// <summary>存讀取進度（checkpoint）的 Blob container，例如 https://xxx.blob.core.windows.net/checkpoints</summary>
    public string CheckpointContainerUri { get; set; } = "";

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(FullyQualifiedNamespace)
        && !string.IsNullOrWhiteSpace(Name)
        && !string.IsNullOrWhiteSpace(CheckpointContainerUri);
}

/// <summary>
/// 持續讀 Event Hub。每處理完一筆就把進度（checkpoint）存到 Blob，
/// 所以 Notifier 停掉再打開，會從上次讀到的地方接著讀，中間的事件不會漏掉。
/// </summary>
public sealed class EventHubListener(
    NotifierOptions options,
    NotificationHandler handler,
    ILogger<EventHubListener> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.IsConfigured)
        {
            logger.LogWarning("Event Hub is not configured; the listener will stay idle.");
            return;
        }

        var credential = new DefaultAzureCredential();
        var checkpoints = new BlobContainerClient(new Uri(options.CheckpointContainerUri), credential);
        var processor = new EventProcessorClient(
            checkpoints, options.ConsumerGroup, options.FullyQualifiedNamespace, options.Name, credential);

        processor.ProcessEventAsync += async args =>
        {
            if (!args.HasEvent) return;
            handler.Handle(args.Data.EventBody.ToString());
            await args.UpdateCheckpointAsync(args.CancellationToken);
        };
        processor.ProcessErrorAsync += args =>
        {
            logger.LogError(args.Exception, "Event Hub error in {Operation} (partition {Partition})",
                args.Operation, args.PartitionId);
            return Task.CompletedTask;
        };

        logger.LogInformation("Listening to {Namespace}/{Hub}", options.FullyQualifiedNamespace, options.Name);
        await processor.StartProcessingAsync(stoppingToken);

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // 正常關機
        }
        finally
        {
            await processor.StopProcessingAsync();
        }
    }
}
