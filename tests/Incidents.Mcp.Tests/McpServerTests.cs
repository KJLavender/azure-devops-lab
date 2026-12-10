using System.IO.Pipelines;
using System.Net;
using System.Text.Json;
using Incidents.Application;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Incidents.Mcp.Tests;

/// <summary>測試時不送 Event Hub。</summary>
public sealed class NoopPublisher : IEventPublisher
{
    public Task PublishAsync(IReadOnlyList<Incidents.Domain.IncidentStatusChanged> events, CancellationToken ct) =>
        Task.CompletedTask;
}

/// <summary>
/// 在記憶體裡把整條路接起來：MCP client ⇄（兩條 Pipe）⇄ MCP server → HttpClient → 真的 Incident API。
/// 跟 VS Code 透過 stdio 連線一樣，只是把 stdin/stdout 換成記憶體裡的 Pipe。
/// </summary>
public sealed class McpFixture : IAsyncLifetime
{
    private readonly WebApplicationFactory<Program> _api = new WebApplicationFactory<Program>()
        .WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.ConfigureServices(s =>
            {
                s.RemoveAll<IEventPublisher>();
                s.AddSingleton<IEventPublisher, NoopPublisher>();
            });
        });

    private readonly Pipe _clientToServer = new();
    private readonly Pipe _serverToClient = new();
    private IHost? _server;

    public McpClient? Client { get; private set; }

    public async Task InitializeAsync()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(new IncidentApiClient(_api.CreateClient()));
        builder.Services.AddMcpServer()
            .WithStreamServerTransport(_clientToServer.Reader.AsStream(), _serverToClient.Writer.AsStream())
            .WithIncidentTools();
        _server = builder.Build();
        await _server.StartAsync();

        Client = await McpClient.CreateAsync(
            new StreamClientTransport(_clientToServer.Writer.AsStream(), _serverToClient.Reader.AsStream()));
    }

    public async Task DisposeAsync()
    {
        if (Client is not null) await Client.DisposeAsync();
        if (_server is not null)
        {
            await _server.StopAsync();
            _server.Dispose();
        }
        await _api.DisposeAsync();
    }
}

public class McpServerTests(McpFixture mcp) : IClassFixture<McpFixture>
{
    private async Task<CallToolResult> Call(string tool, Dictionary<string, object?> args) =>
        await mcp.Client!.CallToolAsync(tool, args);

    private static string Text(CallToolResult r) =>
        string.Concat(r.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private static JsonElement Json(CallToolResult r)
    {
        Assert.True(r.IsError != true, Text(r));
        return JsonDocument.Parse(Text(r)).RootElement;
    }

    private async Task<string> Report(string title)
    {
        var created = Json(await Call("report_incident", new() { ["title"] = title, ["description"] = "測試" }));
        return created.GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task Lists_five_tools_and_marks_queries_as_read_only()
    {
        var tools = await mcp.Client!.ListToolsAsync();

        Assert.Equal(
            ["assign_incident", "get_incident", "list_incidents", "report_incident", "resolve_incident"],
            tools.Select(t => t.Name).Order());

        bool? ReadOnly(string name) => tools.Single(t => t.Name == name).ProtocolTool.Annotations?.ReadOnlyHint;
        Assert.True(ReadOnly("list_incidents"));
        Assert.True(ReadOnly("get_incident"));
        Assert.NotEqual(true, ReadOnly("report_incident"));
        Assert.True(tools.Single(t => t.Name == "resolve_incident").ProtocolTool.Annotations?.DestructiveHint);
    }

    [Fact]
    public async Task Walks_the_whole_flow_and_keeps_chinese_readable()
    {
        var report = await Call("report_incident", new() { ["title"] = "機台 A3 溫度過高" });
        Assert.Contains("機台 A3 溫度過高", Text(report));   // 不是 機...
        var id = Json(report).GetProperty("id").GetString()!;

        var assigned = Json(await Call("assign_incident", new() { ["id"] = id, ["assignee"] = "Alice" }));
        Assert.Equal("Assigned", assigned.GetProperty("status").GetString());

        var resolved = Json(await Call("resolve_incident", new() { ["id"] = id, ["resolution"] = "更換風扇" }));
        Assert.Equal("Resolved", resolved.GetProperty("status").GetString());

        var fetched = Json(await Call("get_incident", new() { ["id"] = id }));
        Assert.Equal("更換風扇", fetched.GetProperty("resolution").GetString());
    }

    [Fact]
    public async Task Resolving_before_assigning_returns_a_chinese_error_that_says_what_to_do()
    {
        var id = await Report("沒指派就想結案");

        var result = await Call("resolve_incident", new() { ["id"] = id, ["resolution"] = "直接結案" });

        Assert.True(result.IsError);
        Assert.Contains("狀態順序不對", Text(result));
        Assert.Contains("assign_incident", Text(result));
    }

    [Fact]
    public async Task List_can_filter_by_status_on_the_mcp_side()
    {
        var open = await Report("篩選用：Open");
        var assigned = await Report("篩選用：Assigned");
        Json(await Call("assign_incident", new() { ["id"] = assigned, ["assignee"] = "Bob" }));

        var onlyAssigned = Json(await Call("list_incidents", new() { ["status"] = "assigned" }));

        var ids = onlyAssigned.EnumerateArray().Select(i => i.GetProperty("id").GetString()).ToList();
        Assert.Contains(assigned, ids);
        Assert.DoesNotContain(open, ids);
        Assert.All(onlyAssigned.EnumerateArray(), i => Assert.Equal("Assigned", i.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task Bad_status_filter_is_rejected_in_chinese()
    {
        var result = await Call("list_incidents", new() { ["status"] = "Closed" });

        Assert.True(result.IsError);
        Assert.Contains("status 只能是", Text(result));
    }

    [Fact]
    public async Task Unknown_id_returns_not_found()
    {
        var result = await Call("get_incident", new() { ["id"] = Guid.NewGuid().ToString() });

        Assert.True(result.IsError);
        Assert.Contains("找不到這筆異常", Text(result));
    }

    [Fact]
    public async Task Malformed_id_is_rejected_before_calling_the_api()
    {
        var result = await Call("get_incident", new() { ["id"] = "abc" });

        Assert.True(result.IsError);
        Assert.Contains("id 格式不對", Text(result));
    }

    [Fact]
    public async Task Empty_title_returns_bad_request_detail()
    {
        var result = await Call("report_incident", new() { ["title"] = "" });

        Assert.True(result.IsError);
        Assert.Contains("輸入資料不正確", Text(result));
        Assert.Contains("標題不能是空的", Text(result));
    }
}
