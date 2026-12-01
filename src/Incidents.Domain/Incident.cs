namespace Incidents.Domain;

/// <summary>
/// 設備異常（Incident）。狀態只能照 Open → Assigned → Resolved 的順序走。
/// 這個類別只放商業規則，不知道資料庫、HTTP 或 Event Hub 的存在。
/// </summary>
public sealed class Incident
{
    private readonly List<IncidentStatusChanged> _events = [];

    public Guid Id { get; }
    public string Title { get; }
    public string Description { get; }
    public IncidentStatus Status { get; private set; }
    public string? AssignedTo { get; private set; }
    public string? Resolution { get; private set; }
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>還沒發出去的狀態改變事件。</summary>
    public IReadOnlyList<IncidentStatusChanged> PendingEvents => _events;

    private Incident(Guid id, string title, string description, DateTimeOffset now)
    {
        Id = id;
        Title = title;
        Description = description;
        Status = IncidentStatus.Open;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public static Incident Report(string title, string description, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new DomainException("標題不能是空的。");
        if (title.Length > 200)
            throw new DomainException("標題不能超過 200 個字。");

        var incident = new Incident(Guid.NewGuid(), title.Trim(), description?.Trim() ?? "", now);
        incident._events.Add(new IncidentStatusChanged(incident.Id, null, IncidentStatus.Open, now));
        return incident;
    }

    public void Assign(string assignee, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(assignee))
            throw new DomainException("要指定處理人。");
        if (Status != IncidentStatus.Open)
            throw new InvalidStatusTransitionException(Status, IncidentStatus.Assigned);

        AssignedTo = assignee.Trim();
        ChangeStatus(IncidentStatus.Assigned, now);
    }

    public void Resolve(string resolution, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(resolution))
            throw new DomainException("結案要寫處理結果。");
        if (Status == IncidentStatus.Resolved)
            throw new InvalidStatusTransitionException(Status, IncidentStatus.Resolved);

        Resolution = resolution.Trim();
        ChangeStatus(IncidentStatus.Resolved, now);
    }

    /// <summary>事件已經發出去後呼叫，避免重複發送。</summary>
    public void ClearPendingEvents() => _events.Clear();

    private void ChangeStatus(IncidentStatus next, DateTimeOffset now)
    {
        var previous = Status;
        Status = next;
        UpdatedAt = now;
        _events.Add(new IncidentStatusChanged(Id, previous, next, now));
    }
}
