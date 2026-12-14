using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;

namespace Incidents.Api;

/// <summary>
/// 誰能做什麼。角色定義在 Entra ID 的 app registration（app roles），由管理員指派給人或系統：
/// <list type="bullet">
/// <item>Incidents.Read：查看異常（例如主管、看板）</item>
/// <item>Incidents.Report：回報異常（例如設備監控系統、產線人員）</item>
/// <item>Incidents.Resolve：指派和結案（工程師）</item>
/// </list>
/// </summary>
public static class Roles
{
    public const string Read = "Incidents.Read";
    public const string Report = "Incidents.Report";
    public const string Resolve = "Incidents.Resolve";
    public static readonly string[] All = [Read, Report, Resolve];
}

public static class Policies
{
    public const string Read = "read";
    public const string Report = "report";
    public const string Resolve = "resolve";
}

public sealed class AuthOptions
{
    /// <summary>Entra ID 的 tenant。</summary>
    public string TenantId { get; set; } = "";
    /// <summary>這個 API 的 Application ID URI，例如 api://{client-id}。token 的 aud 要是它。</summary>
    public string Audience { get; set; } = "";
    /// <summary>只有明確設成 false 才會關掉（本機 Demo、CI 的 smoke test）。</summary>
    public bool Enabled { get; set; } = true;
    public bool IsConfigured => !string.IsNullOrWhiteSpace(TenantId) && !string.IsNullOrWhiteSpace(Audience);
}

public static class AuthSetup
{
    public const string DevelopmentScheme = "Development";

    /// <summary>
    /// 有設定 Auth:TenantId 和 Auth:Audience 就用 Entra ID 驗證 JWT。
    /// 沒設定時，只有本機開發、測試，或明確設定 Auth:Enabled=false 才放行（用一個開發用的假身分）；
    /// 其他情況直接拒絕啟動，免得正式環境忘了設定，API 變成誰都能改。
    /// </summary>
    public static IServiceCollection AddIncidentAuth(this IServiceCollection services, IConfiguration config, IHostEnvironment env)
    {
        var options = config.GetSection("Auth").Get<AuthOptions>() ?? new AuthOptions();

        if (options.IsConfigured && options.Enabled)
        {
            var tenant = options.TenantId;
            var clientId = options.Audience.StartsWith("api://") ? options.Audience["api://".Length..] : options.Audience;
            services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(o =>
                {
                    o.Authority = $"https://login.microsoftonline.com/{tenant}/v2.0";
                    o.MapInboundClaims = false;
                    o.TokenValidationParameters.ValidAudiences = [options.Audience, clientId];
                    // v1 和 v2 的 token 發行者寫法不一樣，兩種都接受（都是同一個 tenant）
                    o.TokenValidationParameters.ValidIssuers =
                        [$"https://login.microsoftonline.com/{tenant}/v2.0", $"https://sts.windows.net/{tenant}/"];
                    o.TokenValidationParameters.RoleClaimType = "roles";
                    o.TokenValidationParameters.NameClaimType = "preferred_username";
                });
        }
        else if (env.IsDevelopment() || env.IsEnvironment("Testing") || !options.Enabled)
        {
            services.AddAuthentication(DevelopmentScheme)
                .AddScheme<AuthenticationSchemeOptions, DevelopmentAuthHandler>(DevelopmentScheme, null);
        }
        else
        {
            throw new InvalidOperationException(
                "沒有設定身分驗證（Auth__TenantId、Auth__Audience）。正式環境不能讓 API 不用登入就能改資料；" +
                "只是要在本機試用的話，可以設定 Auth__Enabled=false。");
        }

        services.AddAuthorizationBuilder()
            .AddPolicy(Policies.Read, p => p.RequireRole(Roles.All))
            .AddPolicy(Policies.Report, p => p.RequireRole(Roles.Report))
            .AddPolicy(Policies.Resolve, p => p.RequireRole(Roles.Resolve));
        return services;
    }

    /// <summary>
    /// 誰做的：人用 email（preferred_username）；系統（例如設備監控用 client credentials 拿的 token）
    /// 沒有 email，就記「app:」加上它的 client ID。
    /// </summary>
    public static string Actor(this ClaimsPrincipal user)
    {
        var person = user.FindFirstValue("preferred_username") ?? user.FindFirstValue("name") ?? user.Identity?.Name;
        if (!string.IsNullOrWhiteSpace(person)) return person;
        var app = user.FindFirstValue("azp") ?? user.FindFirstValue("appid");
        return app is null ? "unknown" : $"app:{app}";
    }
}

/// <summary>
/// 只給本機和測試用的假身分：每個請求都當成已登入。
/// 名字可以用 X-Demo-User header 指定（Demo 看板用它顯示「誰做的」），
/// 角色預設全部都有，也可以用 X-Demo-Roles（逗號分隔）指定，用來測試沒權限的情況。
/// </summary>
public sealed class DevelopmentAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // header 只能放 ASCII，中文名字由呼叫端先做 URL 編碼
        var raw = Request.Headers["X-Demo-User"].FirstOrDefault();
        var name = string.IsNullOrWhiteSpace(raw) ? null : Uri.UnescapeDataString(raw);
        var roles = Request.Headers["X-Demo-Roles"].FirstOrDefault()?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    ?? Roles.All;
        var claims = new List<Claim> { new("name", string.IsNullOrWhiteSpace(name) ? "local-dev" : name) };
        claims.AddRange(roles.Select(r => new Claim("roles", r)));
        var identity = new ClaimsIdentity(claims, DevelopmentScheme, "name", "roles");
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), DevelopmentScheme)));
    }

    private const string DevelopmentScheme = AuthSetup.DevelopmentScheme;
}
