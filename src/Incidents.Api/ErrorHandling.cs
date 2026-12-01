using Incidents.Application;
using Incidents.Domain;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Incidents.Api;

/// <summary>
/// 把商業規則的錯誤轉成清楚的 HTTP 回應：
/// 輸入錯誤或 JSON 壞掉 → 400，狀態順序錯誤 → 409，找不到 → 404。其他例外照常回 500。
/// </summary>
public sealed class DomainExceptionHandler(IProblemDetailsService problemDetails) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception ex, CancellationToken ct)
    {
        var (status, title) = ex switch
        {
            InvalidStatusTransitionException => (StatusCodes.Status409Conflict, "狀態順序不對"),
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
