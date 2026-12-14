using Incidents.Application;
using Incidents.Infrastructure.InMemory;
using Incidents.Infrastructure.Outbox;
using Incidents.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Incidents.Infrastructure;

/// <summary>資料存在哪裡。顯示在 API 的根目錄和 Demo 看板上。</summary>
public sealed record StorageInfo(string Kind)
{
    public bool IsSqlServer => Kind == SqlServer;
    public const string SqlServer = "SqlServer";
    public const string InMemory = "InMemory";
}

public static class DependencyInjection
{
    public const string ConnectionStringName = "Incidents";

    /// <summary>
    /// 資料庫：有設定 ConnectionStrings:Incidents 就用 SQL Server。
    /// 沒設定時，只有本機開發、測試，或明確設定 Database:InMemory=true 才能用記憶體；
    /// 其他情況（例如正式環境忘了設）直接拒絕啟動，免得資料默默存在記憶體裡、重開就不見。
    /// <para>
    /// 事件：有設定 EventHub:FullyQualifiedNamespace 和 EventHub:Name 就送 Event Hub，沒設定就只寫 log。
    /// </para>
    /// </summary>
    public static IServiceCollection AddIncidentServices(
        this IServiceCollection services, IConfiguration config, IHostEnvironment env)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IncidentService>();

        var connectionString = config.GetConnectionString(ConnectionStringName);
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            services.AddSingleton(new StorageInfo(StorageInfo.SqlServer));
            services.AddDbContext<IncidentDbContext>(o => o.UseSqlServer(connectionString,
                // 雲端資料庫偶爾會短暫斷線（例如維護切換），自動重試幾次
                sql => sql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(10), errorNumbersToAdd: null)));
            services.AddScoped<IIncidentRepository, SqlIncidentRepository>();
            services.AddScoped<IOutboxStore, SqlOutboxStore>();
        }
        else if (config.GetValue<bool>("Database:InMemory") || env.IsDevelopment() || env.IsEnvironment("Testing"))
        {
            services.AddSingleton(new StorageInfo(StorageInfo.InMemory));
            services.AddSingleton<InMemoryStore>();
            services.AddScoped<IIncidentRepository, InMemoryIncidentRepository>();
            services.AddScoped<IOutboxStore, InMemoryOutboxStore>();
        }
        else
        {
            throw new InvalidOperationException(
                $"沒有設定資料庫連線（ConnectionStrings__{ConnectionStringName}）。" +
                "正式環境不能把資料存在記憶體；只是要在本機試用的話，可以設定 Database__InMemory=true。");
        }

        // Outbox：背景把事件送出去
        services.AddSingleton(config.GetSection("Outbox").Get<OutboxOptions>() ?? new OutboxOptions());
        services.AddSingleton<OutboxSignal>();
        services.AddHostedService<OutboxDispatcher>();

        var eventHub = config.GetSection("EventHub").Get<EventHubOptions>() ?? new EventHubOptions();
        if (eventHub.IsConfigured)
        {
            services.AddSingleton(eventHub);
            services.AddSingleton<IEventPublisher, EventHubEventPublisher>();
        }
        else
        {
            services.AddSingleton<IEventPublisher, LoggingEventPublisher>();
        }

        return services;
    }

    /// <summary>
    /// 把一個 Managed Identity 建成資料庫使用者，只給讀寫資料的權限（不能改表結構）。
    /// 用 client ID 換算出 SID 建立，不需要 SQL Server 去查 Entra 目錄。可以重複執行。
    /// </summary>
    private const string GrantReadWriteSql = """
        DECLARE @name sysname = {0};
        DECLARE @sid varchar(34) = CONVERT(varchar(34), CONVERT(varbinary(16), CAST({1} AS uniqueidentifier)), 1);
        DECLARE @sql nvarchar(max);
        IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = @name)
        BEGIN
            SET @sql = N'CREATE USER ' + QUOTENAME(@name) + N' WITH SID = ' + @sid + N', TYPE = E';
            EXEC sp_executesql @sql;
        END
        SET @sql = N'ALTER ROLE db_datareader ADD MEMBER ' + QUOTENAME(@name);
        EXEC sp_executesql @sql;
        SET @sql = N'ALTER ROLE db_datawriter ADD MEMBER ' + QUOTENAME(@name);
        EXEC sp_executesql @sql;
        """;

    private static async Task GrantReadWriteAsync(IncidentDbContext db, DatabaseIdentity identity, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(identity.Name) || !Guid.TryParse(identity.ClientId, out var clientId))
            throw new InvalidOperationException($"Database:GrantReadWrite 的設定不正確：name={identity.Name}, clientId={identity.ClientId}");

        // SQL 字串是固定的，名稱和 client ID 都用參數傳進去；
        // 在 T-SQL 裡用 QUOTENAME 包好名稱，再把 client ID 轉成 SID（跟 Entra 裡的 ID 對得上）
        await db.Database.ExecuteSqlRawAsync(GrantReadWriteSql, [identity.Name, clientId], ct);
    }

    /// <summary>
    /// 把資料庫的表結構更新到最新版（套用還沒跑過的 migrations）。
    /// 由 `dotnet Incidents.Api.dll migrate` 呼叫：部署時先跑這一步，再換新版本的程式，
    /// 不在 API 啟動時自動跑（好幾個 replica 同時啟動會搶著改表）。
    /// </summary>
    public static async Task<int> MigrateDatabaseAsync(this IServiceProvider services, ILogger logger, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetService<IncidentDbContext>();
        if (db is null)
        {
            logger.LogError("migrate: no database is configured (set ConnectionStrings__{Name})", ConnectionStringName);
            return 1;
        }

        try
        {
            var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
            logger.LogInformation("migrate: {Count} pending migration(s): {Names}", pending.Count, string.Join(", ", pending));
            await db.Database.MigrateAsync(ct);
            logger.LogInformation("migrate: database is up to date");

            var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
            foreach (var identity in config.GetSection("Database:GrantReadWrite").Get<List<DatabaseIdentity>>() ?? [])
            {
                await GrantReadWriteAsync(db, identity, ct);
                logger.LogInformation("migrate: {Name} can read and write data", identity.Name);
            }
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 資料庫還沒開好是常見情況（K8s Job 會自動重試），印一行就好，不用整段 stack trace
            logger.LogError("migrate: failed: {Message}", ex.Message);
            return 1;
        }
    }
}

/// <summary>migrate 時要建成資料庫使用者的 Managed Identity。</summary>
public sealed class DatabaseIdentity
{
    public string Name { get; set; } = "";
    public string ClientId { get; set; } = "";
}
