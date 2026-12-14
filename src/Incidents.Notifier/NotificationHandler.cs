using Incidents.Contracts;
using Incidents.Notifier.Data;

namespace Incidents.Notifier;

public enum HandleResult
{
    /// <summary>新的事件，已經記下通知。</summary>
    Recorded,
    /// <summary>這個事件處理過了（重送），什麼都不做。</summary>
    Duplicate,
    /// <summary>看不懂的訊息。重試也沒用，要送進 dead-letter 給人看。</summary>
    Invalid,
}

/// <summary>
/// 收到一筆事件就產生一筆通知紀錄。這裡不碰 Service Bus，所以可以直接寫單元測試。
/// 訊息「至少送到一次」，同一個事件可能收到兩次，所以用 EventId 去重：處理兩次的結果跟一次一樣（idempotent）。
/// </summary>
public sealed class NotificationHandler(INotificationStore store, ILogger<NotificationHandler> logger, TimeProvider clock)
{
    public async Task<HandleResult> HandleAsync(string body, CancellationToken ct = default)
    {
        IncidentStatusChangedMessage? msg;
        try
        {
            msg = IncidentStatusChangedMessage.FromJson(body);
        }
        catch (System.Text.Json.JsonException)
        {
            msg = null;
        }

        if (msg is null || string.IsNullOrWhiteSpace(msg.ToStatus))
        {
            logger.LogWarning("Skipped an event that could not be parsed: {Body}", body);
            return HandleResult.Invalid;
        }

        // 舊版送出的訊息沒有 EventId：給它一個新的，這種訊息沒辦法去重
        var eventId = msg.EventId == Guid.Empty ? Guid.NewGuid() : msg.EventId;
        var text = $"異常 {msg.IncidentId} 狀態：{msg.FromStatus ?? "(新建)"} → {msg.ToStatus}";
        var notification = new Notification(eventId, msg.IncidentId, text, msg.OccurredAt, clock.GetUtcNow());

        if (!await store.TryAddAsync(notification, ct))
        {
            logger.LogInformation("Skipped duplicate event {EventId}", eventId);
            return HandleResult.Duplicate;
        }

        logger.LogInformation("Notification: {Message}", text);
        return HandleResult.Recorded;
    }
}
