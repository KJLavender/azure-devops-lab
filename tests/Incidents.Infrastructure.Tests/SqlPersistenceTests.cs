using System.Data.Common;
using Incidents.Application;
using Incidents.Contracts;
using Incidents.Domain;
using Incidents.Infrastructure.Outbox;
using Incidents.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Incidents.Infrastructure.Tests;

public class MigrationTests
{
    [Fact]
    public void Migrations_match_the_model()
    {
        // 改了 DbContext 卻忘了產生 migration 時，這個測試會失敗（不用連資料庫）
        using var db = SqlServerFixture.NewContext("Server=localhost;Database=unused");

        Assert.False(db.Database.HasPendingModelChanges(),
            "The model has changes that are not in a migration. Run: dotnet ef migrations add <Name> --project src/Incidents.Infrastructure");
    }
}

[Collection(SqlServerCollection.Name)]
public class SqlPersistenceTests(SqlServerFixture sql)
{
    private static readonly TimeProvider Clock = TimeProvider.System;

    private static SqlIncidentRepository Repository(IncidentDbContext db) => new(db, Clock, new OutboxSignal());

    private static async Task<Incident> SeedAsync(string cs)
    {
        await using var db = SqlServerFixture.NewContext(cs);
        var incident = Incident.Report("EQ-A3 蝕刻機 溫度過高", "92°C", "reporter", Clock.GetUtcNow());
        await Repository(db).AddAsync(incident, null, default);
        return incident;
    }

    [Fact]
    public async Task Incident_and_its_event_are_saved_together()
    {
        var cs = await sql.CreateDatabaseAsync();

        var incident = await SeedAsync(cs);

        await using var db = SqlServerFixture.NewContext(cs);
        var saved = await db.Incidents.SingleAsync();
        Assert.Equal("EQ-A3 蝕刻機 溫度過高", saved.Title);
        var message = await db.Outbox.SingleAsync();
        Assert.Null(message.SentAt);
        var payload = IncidentStatusChangedMessage.FromJson(message.Payload)!;
        Assert.Equal(message.Id, payload.EventId);
        Assert.Equal(incident.Id, payload.IncidentId);
        Assert.Equal("Open", payload.ToStatus);
    }

    [Fact]
    public async Task If_writing_the_outbox_fails_the_incident_is_not_saved_either()
    {
        var cs = await sql.CreateDatabaseAsync();
        await using (var db = SqlServerFixture.NewContext(cs, new FailWhenWritingOutbox()))
        {
            var incident = Incident.Report("EQ-B7 薄膜沉積 溫度過高", "", "reporter", Clock.GetUtcNow());
            await Assert.ThrowsAnyAsync<Exception>(() => Repository(db).AddAsync(incident, null, default));
        }

        await using var check = SqlServerFixture.NewContext(cs);
        Assert.Equal(0, await check.Incidents.CountAsync());
        Assert.Equal(0, await check.Outbox.CountAsync());
    }

    [Fact]
    public async Task When_two_people_change_the_same_incident_the_second_save_is_rejected()
    {
        var cs = await sql.CreateDatabaseAsync();
        var seeded = await SeedAsync(cs);

        // 兩個人幾乎同時打開同一張單（都看到 Open），各自指派
        await using var alice = SqlServerFixture.NewContext(cs);
        await using var bob = SqlServerFixture.NewContext(cs);
        var a = (await Repository(alice).GetAsync(seeded.Id, default))!;
        var b = (await Repository(bob).GetAsync(seeded.Id, default))!;
        a.Assign("Alice", "lead", Clock.GetUtcNow());
        b.Assign("Bob", "lead", Clock.GetUtcNow());

        await Repository(alice).UpdateAsync(a, default);
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => Repository(bob).UpdateAsync(b, default));

