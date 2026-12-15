using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ModelContextProtocol;

namespace Incidents.Mcp;

/// <summary>API 回傳的異常資料（欄位跟 Incident API 的回應一樣）。</summary>
public sealed record Incident(
    Guid Id,
    string Title,
    string Description,
    string Status,
    string? AssignedTo,
    string? Resolution,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? ReportedBy = null);

/// <summary>
/// 呼叫 Incident API。可以直接打 API，也可以打 APIM（網址帶路徑前綴，例如 .../incidents-api）。
/// API 回錯誤時轉成中文的 McpException，AI 看得懂原因，才知道下一步要怎麼做。
/// </summary>
public sealed class IncidentApiClient(HttpClient http)
{
    public const string DefaultUrl = "http://localhost:5080";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// 設定網址和 APIM 金鑰。網址結尾一定補「/」，呼叫時用不含開頭斜線的相對路徑，
    /// 這樣 https://x.azure-api.net/incidents-api 的前綴才會保留，不會被換掉。
    /// </summary>
    public static void Configure(HttpClient http, string? baseUrl, string? subscriptionKey, string? demoRoles = null)
    {
        var url = string.IsNullOrWhiteSpace(baseUrl) ? DefaultUrl : baseUrl.Trim();
        if (!url.EndsWith('/')) url += "/";
        http.BaseAddress = new Uri(url);
        if (!string.IsNullOrWhiteSpace(subscriptionKey))
            http.DefaultRequestHeaders.Add("Ocp-Apim-Subscription-Key", subscriptionKey.Trim());
        // 本機 Demo 沒有登入時，API 用這個 header 記錄「誰做的」，稽核紀錄裡會看到是 AI 改的。
        // 正式環境看的是 token 裡的身分，這個 header 會被忽略
        http.DefaultRequestHeaders.Add("X-Demo-User", Uri.EscapeDataString(DemoActor));
        // 本機模擬權限比較小的 AI 身分，例如只給 Incidents.Read（evals/mcp-agent 用它測「沒權限要被擋」）。
        // 跟 X-Demo-User 一樣，只有本機的開發用身分會看這個 header
        if (!string.IsNullOrWhiteSpace(demoRoles))
            http.DefaultRequestHeaders.Add("X-Demo-Roles", demoRoles.Trim());
    }

    public const string DemoActor = "AI 助手（MCP）";

    public Task<List<Incident>> ListAsync(CancellationToken ct) =>
        SendAsync<List<Incident>>(HttpMethod.Get, "v1/incidents", null, ct);

    public Task<Incident> GetAsync(Guid id, CancellationToken ct) =>
        SendAsync<Incident>(HttpMethod.Get, $"v1/incidents/{id}", null, ct);

    public Task<Incident> ReportAsync(string title, string? description, CancellationToken ct) =>
        SendAsync<Incident>(HttpMethod.Post, "v1/incidents", new { title, description }, ct);

    public Task<Incident> AssignAsync(Guid id, string assignee, CancellationToken ct) =>
        SendAsync<Incident>(HttpMethod.Post, $"v1/incidents/{id}/assign", new { assignee }, ct);

    public Task<Incident> ResolveAsync(Guid id, string resolution, CancellationToken ct) =>
        SendAsync<Incident>(HttpMethod.Post, $"v1/incidents/{id}/resolve", new { resolution }, ct);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new McpException($"連不到 Incident API（{http.BaseAddress}），請確認 API 有在跑、INCIDENT_API_URL 是否正確。", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw await ToMcpExceptionAsync(response, ct);

            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new McpException("Incident API 回傳了空的內容。");
        }
    }

    private static async Task<McpException> ToMcpExceptionAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var detail = await ReadDetailAsync(response, ct);
        var message = response.StatusCode switch
        {
            HttpStatusCode.BadRequest => $"輸入資料不正確：{detail}",
            HttpStatusCode.NotFound => $"找不到這筆異常：{detail}",
            HttpStatusCode.Conflict => $"狀態順序不對：{detail} 要結案的話，請先用 assign_incident 指派處理人。",
            HttpStatusCode.Unauthorized => "API 拒絕存取（401）：還沒登入，或金鑰不對。請確認 APIM_SUBSCRIPTION_KEY，以及 INCIDENT_API_SCOPE 和 az login。",
            HttpStatusCode.Forbidden => "沒有權限（403）：登入的帳號沒有這個動作需要的角色（查看要 Incidents.Read，回報要 Incidents.Report，指派和結案要 Incidents.Resolve），請找管理員指派。",
            HttpStatusCode.TooManyRequests => RetryAfter(response) is { } s
                ? $"呼叫太頻繁（429），請等 {s} 秒後再試。"
                : "呼叫太頻繁（429），請稍後再試。",
            _ => $"Incident API 回應錯誤（HTTP {(int)response.StatusCode}）：{detail}"
        };
        return new McpException(message);
    }

    /// <summary>從 ProblemDetails 取出 detail（沒有就用 title），讀不到就回空字串。</summary>
    private static async Task<string> ReadDetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            foreach (var name in new[] { "detail", "title" })
                if (doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
                    return v.GetString() ?? "";
        }
        catch (JsonException) { }
        return "";
    }

    private static int? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta is { } d ? (int)Math.Ceiling(d.TotalSeconds) : null;
}
