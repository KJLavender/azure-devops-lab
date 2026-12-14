using Incidents.Application;
using Incidents.Domain;
using Incidents.Infrastructure.Persistence;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Incidents.Api;

/// <summary>
/// 把商業規則的錯誤轉成清楚的 HTTP 回應：
/// 輸入錯誤或 JSON 壞掉 → 400，狀態順序錯誤或同時被別人改過 → 409，找不到 → 404，
/// Idempotency-Key 拿來送不同內容 → 422。其他例外照常回 500。
/// </summary>
public sealed class DomainExceptionHandler(IProblemDetailsService problemDetails) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception ex, CancellationToken ct)
    {
        var (status, title) = ex switch
        {
            InvalidStatusTransitionException => (StatusCodes.Status409Conflict, "狀態順序不對"),
            ConcurrencyConflictException => (StatusCodes.Status409Conflict, "資料剛被別人改過"),
            IdempotencyKeyReusedException => (StatusCodes.Status422UnprocessableEntity, "Idempotency-Key 重複使用"),
            DomainException => (StatusCodes.Status400BadRequest, "輸入資料不正確"),
            IncidentNotFoundException => (StatusCodes.Status404NotFound, "找不到資料"),
            BadHttpRequestException bad => (bad.StatusCode, "請求格式不正確"),
            _ => (0, "")
        };
        if (status == 0) return false;

        http.Response.StatusCode = status;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = http,
            Exception = ex,
            ProblemDetails = { Status = status, Title = title, Detail = ex.Message }
        });
    }
}

/// <summary>
/// 正常回 Healthy。設定 Health__ForceFail=true 時故意回 Unhealthy，
/// 用來練習「部署壞掉的版本 → 退版」。
/// </summary>
public sealed class ForceFailHealthCheck(IConfiguration config) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        Task.FromResult(config.GetValue<bool>("Health:ForceFail")
            ? HealthCheckResult.Unhealthy("Health:ForceFail is on (rollback drill)")
            : HealthCheckResult.Healthy());
}

/// <summary>
/// 資料庫連得到才算 ready。用記憶體存資料時沒有資料庫，直接回 Healthy。
/// </summary>
public sealed class DatabaseHealthCheck(IServiceProvider services) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetService<IncidentDbContext>();
        if (db is null) return HealthCheckResult.Healthy("in-memory storage");
        return await db.Database.CanConnectAsync(ct)
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("cannot connect to the database");
    }
}
