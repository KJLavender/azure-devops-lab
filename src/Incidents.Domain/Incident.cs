namespace Incidents.Domain;

/// <summary>
/// 設備異常（Incident）。狀態只能照 Open → Assigned → Resolved 的順序走。
/// 這個類別只放商業規則，不知道資料庫、HTTP 或訊息佇列的存在。
/// 每個動作都要說是誰做的（by），會記在事件裡，成為稽核紀錄。
/// </summary>
public sealed class Incident
{
    private readonly List<IncidentStatusChanged> _events = [];

    // 長度上限跟資料庫欄位一樣，超過的在這裡就擋下來，回 400 而不是寫進資料庫才失敗
    public const int TitleMaxLength = 200;
    public const int TextMaxLength = 2000;
    public const int AssigneeMaxLength = 100;
    public const int ActorMaxLength = 256;

    // setter 是 private：只有這個類別自己能改。EF Core 從資料庫讀回來時也是用它們填值
    public Guid Id { get; private set; }
    public string Title { get; private set; }
    public string Description { get; private set; }
    public IncidentStatus Status { get; private set; }
    public string? AssignedTo { get; private set; }
    public string? Resolution { get; private set; }
    /// <summary>誰回報的：登入的人或系統（例如設備監控）。</summary>
    public string ReportedBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>還沒發出去的狀態改變事件。</summary>
    public IReadOnlyList<IncidentStatusChanged> PendingEvents => _events;

    // 給 EF Core 從資料庫讀回來用，程式其他地方不會呼叫
    private Incident()
    {
        Title = "";
        Description = "";
        ReportedBy = "";
    }

    private Incident(Guid id, string title, string description, string reportedBy, DateTimeOffset now)
    {
        Id = id;
        Title = title;
        Description = description;
        ReportedBy = reportedBy;
        Status = IncidentStatus.Open;
        CreatedAt = now;
        UpdatedAt = now;
    }

    public static Incident Report(string title, string description, string by, DateTimeOffset now)
    {
        by = RequireActor(by);
        if (string.IsNullOrWhiteSpace(title))
            throw new DomainException("標題不能是空的。");
        title = title.Trim();
        description = description?.Trim() ?? "";
        if (title.Length > TitleMaxLength)
            throw new DomainException($"標題不能超過 {TitleMaxLength} 個字。");
        if (description.Length > TextMaxLength)
            throw new DomainException($"說明不能超過 {TextMaxLength} 個字。");

        var incident = new Incident(Guid.NewGuid(), title, description, by, now);
        incident._events.Add(new IncidentStatusChanged(incident.Id, null, IncidentStatus.Open, now, by));
        return incident;
    }

    public void Assign(string assignee, string by, DateTimeOffset now)
    {
        by = RequireActor(by);
        if (string.IsNullOrWhiteSpace(assignee))
            throw new DomainException("要指定處理人。");
        if (assignee.Trim().Length > AssigneeMaxLength)
            throw new DomainException($"處理人名稱不能超過 {AssigneeMaxLength} 個字。");
        if (Status != IncidentStatus.Open)
            throw new InvalidStatusTransitionException(Status, IncidentStatus.Assigned);

        AssignedTo = assignee.Trim();
        ChangeStatus(IncidentStatus.Assigned, by, now);
    }

    public void Resolve(string resolution, string by, DateTimeOffset now)
    {
        by = RequireActor(by);
        if (string.IsNullOrWhiteSpace(resolution))
            throw new DomainException("結案要寫處理結果。");
        if (resolution.Trim().Length > TextMaxLength)
            throw new DomainException($"處理結果不能超過 {TextMaxLength} 個字。");
        if (Status != IncidentStatus.Assigned)
            throw new InvalidStatusTransitionException(Status, IncidentStatus.Resolved);

        Resolution = resolution.Trim();
        ChangeStatus(IncidentStatus.Resolved, by, now);
    }

    /// <summary>事件已經發出去後呼叫，避免重複發送。</summary>
    public void ClearPendingEvents() => _events.Clear();

    private void ChangeStatus(IncidentStatus next, string by, DateTimeOffset now)
    {
        var previous = Status;
        Status = next;
        UpdatedAt = now;
        _events.Add(new IncidentStatusChanged(Id, previous, next, now, by));
    }

    private static string RequireActor(string by)
    {
        if (string.IsNullOrWhiteSpace(by))
            throw new DomainException("要知道是誰做的。");
        by = by.Trim();
        return by.Length > ActorMaxLength ? by[..ActorMaxLength] : by;
    }
}
