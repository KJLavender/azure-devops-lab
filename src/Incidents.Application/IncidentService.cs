using Incidents.Domain;

namespace Incidents.Application;

/// <summary>
/// 三個使用案例：回報、指派、結案。
/// 流程都一樣：拿出 Incident → 讓 Domain 判斷能不能做 → 存回去 → 發事件。
/// </summary>
public sealed class IncidentService(
    IIncidentRepository repository,
    IEventPublisher publisher,
    TimeProvider clock)
{
    public async Task<IncidentDto> ReportAsync(string title, string description, CancellationToken ct = default)
    {
        var incident = Incident.Report(title, description, clock.GetUtcNow());
        await repository.AddAsync(incident, ct);
        await PublishAsync(incident, ct);
        return IncidentDto.From(incident);
    }

    public async Task<IncidentDto> AssignAsync(Guid id, string assignee, CancellationToken ct = default)
    {
        var incident = await LoadAsync(id, ct);
        incident.Assign(assignee, clock.GetUtcNow());
        await repository.UpdateAsync(incident, ct);
        await PublishAsync(incident, ct);
        return IncidentDto.From(incident);
    }

    public async Task<IncidentDto> ResolveAsync(Guid id, string resolution, CancellationToken ct = default)
    {
        var incident = await LoadAsync(id, ct);
        incident.Resolve(resolution, clock.GetUtcNow());
        await repository.UpdateAsync(incident, ct);
        await PublishAsync(incident, ct);
        return IncidentDto.From(incident);
    }

    public async Task<IncidentDto> GetAsync(Guid id, CancellationToken ct = default) =>
        IncidentDto.From(await LoadAsync(id, ct));

    public async Task<IReadOnlyList<IncidentDto>> ListAsync(CancellationToken ct = default) =>
        (await repository.ListAsync(ct)).Select(IncidentDto.From).ToList();

    private async Task<Incident> LoadAsync(Guid id, CancellationToken ct) =>
        await repository.GetAsync(id, ct) ?? throw new IncidentNotFoundException(id);

    private async Task PublishAsync(Incident incident, CancellationToken ct)
    {
        if (incident.PendingEvents.Count == 0) return;
        await publisher.PublishAsync(incident.PendingEvents.ToList(), ct);
        incident.ClearPendingEvents();
    }
}
