using Incidents.Application;
using Incidents.Domain;
using Incidents.Infrastructure.Outbox;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Incidents.Infrastructure.Persistence;

public sealed class SqlIncidentRepository(IncidentDbContext db, TimeProvider clock, OutboxSignal signal)
    : IIncidentRepository
{
    public async Task AddAsync(Incident incident, IdempotencyRecord? idempotencyKey, CancellationToken ct)
    {
        db.Incidents.Add(incident);
        if (idempotencyKey is not null) db.IdempotencyKeys.Add(idempotencyKey);
        try
        {
            await SaveWithOutboxAsync(incident, ct);
        }
        catch (DbUpdateException ex) when (idempotencyKey is not null && IsDuplicateKey(ex))
        {
            // Incident 和 outbox 的 ID 都是新產生的，會撞到的只有 idempotency key
            throw new DuplicateIdempotencyKeyException(idempotencyKey.Key);
        }
    }

    public Task<Incident?> GetAsync(Guid id, CancellationToken ct) =>
        db.Incidents.FirstOrDefaultAsync(i => i.Id == id, ct);

    public async Task<IReadOnlyList<Incident>> ListAsync(CancellationToken ct) =>
        await db.Incidents.AsNoTracking().OrderBy(i => i.CreatedAt).ToListAsync(ct);

    public async Task UpdateAsync(Incident incident, CancellationToken ct)
    {
        try
        {
            await SaveWithOutboxAsync(incident, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConcurrencyConflictException(incident.Id);
        }
    }

    public Task<IdempotencyRecord?> FindIdempotencyKeyAsync(string key, CancellationToken ct) =>
        db.IdempotencyKeys.AsNoTracking().FirstOrDefaultAsync(k => k.Key == key, ct);

    public async Task<IReadOnlyList<IncidentHistoryEntry>> HistoryAsync(Guid id, CancellationToken ct) =>
        await db.History.AsNoTracking().Where(h => h.IncidentId == id)
            .OrderBy(h => h.OccurredAt).ThenBy(h => EF.Property<long>(h, "Id")).ToListAsync(ct);

    /// <summary>
    /// Incident 的修改、它產生的事件（outbox）和稽核紀錄，用同一次 SaveChanges 存（= 同一個 transaction）：
    /// 要嘛都存進去，要嘛都沒存。事件之後由 OutboxDispatcher 送出。
    /// </summary>
    private async Task SaveWithOutboxAsync(Incident incident, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        db.Outbox.AddRange(incident.PendingEvents.Select(e => OutboxMessage.From(e, now)));
        db.History.AddRange(incident.PendingEvents.Select(IncidentHistoryEntry.From));
        await db.SaveChangesAsync(ct);
        incident.ClearPendingEvents();
        signal.Notify();
    }

    // 2627：違反主鍵或 unique 條件；2601：違反 unique 索引
    private static bool IsDuplicateKey(DbUpdateException ex) =>
        ex.InnerException is SqlException { Number: 2627 or 2601 };
}
