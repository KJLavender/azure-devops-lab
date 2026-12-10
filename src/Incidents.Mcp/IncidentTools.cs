using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Incidents.Mcp;

/// <summary>
/// 給 AI 用的工具。查詢類標成 ReadOnly，AI 工具可以放心自動呼叫；
/// 會改資料的工具，AI 工具通常會先問使用者。結案之後不能改回來，所以 resolve 標成 Destructive。
/// </summary>
[McpServerToolType]
public sealed class IncidentTools(IncidentApiClient api)
{
    private static readonly string[] Statuses = ["Open", "Assigned", "Resolved"];

    [McpServerTool(Name = "list_incidents", Title = "列出異常", ReadOnly = true, OpenWorld = false)]
    [Description("列出所有異常。可以用 status 篩選：Open（剛回報）、Assigned（已指派）、Resolved（已結案）。")]
    public async Task<List<Incident>> ListIncidents(
        [Description("要篩選的狀態：Open、Assigned 或 Resolved。不填就列出全部。")] string? status = null,
        CancellationToken ct = default)
    {
        var all = await api.ListAsync(ct);
        if (string.IsNullOrWhiteSpace(status)) return all;

        var wanted = Statuses.FirstOrDefault(s => s.Equals(status.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException($"status 只能是 {string.Join("、", Statuses)}，收到的是「{status}」。");
        return all.Where(i => i.Status == wanted).ToList();
    }

    [McpServerTool(Name = "get_incident", Title = "查一筆異常", ReadOnly = true, OpenWorld = false)]
    [Description("用 id 查一筆異常的詳細資料。")]
    public Task<Incident> GetIncident(
        [Description("異常的 id（GUID）")] string id,
        CancellationToken ct = default) =>
        api.GetAsync(ParseId(id), ct);

    [McpServerTool(Name = "report_incident", Title = "回報異常", Destructive = false, OpenWorld = false)]
    [Description("回報一筆新的異常，狀態會是 Open。")]
    public Task<Incident> ReportIncident(
        [Description("標題，例如「機台 A3 溫度過高」，最多 200 字")] string title,
        [Description("補充說明，可以不填")] string? description = null,
        CancellationToken ct = default) =>
        api.ReportAsync(title, description, ct);

    [McpServerTool(Name = "assign_incident", Title = "指派處理人", Destructive = false, OpenWorld = false)]
    [Description("把 Open 的異常指派給處理人，狀態變成 Assigned。")]
    public Task<Incident> AssignIncident(
        [Description("異常的 id（GUID）")] string id,
        [Description("處理人名稱")] string assignee,
        CancellationToken ct = default) =>
        api.AssignAsync(ParseId(id), assignee, ct);

    [McpServerTool(Name = "resolve_incident", Title = "結案", Destructive = true, OpenWorld = false)]
    [Description("把 Assigned 的異常結案，狀態變成 Resolved。一定要先指派才能結案，結案後不能改回來。")]
    public Task<Incident> ResolveIncident(
        [Description("異常的 id（GUID）")] string id,
        [Description("處理結果，例如「更換風扇」")] string resolution,
        CancellationToken ct = default) =>
        api.ResolveAsync(ParseId(id), resolution, ct);

    private static Guid ParseId(string id) =>
        Guid.TryParse(id, out var g) ? g : throw new McpException($"id 格式不對，要是 GUID，收到的是「{id}」。");
}

public static class IncidentToolsRegistration
{
    /// <summary>中文直接輸出，不要轉成 \uXXXX，AI 和人看 log 都比較好讀。</summary>
    /// 以 SDK 的預設設定為基礎（camelCase、型別解析），只換掉編碼方式。
    public static readonly JsonSerializerOptions JsonOptions = new(McpJsonUtilities.DefaultOptions)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static IMcpServerBuilder WithIncidentTools(this IMcpServerBuilder builder) =>
        builder.WithTools<IncidentTools>(JsonOptions);
}
