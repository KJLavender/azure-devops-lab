using System.Text.Json;

namespace Incidents.Contracts;

/// <summary>
/// 送進 Event Hub 的訊息格式。Incident API 和 Notifier 只共用這個合約，
/// 彼此不互相引用程式碼，也不直接呼叫對方。
/// </summary>
public sealed record IncidentStatusChangedMessage(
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