        await using var check = SqlServerFixture.NewContext(cs);
        Assert.Equal("Alice", (await check.Incidents.SingleAsync()).AssignedTo);
        Assert.Equal(2, await check.Outbox.CountAsync()); // Open + Alice 的 Assigned，Bob 的沒有寫進去
    }

    [Fact]
    public async Task Outbox_sends_in_order_and_keeps_failed_messages_for_the_next_try()
    {
        var cs = await sql.CreateDatabaseAsync();
        var seeded = await SeedAsync(cs);
        await using (var db = SqlServerFixture.NewContext(cs))
        {
            var repo = Repository(db);
            var incident = (await repo.GetAsync(seeded.Id, default))!;
            incident.Assign("Alice", "lead", Clock.GetUtcNow());
            await repo.UpdateAsync(incident, default);
            incident.Resolve("更換風扇", "lead", Clock.GetUtcNow());
            await repo.UpdateAsync(incident, default);
        }

        // 第一次：Event Hub 連不上
        await using (var db = SqlServerFixture.NewContext(cs))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => new SqlOutboxStore(db, Clock).ProcessBatchAsync(
                10, (_, _) => throw new InvalidOperationException("Event Hub is down"), default));
        }
        await using (var db = SqlServerFixture.NewContext(cs))
        {
            Assert.All(await db.Outbox.ToListAsync(), m => Assert.Null(m.SentAt));
            var first = await db.Outbox.OrderBy(m => m.Sequence).FirstAsync();
            Assert.Equal(1, first.Attempts);
            Assert.Equal("Event Hub is down", first.LastError);
        }

        // 第二次：恢復了，三個事件照順序送出
        var sent = new List<string>();
        await using (var db = SqlServerFixture.NewContext(cs))
        {
            var count = await new SqlOutboxStore(db, Clock).ProcessBatchAsync(10, (batch, _) =>
            {
                sent.AddRange(batch.Select(m => IncidentStatusChangedMessage.FromJson(m.Payload)!.ToStatus));
                return Task.CompletedTask;
            }, default);
            Assert.Equal(3, count);
        }
        Assert.Equal(["Open", "Assigned", "Resolved"], sent);

        await using (var db = SqlServerFixture.NewContext(cs))
        {
            Assert.All(await db.Outbox.ToListAsync(), m => Assert.NotNull(m.SentAt));
            Assert.Equal(0, await new SqlOutboxStore(db, Clock).ProcessBatchAsync(10, (_, _) => Task.CompletedTask, default));
        }
    }

    [Fact]
    public async Task Only_one_replica_sends_at_a_time()
    {
        var cs = await sql.CreateDatabaseAsync();
        await SeedAsync(cs);

        var firstIsSending = new TaskCompletionSource();
        var letFirstFinish = new TaskCompletionSource();
        await using var replica1 = SqlServerFixture.NewContext(cs);
        await using var replica2 = SqlServerFixture.NewContext(cs);

        var first = new SqlOutboxStore(replica1, Clock).ProcessBatchAsync(10, async (_, _) =>
        {
            firstIsSending.SetResult();
            await letFirstFinish.Task;
        }, default);
        await firstIsSending.Task;

        // replica 1 還在送：replica 2 拿不到鎖，直接放棄，不會重複送
        var secondCalledSend = false;
        var second = await new SqlOutboxStore(replica2, Clock).ProcessBatchAsync(
            10, (_, _) => { secondCalledSend = true; return Task.CompletedTask; }, default);

        letFirstFinish.SetResult();
        Assert.Equal(1, await first);
        Assert.Equal(0, second);
        Assert.False(secondCalledSend);
    }

    [Fact]
    public async Task The_database_rejects_a_second_incident_with_the_same_idempotency_key()
    {
        var cs = await sql.CreateDatabaseAsync();
        var now = Clock.GetUtcNow();
        await using (var db = SqlServerFixture.NewContext(cs))
        {
            var incident = Incident.Report("EQ-C1 黃光曝光 溫度過高", "", "reporter", now);
            await Repository(db).AddAsync(incident, new IdempotencyRecord("EQ-C1-1", "hash", incident.Id, now), default);
        }

        await using (var db = SqlServerFixture.NewContext(cs))
        {
            var duplicate = Incident.Report("EQ-C1 黃光曝光 溫度過高", "", "reporter", now);
            await Assert.ThrowsAsync<DuplicateIdempotencyKeyException>(() =>
                Repository(db).AddAsync(duplicate, new IdempotencyRecord("EQ-C1-1", "hash", duplicate.Id, now), default));
        }

        await using var check = SqlServerFixture.NewContext(cs);
        Assert.Equal(1, await check.Incidents.CountAsync());
    }

    [Fact]
    public async Task Cleanup_removes_old_sent_messages_and_expired_keys_only()
    {
        var cs = await sql.CreateDatabaseAsync();
        var now = Clock.GetUtcNow();
        await using (var db = SqlServerFixture.NewContext(cs))
        {
            var incident = Incident.Report("EQ-D2 CMP 研磨 溫度過高", "", "reporter", now);
            await Repository(db).AddAsync(incident, new IdempotencyRecord("old-key", "hash", incident.Id, now.AddDays(-2)), default);
            await new SqlOutboxStore(db, Clock).ProcessBatchAsync(10, (_, _) => Task.CompletedTask, default);
            var other = Incident.Report("還沒送的", "", "reporter", now);
            await Repository(db).AddAsync(other, null, default);
        }

        await using (var db = SqlServerFixture.NewContext(cs))
        {
            var removed = await new SqlOutboxStore(db, Clock).CleanupAsync(now.AddMinutes(1), now.AddDays(-1), default);
            Assert.Equal(2, removed); // 已送出的那筆 + 過期的 key
        }

        await using var check = SqlServerFixture.NewContext(cs);
        var left = await check.Outbox.SingleAsync();
        Assert.Null(left.SentAt);
        Assert.Equal(0, await check.IdempotencyKeys.CountAsync());
        Assert.Equal(2, await check.Incidents.CountAsync());
    }

    /// <summary>模擬寫 outbox 時資料庫出錯。</summary>
    private sealed class FailWhenWritingOutbox : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default) =>
            command.CommandText.Contains("[OutboxMessages]")
                ? throw new InvalidOperationException("simulated failure while writing the outbox")
                : base.ReaderExecutingAsync(command, eventData, result, ct);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default) =>
            command.CommandText.Contains("[OutboxMessages]")
                ? throw new InvalidOperationException("simulated failure while writing the outbox")
                : base.NonQueryExecutingAsync(command, eventData, result, ct);
    }
}
