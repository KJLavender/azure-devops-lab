using Incidents.Application;
using Incidents.Domain;
using Incidents.Infrastructure.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Incidents.Infrastructure.Persistence;

/// <summary>
/// Incident API 自己的資料庫（只有這個服務能讀寫，Notifier 不會直接碰）。
/// 四張表：Incidents、IncidentHistory（稽核紀錄）、OutboxMessages（還沒送出的事件）、
/// IdempotencyKeys（防止重送開出兩張單）。
/// 表結構的改動用 EF Core migrations 管理，放在 Migrations 資料夾。
/// </summary>
public sealed class IncidentDbContext(DbContextOptions<IncidentDbContext> options) : DbContext(options)
{
    public const string RowVersion = "RowVersion";

    public DbSet<Incident> Incidents => Set<Incident>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();
    public DbSet<IdempotencyRecord> IdempotencyKeys => Set<IdempotencyRecord>();
    public DbSet<IncidentHistoryEntry> History => Set<IncidentHistoryEntry>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Incident>(b =>
        {
            b.ToTable("Incidents");
            b.HasKey(i => i.Id);
            b.Property(i => i.Id).ValueGeneratedNever();
            b.Property(i => i.Title).HasMaxLength(Incident.TitleMaxLength).IsRequired();
            b.Property(i => i.Description).HasMaxLength(Incident.TextMaxLength).IsRequired();
            b.Property(i => i.Status).HasConversion<string>().HasMaxLength(20);
            b.Property(i => i.AssignedTo).HasMaxLength(Incident.AssigneeMaxLength);
            b.Property(i => i.Resolution).HasMaxLength(Incident.TextMaxLength);
            // 新加的欄位：舊的資料和舊版程式寫入的資料用預設值 ''，部署新舊版並存時舊版也不會壞
            b.Property(i => i.ReportedBy).HasMaxLength(Incident.ActorMaxLength).HasDefaultValue("");
            // 樂觀鎖：SQL Server 每次更新這一列都會自動換一個新值。
            // 存檔時如果發現值跟讀出來時不一樣，代表中間被別人改過，就不會蓋掉別人的修改。
            // Domain 不需要知道這個欄位，所以用 shadow property（只存在 EF 的模型裡）。
            b.Property<byte[]>(RowVersion).IsRowVersion();
            b.Ignore(i => i.PendingEvents);
            b.HasIndex(i => i.CreatedAt);
        });

        model.Entity<OutboxMessage>(b =>
        {
            b.ToTable("OutboxMessages");
            b.HasKey(m => m.Sequence);
            b.Property(m => m.Sequence).UseIdentityColumn();
            b.HasIndex(m => m.Id).IsUnique();
            b.Property(m => m.Type).HasMaxLength(100).IsRequired();
            b.Property(m => m.Payload).IsRequired();
            b.Property(m => m.TraceParent).HasMaxLength(128);
            b.Property(m => m.LastError).HasMaxLength(OutboxMessage.ErrorMaxLength);
            // dispatcher 只找還沒送的：只為這些列建索引，送出後就不佔索引空間
            b.HasIndex(m => m.Sequence, "IX_OutboxMessages_Unsent").HasFilter("[SentAt] IS NULL");
        });

        // 稽核紀錄：只新增、不修改、不刪除（outbox 會清，這張不會）
        model.Entity<IncidentHistoryEntry>(b =>
        {
            b.ToTable("IncidentHistory");
            b.Property<long>("Id").UseIdentityColumn();
            b.HasKey("Id");
            b.Property(h => h.FromStatus).HasMaxLength(20);
            b.Property(h => h.ToStatus).HasMaxLength(20).IsRequired();
            b.Property(h => h.ChangedBy).HasMaxLength(Incident.ActorMaxLength).IsRequired();
            b.HasIndex(h => new { h.IncidentId, h.OccurredAt });
        });

        model.Entity<IdempotencyRecord>(b =>
        {
            b.ToTable("IdempotencyKeys");
            b.HasKey(k => k.Key);
            b.Property(k => k.Key).HasMaxLength(IncidentService.IdempotencyKeyMaxLength);
            b.Property(k => k.RequestHash).HasMaxLength(64).IsRequired();
            b.HasIndex(k => k.CreatedAt);
        });
    }
}

/// <summary>
/// 給 dotnet ef（產生 migration 的工具）用。產生 migration 不會連資料庫，這個連線字串只是佔位。
/// </summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<IncidentDbContext>
{
    public IncidentDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<IncidentDbContext>()
            .UseSqlServer("Server=localhost;Database=incidents;Integrated Security=true")
            .Options);
}
