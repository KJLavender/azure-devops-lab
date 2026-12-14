using System.Text.Json;

namespace Incidents.Contracts;

/// <summary>
/// 送進 Event Hub 的訊息格式。Incident API 和 Notifier 只共用這個合約，
/// 彼此不互相引用程式碼，也不直接呼叫對方。
/// </summary>
/// <param name="EventId">
/// 每個事件唯一的 ID。Event Hub 保證「至少送到一次」，同一個事件可能收到兩次，
/// 接收端用這個 ID 判斷是不是處理過了。舊版送出的訊息沒有這個欄位，讀出來會是 Guid.Empty。
/// </param>
public sealed record IncidentStatusChangedMessage(
    Guid EventId,
    Guid IncidentId,
    string? FromStatus,
    string ToStatus,
    DateTimeOffset OccurredAt)
{
    public const string EventType = "IncidentStatusChanged";

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static IncidentStatusChangedMessage? FromJson(string json) =>
        JsonSerializer.Deserialize<IncidentStatusChangedMessage>(json, JsonOptions);
}
