using System.Diagnostics;
using Incidents.Contracts;
using Incidents.Domain;

namespace Incidents.Infrastructure.Outbox;

/// <summary>
/// outbox 表的一筆：一個還沒送（或已經送出）的事件。
/// 跟 Incident 在同一個 transaction 寫進資料庫，之後由 <see cref="OutboxDispatcher"/> 送到 Event Hub。
/// </summary>
public sealed class OutboxMessage
{
    public const int ErrorMaxLength = 2000;

    /// <summary>資料庫自動遞增的流水號，決定送出的順序。</summary>
    public long Sequence { get; private set; }
    /// <summary>事件 ID（= 訊息裡的 EventId），接收端用它去重。</summary>
    public Guid Id { get; private set; }
    public Guid IncidentId { get; private set; }
    public string Type { get; private set; } = "";
    public string Payload { get; private set; } = "";
    /// <summary>
    /// 建立事件時的 trace ID（W3C traceparent）。送出時帶上去，
    /// Application Insights 才能把「API 收到請求 → 背景送出 → Notifier 收到」串成同一條。
    /// </summary>
    public string? TraceParent { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? SentAt { get; private set; }
    /// <summary>送失敗的次數，和最後一次的錯誤訊息，方便查問題。</summary>
    public int Attempts { get; private set; }
    public string? LastError { get; private set; }

    private OutboxMessage() { }

    public static OutboxMessage From(IncidentStatusChanged e, DateTimeOffset now)
    {
        var id = Guid.NewGuid();
        var message = new IncidentStatusChangedMessage(
            id, e.IncidentId, e.From?.ToString(), e.To.ToString(), e.OccurredAt, e.ChangedBy);
        return new OutboxMessage
        {
            Id = id,
            IncidentId = e.IncidentId,
            Type = IncidentStatusChangedMessage.EventType,
            Payload = message.ToJson(),
            TraceParent = Activity.Current?.Id,
            CreatedAt = now,
        };
    }

    /// <summary>記憶體版用：沒有資料庫幫忙產生流水號。</summary>
    internal void AssignSequence(long sequence) => Sequence = sequence;

    public void MarkSent(DateTimeOffset now) => SentAt = now;

    public void MarkFailed(string error)
    {
        Attempts++;
        LastError = error.Length > ErrorMaxLength ? error[..ErrorMaxLength] : error;
    }
}
