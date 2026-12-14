using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Incidents.Notifier.Data;

/// <summary>一筆通知。EventId 是主鍵：同一個事件收到兩次，第二次寫不進去，所以不會重複通知。</summary>
public sealed record Notification(Guid EventId, Guid IncidentId, string Message, DateTimeOffset OccurredAt, DateTimeOffset ReceivedAt)
{
    public const int MessageMaxLength = 500;
}

public interface INotificationStore
{
    /// <returns>新的通知回 true；這個 EventId 已經處理過回 false。</returns>
    Task<bool> TryAddAsync(Notification notification, CancellationToken ct);

    Task<IReadOnlyList<Notification>> RecentAsync(int count, CancellationToken ct);
}

/// <summary>
/// Notifier 自己的資料庫（跟 Incident API 的資料庫分開，彼此不會直接讀對方的表）。
/// 只有一張 Notifications 表，同時也是「處理過哪些事件」的紀錄（inbox / 去重）。
/// </summary>
public sealed class NotifierDbContext(DbContextOptions<NotifierDbContext> options) : DbContext(options)
{
    public DbSet<Notification> Notifications => Set<Notification>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Notification>(b =>
        {
            b.ToTable("Notifications");
            b.HasKey(n => n.EventId);
            b.Property(n => n.EventId).ValueGeneratedNever();
            b.Property(n => n.Message).HasMaxLength(Notification.MessageMaxLength).IsRequired();
            b.HasIndex(n => n.ReceivedAt);
        });
    }
}

public sealed class SqlNotificationStore(NotifierDbContext db) : INotificationStore
{
    public async Task<bool> TryAddAsync(Notification notification, CancellationToken ct)
    {
        db.Notifications.Add(notification);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2627 or 2601 })
        {
            // 主鍵重複 = 這個事件已經處理過。由資料庫判斷，兩個 replica 同時收到也只會有一個成功
            db.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task<IReadOnlyList<Notification>> RecentAsync(int count, CancellationToken ct) =>
        await db.Notifications.AsNoTracking().OrderByDescending(n => n.ReceivedAt).Take(count).ToListAsync(ct);
}

/// <summary>只給測試和本機用：存在記憶體，重開就清空。</summary>
public sealed class InMemoryNotificationStore : INotificationStore
{
    private readonly ConcurrentDictionary<Guid, Notification> _items = new();

    public Task<bool> TryAddAsync(Notification notification, CancellationToken ct) =>
        Task.FromResult(_items.TryAdd(notification.EventId, notification));

    public Task<IReadOnlyList<Notification>> RecentAsync(int count, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Notification>>(
            _items.Values.OrderByDescending(n => n.ReceivedAt).Take(count).ToList());
}

/// <summary>給 dotnet ef（產生 migration 的工具）用，不會真的連資料庫。</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<NotifierDbContext>
{
    public NotifierDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<NotifierDbContext>()
            .UseSqlServer("Server=localhost;Database=notifier;Integrated Security=true")
            .Options);
}
