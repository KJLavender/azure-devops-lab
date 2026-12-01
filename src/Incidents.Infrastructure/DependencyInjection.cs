using Incidents.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Incidents.Infrastructure;

public static class DependencyInjection
{
    /// <summary>
    /// 有設定 EventHub:FullyQualifiedNamespace 和 EventHub:Name 就送 Event Hub，
    /// 沒設定（本機開發、測試）就只寫 log。
    /// </summary>
    public static IServiceCollection AddIncidentServices(this IServiceCollection services, IConfiguration config)
    {
        var eventHub = config.GetSection("EventHub").Get<EventHubOptions>() ?? new EventHubOptions();

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IIncidentRepository, InMemoryIncidentRepository>();
        services.AddScoped<IncidentService>();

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
}
