namespace Incidents.Domain;

public enum IncidentStatus
{
    Open,
    Assigned,
    Resolved
}

/// <summary>狀態改變時產生的領域事件。From 為 null 代表剛建立。ChangedBy 是誰做的（稽核用）。</summary>
public sealed record IncidentStatusChanged(
    Guid IncidentId,
    IncidentStatus? From,
    IncidentStatus To,
    DateTimeOffset OccurredAt,
    string ChangedBy);

/// <summary>輸入不符合規則時丟出，例如標題是空的。</summary>
public class DomainException(string message) : Exception(message);

/// <summary>狀態沒照順序走時丟出，例如從 Open 直接結案。</summary>
public sealed class InvalidStatusTransitionException(IncidentStatus from, IncidentStatus to)
    : DomainException($"不能從 {from} 變成 {to}，狀態要照 Open → Assigned → Resolved 的順序走。")
{
    public IncidentStatus From { get; } = from;
    public IncidentStatus To { get; } = to;
}
