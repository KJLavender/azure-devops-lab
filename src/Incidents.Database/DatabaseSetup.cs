using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Incidents.Database;

/// <summary>資料存在哪裡。顯示在服務的根目錄和 Demo 看板上。</summary>
public sealed record StorageInfo(string Kind)
{
    public const string SqlServer = "SqlServer";
    public const string InMemory = "InMemory";
    public bool IsSqlServer => Kind == SqlServer;
}

public static class DatabaseSetup
{
    /// <summary>
    /// 有設定連線字串就用 SQL Server。沒設定時，只有本機開發、測試，或明確設定 Database:InMemory=true
    /// 才能用記憶體；其他情況（例如正式環境忘了設）直接拒絕啟動，免得資料默默存在記憶體裡、重開就不見。
    /// </summary>
    /// <returns>SQL Server 的連線字串；用記憶體時回 null。</returns>
    public static string? ResolveConnectionString(IConfiguration config, IHostEnvironment env, string connectionStringName)
    {
        var connectionString = config.GetConnectionString(connectionStringName);
        if (!string.IsNullOrWhiteSpace(connectionString)) return connectionString;
        if (config.GetValue<bool>("Database:InMemory") || env.IsDevelopment() || env.IsEnvironment("Testing")) return null;

        throw new InvalidOperationException(
            $"沒有設定資料庫連線（ConnectionStrings__{connectionStringName}）。" +
            "正式環境不能把資料存在記憶體；只是要在本機試用的話，可以設定 Database__InMemory=true。");
    }

    /// <summary>SQL Server 的共同設定：雲端資料庫偶爾會短暫斷線（例如維護切換），自動重試幾次。</summary>
    public static IServiceCollection AddSqlServerDbContext<TContext>(this IServiceCollection services, string connectionString)
        where TContext : DbContext =>
        services.AddDbContext<TContext>(o => o.UseSqlServer(connectionString,
            sql => sql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(10), errorNumbersToAdd: null)));

    /// <summary>
    /// 把資料庫的表結構更新到最新版（套用還沒跑過的 migrations），再把設定裡列的 Managed Identity
    /// 建成資料庫使用者（Database:GrantReadWrite）。由服務的 `migrate` 指令呼叫：
    /// 部署時先跑這一步，再換新版本的程式；不在服務啟動時自動跑（好幾個 replica 同時啟動會搶著改表）。
    /// </summary>
    public static async Task<int> MigrateAsync<TContext>(IServiceProvider services, ILogger logger, CancellationToken ct = default)
        where TContext : DbContext
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetService<TContext>();
        if (db is null)
        {
            logger.LogError("migrate: no database is configured");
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
            // 資料庫還沒開好是常見情況（Job 會自動重試），印一行就好，不用整段 stack trace
            logger.LogError("migrate: failed: {Message}", ex.Message);
            return 1;
        }
    }

    // SQL 字串是固定的，名稱和 client ID 都用參數傳進去；
    // 在 T-SQL 裡用 QUOTENAME 包好名稱，再把 client ID 轉成 SID（跟 Entra 裡的 ID 對得上）。
    // 用 SID 建立使用者，SQL Server 不需要去查 Entra 目錄。可以重複執行。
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

    /// <summary>把一個 Managed Identity 建成資料庫使用者，只給讀寫資料的權限（不能改表結構）。</summary>
    private static async Task GrantReadWriteAsync(DbContext db, DatabaseIdentity identity, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(identity.Name) || !Guid.TryParse(identity.ClientId, out var clientId))
            throw new InvalidOperationException($"Database:GrantReadWrite 的設定不正確：name={identity.Name}, clientId={identity.ClientId}");

        await db.Database.ExecuteSqlRawAsync(GrantReadWriteSql, [identity.Name, clientId], ct);
    }
}

/// <summary>migrate 時要建成資料庫使用者的 Managed Identity。</summary>
public sealed class DatabaseIdentity
{
    public string Name { get; set; } = "";
    public string ClientId { get; set; } = "";
}
