using Azure.Identity;
using Azure.Messaging.ServiceBus;

namespace Incidents.Notifier;

public sealed class NotifierOptions
{
    /// <summary>例如 incident-dev-sb-xxxx.servicebus.windows.net</summary>
    public string FullyQualifiedNamespace { get; set; } = "";
    public string TopicName { get; set; } = "";
    public string SubscriptionName { get; set; } = "notifier";

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(FullyQualifiedNamespace) && !string.IsNullOrWhiteSpace(TopicName);
}

/// <summary>
/// 持續讀 Service Bus topic 的 notifier subscription。
/// <list type="bullet">
/// <item>Session（= IncidentId）：同一張單的事件一次只交給一個接收者、照順序處理；不同的單可以同時處理。</item>
/// <item>處理成功才 Complete；處理到一半程式掛掉，訊息會在鎖到期後重新送出，不會掉。</item>
/// <item>看不懂的訊息直接送進 dead-letter；一直失敗的訊息超過 10 次也會進 dead-letter，不會卡住後面的訊息。</item>
/// </list>
/// </summary>
public sealed class ServiceBusListener(
    NotifierOptions options,
    IServiceScopeFactory scopes,
    ILogger<ServiceBusListener> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.IsConfigured)
        {
            logger.LogWarning("Service Bus is not configured; the listener will stay idle.");
            return;
        }

        await using var client = new ServiceBusClient(options.FullyQualifiedNamespace, new DefaultAzureCredential());
        await using var processor = client.CreateSessionProcessor(options.TopicName, options.SubscriptionName,
            new ServiceBusSessionProcessorOptions
            {
                AutoCompleteMessages = false,
                MaxConcurrentSessions = 8,
                MaxConcurrentCallsPerSession = 1,
            });

        processor.ProcessMessageAsync += async args =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var handler = scope.ServiceProvider.GetRequiredService<NotificationHandler>();
            var result = await handler.HandleAsync(args.Message.Body.ToString(), args.CancellationToken);

            if (result == HandleResult.Invalid)
                await args.DeadLetterMessageAsync(args.Message, "InvalidMessage", "The body is not an IncidentStatusChanged event.",
                    args.CancellationToken);
            else
                await args.CompleteMessageAsync(args.Message, args.CancellationToken);
        };
        processor.ProcessErrorAsync += args =>
        {
            logger.LogError(args.Exception, "Service Bus error in {Source} ({EntityPath})", args.ErrorSource, args.EntityPath);
            return Task.CompletedTask;
        };

        logger.LogInformation("Listening to {Namespace}/{Topic}/{Subscription}",
            options.FullyQualifiedNamespace, options.TopicName, options.SubscriptionName);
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
