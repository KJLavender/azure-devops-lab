using Incidents.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Testcontainers.MsSql;

namespace Incidents.Infrastructure.Tests;

/// <summary>
/// 用 Testcontainers 開一個真的 SQL Server（Docker container），整個測試專案共用一個。
/// 每個測試再建自己的資料庫，跑完全部 migrations，彼此不會互相影響。
/// 需要 Docker；CI 的 runner 有內建。
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    private readonly MsSqlContainer _container =
        new MsSqlBuilder("mcr.microsoft.com/mssql/server:2025-latest").Build();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>建一個新的空資料庫，用 migrations 建好所有的表，回傳連線字串。</summary>
    public async Task<string> CreateDatabaseAsync()
    {
        var connectionString = new SqlConnectionStringBuilder(_container.GetConnectionString())
        {
            InitialCatalog = "test_" + Guid.NewGuid().ToString("N"),
        }.ConnectionString;

        await using var db = NewContext(connectionString);
        await db.Database.MigrateAsync();
        return connectionString;
    }

    public static IncidentDbContext NewContext(string connectionString, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<IncidentDbContext>()
            .UseSqlServer(connectionString)
            .AddInterceptors(interceptors)
            .Options);
}

[CollectionDefinition(Name)]
public sealed class SqlServerCollection : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "SQL Server";
}
