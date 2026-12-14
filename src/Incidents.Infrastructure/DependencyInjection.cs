using Incidents.Application;
using Incidents.Database;
using Incidents.Infrastructure.InMemory;
using Incidents.Infrastructure.Outbox;
using Incidents.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Incidents.Infrastructure;

public static class DependencyInjection
{
    public const string ConnectionStringName = "Incidents";

    /// <summary>
    /// 資料庫：有設定 ConnectionStrings:Incidents 就用 SQL Server，否則只有本機開發和測試能用記憶體
    /// （規則見 <see cref="DatabaseSetup.ResolveConnectionString"/>）。
    /// <para>
    /// 事件：有設定 ServiceBus:FullyQualifiedNamespace 和 ServiceBus:TopicName 就送 Service Bus，沒設定就只寫 log。
    /// </para>
    /// </summary>
    public static IServiceCollection AddIncidentServices(
        this IServiceCollection services, IConfiguration config, IHostEnvironment env)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IncidentService>();

        var connectionString = DatabaseSetup.ResolveConnectionString(config, env, ConnectionStringName);
        if (connectionString is not null)
        {
            services.AddSingleton(new StorageInfo(StorageInfo.SqlServer));
            services.AddSqlServerDbContext<IncidentDbContext>(connectionString);
            services.AddScoped<IIncidentRepository, SqlIncidentRepository>();
            services.AddScoped<IOutboxStore, SqlOutboxStore>();
        }
        else
        {
            services.AddSingleton(new StorageInfo(StorageInfo.InMemory));
            services.AddSingleton<InMemoryStore>();
            services.AddScoped<IIncidentRepository, InMemoryIncidentRepository>();
            services.AddScoped<IOutboxStore, InMemoryOutboxStore>();
        }

        // Outbox：背景把事件送出去
        services.AddSingleton(config.GetSection("Outbox").Get<OutboxOptions>() ?? new OutboxOptions());
        services.AddSingleton<OutboxSignal>();
        services.AddHostedService<OutboxDispatcher>();

        var serviceBus = config.GetSection("ServiceBus").Get<ServiceBusOptions>() ?? new ServiceBusOptions();
        if (serviceBus.IsConfigured)
        {
            services.AddSingleton(serviceBus);
            services.AddSingleton<IEventPublisher, ServiceBusEventPublisher>();
        }
        else
        {
            services.AddSingleton<IEventPublisher, LoggingEventPublisher>();
        }

        return services;
    }

    /// <summary>`dotnet Incidents.Api.dll migrate`：更新資料表，並建立 API 的資料庫使用者。</summary>
    public static Task<int> MigrateDatabaseAsync(this IServiceProvider services, ILogger logger, CancellationToken ct = default) =>
        DatabaseSetup.MigrateAsync<IncidentDbContext>(services, logger, ct);
}
