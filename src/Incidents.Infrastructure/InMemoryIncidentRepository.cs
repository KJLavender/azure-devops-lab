using System.Collections.Concurrent;
using Incidents.Application;
using Incidents.Domain;

namespace Incidents.Infrastructure;

/// <summary>
/// 先用記憶體存資料，重開就清空。之後要換成 SQL / Cosmos DB，
/// 只要另外寫一個 IIncidentRepository 的實作，Domain 和 Application 都不用改。
/// </summary>
public sealed class InMemoryIncidentRepository : IIncidentRepository
{
    private readonly ConcurrentDictionary<Guid, Incident> _store = new();

    public Task AddAsync(Incident incident, CancellationToken ct)
    {
        _store[incident.Id] = incident;
        return Task.CompletedTask;
    }

    public Task<Incident?> GetAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(_store.GetValueOrDefault(id));

    public Task<IReadOnlyList<Incident>> ListAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Incident>>(_store.Values.OrderBy(i => i.CreatedAt).ToList());

    public Task UpdateAsync(Incident incident, CancellationToken ct)
    {
        _store[incident.Id] = incident;
        return Task.CompletedTask;
    }
}
