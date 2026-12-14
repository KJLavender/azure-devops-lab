using Incidents.Application;
using Incidents.Domain;
using Incidents.Infrastructure.Outbox;

namespace Incidents.Infrastructure.InMemory;

/// <summary>
/// 只給單元測試和本機快速試用：資料存在記憶體，重開就清空，也只能跑一個 replica。
/// 行為跟 SQL 版一樣（Incident 和 outbox 一起存），但沒有 transaction 和併發檢查。
/// 正式環境一定要設定資料庫連線，沒設定時程式會拒絕啟動。
/// </summary>
public sealed class InMemoryStore
{
    internal readonly object Gate = new();
    internal readonly Dictionary<Guid, Incident> Incidents = [];
    internal readonly List<OutboxMessage> Outbox = [];
    internal readonly Dictionary<string, IdempotencyRecord> Keys = [];
    internal readonly List<IncidentHistoryEntry> History = [];
    internal readonly SemaphoreSlim DispatchLock = new(1, 1);
    internal long NextSequence;
}

public sealed class InMemoryIncidentRepository(InMemoryStore store, TimeProvider clock, OutboxSignal signal)
    : IIncidentRepository
{
    public Task AddAsync(Incident incident, IdempotencyRecord? idempotencyKey, CancellationToken ct)
    {
        lock (store.Gate)
        {
            if (idempotencyKey is not null && store.Keys.ContainsKey(idempotencyKey.Key))
                throw new DuplicateIdempotencyKeyException(idempotencyKey.Key);
            store.Incidents[incident.Id] = incident;
            if (idempotencyKey is not null) store.Keys[idempotencyKey.Key] = idempotencyKey;
            AddToOutbox(incident);
        }
        signal.Notify();
        return Task.CompletedTask;
    }

    public Task<Incident?> GetAsync(Guid id, CancellationToken ct)
    {
        lock (store.Gate) return Task.FromResult(store.Incidents.GetValueOrDefault(id));
    }

    public Task<IReadOnlyList<Incident>> ListAsync(CancellationToken ct)
    {
        lock (store.Gate)
            return Task.FromResult<IReadOnlyList<Incident>>(store.Incidents.Values.OrderBy(i => i.CreatedAt).ToList());
    }

    public Task UpdateAsync(Incident incident, CancellationToken ct)
    {
        lock (store.Gate)
        {
            store.Incidents[incident.Id] = incident;
            AddToOutbox(incident);
        }
        signal.Notify();
        return Task.CompletedTask;
    }

    public Task<IdempotencyRecord?> FindIdempotencyKeyAsync(string key, CancellationToken ct)
    {
        lock (store.Gate) return Task.FromResult(store.Keys.GetValueOrDefault(key));
    }

    public Task<IReadOnlyList<IncidentHistoryEntry>> HistoryAsync(Guid id, CancellationToken ct)
    {
        lock (store.Gate)
            return Task.FromResult<IReadOnlyList<IncidentHistoryEntry>>(store.History.Where(h => h.IncidentId == id).ToList());
    }

    private void AddToOutbox(Incident incident)
    {
        var now = clock.GetUtcNow();
        foreach (var e in incident.PendingEvents)
        {
            var message = OutboxMessage.From(e, now);
            message.AssignSequence(++store.NextSequence);
            store.Outbox.Add(message);
            store.History.Add(IncidentHistoryEntry.From(e));
        }
        incident.ClearPendingEvents();
    }
}

public sealed class InMemoryOutboxStore(InMemoryStore store, TimeProvider clock) : IOutboxStore
{
    public async Task<int> ProcessBatchAsync(
        int maxCount, Func<IReadOnlyList<OutboxMessage>, CancellationToken, Task> send, CancellationToken ct)
    {
        if (!await store.DispatchLock.WaitAsync(0, ct)) return 0;
        try
        {
            List<OutboxMessage> batch;
            lock (store.Gate)
                batch = store.Outbox.Where(m => m.SentAt is null).OrderBy(m => m.Sequence).Take(maxCount).ToList();
            if (batch.Count == 0) return 0;

            try
            {
                await send(batch, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (store.Gate) batch[0].MarkFailed(ex.Message);
                throw;
            }

            var now = clock.GetUtcNow();
            lock (store.Gate) batch.ForEach(m => m.MarkSent(now));
            return batch.Count;
        }
        finally
        {
            store.DispatchLock.Release();
        }
    }

    public Task<int> CleanupAsync(DateTimeOffset sentBefore, DateTimeOffset keysBefore, CancellationToken ct)
    {
        lock (store.Gate)
        {
            var removed = store.Outbox.RemoveAll(m => m.SentAt < sentBefore);
            foreach (var key in store.Keys.Values.Where(k => k.CreatedAt < keysBefore).Select(k => k.Key).ToList())
            {
                store.Keys.Remove(key);
                removed++;
            }
            return Task.FromResult(removed);
        }
    }
}
