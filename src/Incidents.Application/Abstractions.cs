using Incidents.Domain;

namespace Incidents.Application;

/// <summary>存放 Incident 的地方。實作放在 Infrastructure，換資料庫只改那一層。</summary>
public interface IIncidentRepository
{
    Task AddAsync(Incident incident, CancellationToken ct);
    Task<Incident?> GetAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<Incident>> ListAsync(CancellationToken ct);
    Task UpdateAsync(Incident incident, CancellationToken ct);
}

/// <summary>把狀態改變事件發出去（本機寫 log，雲端送 Event Hub）。</summary>
public interface IEventPublisher
{
    Task PublishAsync(IReadOnlyList<IncidentStatusChanged> events, CancellationToken ct);
}

public sealed class IncidentNotFoundException(Guid id)
    : Exception($"找不到異常 {id}。");

public sealed record IncidentDto(
    Guid Id,
    string Title,
    string Description,
    string Status,
    string? AssignedTo,
    string? Resolution,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static IncidentDto From(Incident i) => new(
        i.Id, i.Title, i.Description, i.Status.ToString(),
        i.AssignedTo, i.Resolution, i.CreatedAt, i.UpdatedAt);
}
