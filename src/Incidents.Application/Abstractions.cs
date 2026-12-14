using Incidents.Domain;

namespace Incidents.Application;

/// <summary>
/// 存放 Incident 的地方。實作放在 Infrastructure（SQL Server 或記憶體），換資料庫只改那一層。
/// <para>
/// Add / Update 有一個重要的約定：Incident 和它還沒送出的事件（PendingEvents）要在
/// <b>同一個 transaction</b> 裡存起來，事件寫進 outbox 表，之後由背景程式送出去。
/// 這樣不會發生「單子改了，事件卻沒送出去」的情況（Outbox pattern）。
/// </para>
/// </summary>
public interface IIncidentRepository
{
    /// <param name="idempotencyKey">有帶的話一起存，同一把 key 第二次存會丟 <see cref="DuplicateIdempotencyKeyException"/>。</param>
    Task AddAsync(Incident incident, IdempotencyRecord? idempotencyKey, CancellationToken ct);
    Task<Incident?> GetAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<Incident>> ListAsync(CancellationToken ct);
    /// <exception cref="ConcurrencyConflictException">讀出來之後，這筆資料已經被別人改過。</exception>
    Task UpdateAsync(Incident incident, CancellationToken ct);
    Task<IdempotencyRecord?> FindIdempotencyKeyAsync(string key, CancellationToken ct);
    /// <summary>這張單的所有狀態改變：誰、什麼時候、從什麼變成什麼（稽核紀錄，不會被清掉）。</summary>
    Task<IReadOnlyList<IncidentHistoryEntry>> HistoryAsync(Guid id, CancellationToken ct);
}

/// <summary>稽核紀錄的一筆。跟 Incident 的修改在同一個 transaction 寫入。</summary>
public sealed record IncidentHistoryEntry(
    Guid IncidentId,
    string? FromStatus,
    string ToStatus,
    string ChangedBy,
    DateTimeOffset OccurredAt)
{
    public static IncidentHistoryEntry From(IncidentStatusChanged e) =>
        new(e.IncidentId, e.From?.ToString(), e.To.ToString(), e.ChangedBy, e.OccurredAt);
}

/// <summary>
/// 一把 idempotency key 和它第一次建立的 Incident。
/// RequestHash 用來判斷同一把 key 是不是又拿來送不一樣的內容。
/// </summary>
public sealed record IdempotencyRecord(string Key, string RequestHash, Guid IncidentId, DateTimeOffset CreatedAt);

public sealed class IncidentNotFoundException(Guid id)
    : Exception($"找不到異常 {id}。");

/// <summary>兩個人同時改同一筆，後存的那個會收到這個例外（API 回 409）。</summary>
public sealed class ConcurrencyConflictException(Guid id)
    : Exception($"異常 {id} 剛剛被別人改過了，請重新整理後再試一次。");

/// <summary>同一把 idempotency key 已經存在（兩個重送的請求同時抵達時會發生）。</summary>
public sealed class DuplicateIdempotencyKeyException(string key)
    : Exception($"Idempotency key {key} 已經用過。");

/// <summary>同一把 idempotency key 被拿來送不一樣的內容（API 回 422）。</summary>
public sealed class IdempotencyKeyReusedException(string key)
    : Exception($"Idempotency-Key「{key}」已經用在另一筆不同內容的回報上。每一筆新的回報要用新的 key。");

public sealed record IncidentDto(
    Guid Id,
    string Title,
    string Description,
    string Status,
    string? AssignedTo,
    string? Resolution,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string ReportedBy)
{
    public static IncidentDto From(Incident i) => new(
        i.Id, i.Title, i.Description, i.Status.ToString(),
        i.AssignedTo, i.Resolution, i.CreatedAt, i.UpdatedAt, i.ReportedBy);
}

/// <param name="Replayed">true 代表這是重送的請求，回的是第一次建立的那筆，沒有新開單。</param>
public sealed record ReportResult(IncidentDto Incident, bool Replayed);
