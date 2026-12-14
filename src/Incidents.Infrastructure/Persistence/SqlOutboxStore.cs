using Incidents.Infrastructure.Outbox;
using Microsoft.EntityFrameworkCore;

namespace Incidents.Infrastructure.Persistence;

public sealed class SqlOutboxStore(IncidentDbContext db, TimeProvider clock) : IOutboxStore
{
    // sp_getapplock：SQL Server 內建的「具名鎖」。LockTimeout = 0 代表拿不到就馬上放棄。
    // 鎖綁在 transaction 上，commit 或 rollback（包括程式掛掉、連線斷掉）時自動放開，
    // 所以送到一半的那台掛了，下一輪就會由另一台接手。
    private const string TryLockSql = """
        DECLARE @result int;
        EXEC @result = sp_getapplock
            @Resource = N'incidents-outbox-dispatcher',
            @LockMode = N'Exclusive',
            @LockOwner = N'Transaction',
            @LockTimeout = 0;
        SELECT @result AS [Value];
        """;

    public Task<int> ProcessBatchAsync(
        int maxCount, Func<IReadOnlyList<OutboxMessage>, CancellationToken, Task> send, CancellationToken ct)
    {
        // 有開連線失敗自動重試（EnableRetryOnFailure）時，自己開的 transaction 要包在 execution strategy 裡
        var strategy = db.Database.CreateExecutionStrategy();
        return strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            var locked = (await db.Database.SqlQueryRaw<int>(TryLockSql).ToListAsync(ct)).Single();
            if (locked < 0) return 0; // 另一台 replica 正在送

            var batch = await db.Outbox
                .Where(m => m.SentAt == null)
                .OrderBy(m => m.Sequence)
                .Take(maxCount)
                .ToListAsync(ct);
            if (batch.Count == 0)
            {
                await tx.CommitAsync(ct);
                return 0;
            }

            try
            {
                await send(batch, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 記下失敗原因，訊息保持「還沒送」，下一輪再試
                batch[0].MarkFailed(ex.Message);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                throw;
            }

            var now = clock.GetUtcNow();
            batch.ForEach(m => m.MarkSent(now));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return batch.Count;
        });
    }

    public async Task<int> CleanupAsync(DateTimeOffset sentBefore, DateTimeOffset keysBefore, CancellationToken ct)
    {
        var messages = await db.Outbox.Where(m => m.SentAt < sentBefore).ExecuteDeleteAsync(ct);
        var keys = await db.IdempotencyKeys.Where(k => k.CreatedAt < keysBefore).ExecuteDeleteAsync(ct);
        return messages + keys;
    }
}
