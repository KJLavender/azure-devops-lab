using System.Collections.Concurrent;
using Incidents.Contracts;

namespace Incidents.Notifier;

public sealed record Notification(Guid IncidentId, string Message, DateTimeOffset OccurredAt, DateTimeOffset ReceivedAt);

/// <summary>
/// 收到一筆事件就產生一筆通知紀錄（先寫 log + 記在記憶體）。
/// 這裡不碰 Event Hub，所以可以直接寫單元測試。
/// </summary>
public sealed class NotificationHandler(ILogger<NotificationHandler> logger, TimeProvider clock)
{
    private readonly ConcurrentQueue<Notification> _recent = new();
    private const int MaxRecent = 100;

    public IReadOnlyList<Notification> Recent => _recent.Reverse().ToList();

    /// <returns>成功處理回 true；看不懂的訊息回 false（會記 log 後略過）。</returns>
    public bool Handle(string body)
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
            return false;
        }

        var text = $"異常 {msg.IncidentId} 狀態：{msg.FromStatus ?? "(新建)"} → {msg.ToStatus}";
        var notification = new Notification(msg.IncidentId, text, msg.OccurredAt, clock.GetUtcNow());

        _recent.Enqueue(notification);
        while (_recent.Count > MaxRecent && _recent.TryDequeue(out _)) { }

        logger.LogInformation("Notification: {Message}", text);
        return true;
    }
}
