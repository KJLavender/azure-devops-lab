using Incidents.Notifier.Data;
using Microsoft.EntityFrameworkCore;
using Testcontainers.MsSql;

namespace Incidents.Notifier.Tests;

public class NotifierMigrationTests
{
    [Fact]
    public void Migrations_match_the_model()
    {
        using var db = SqlNotificationStoreTests.NewContext("Server=localhost;Database=unused");

        Assert.False(db.Database.HasPendingModelChanges(),
            "The model has changes that are not in a migration. Run: dotnet ef migrations add <Name> --project src/Incidents.Notifier");
    }
}

/// <summary>在真的 SQL Server 上確認：同一個事件只會存一次，重開之後也還記得。需要 Docker。</summary>
public class SqlNotificationStoreTests : IAsyncLifetime
{
    private readonly MsSqlContainer _sql = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2025-latest").Build();
    private string _connectionString = "";

    public static NotifierDbContext NewContext(string connectionString) =>
        new(new DbContextOptionsBuilder<NotifierDbContext>().UseSqlServer(connectionString).Options);

    public async Task InitializeAsync()
    {
        await _sql.StartAsync();
        _connectionString = _sql.GetConnectionString().Replace("Database=master", "Database=notifier");
        await using var db = NewContext(_connectionString);
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => _sql.DisposeAsync().AsTask();

    [Fact]
    public async Task The_same_event_is_stored_once_even_from_two_receivers()
    {
        var n = new Notification(Guid.NewGuid(), Guid.NewGuid(), "異常 狀態：Open → Assigned", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        // 兩個 replica 各自收到同一個事件
        await using var a = NewContext(_connectionString);
        await using var b = NewContext(_connectionString);
        var results = await Task.WhenAll(
            new SqlNotificationStore(a).TryAddAsync(n, default),
            new SqlNotificationStore(b).TryAddAsync(n, default));

        Assert.Single(results, r => r);
        await using var check = NewContext(_connectionString);
        Assert.Single(await new SqlNotificationStore(check).RecentAsync(10, default));
    }
}
