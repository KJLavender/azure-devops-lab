using System.Net;
using System.Net.Http.Json;
using Incidents.Application;
using Incidents.Contracts;
using Incidents.Infrastructure.Outbox;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Incidents.Api.Tests;

/// <summary>把發事件換成記錄在記憶體，方便檢查 outbox 有沒有把事件送出去。</summary>
public sealed class RecordingPublisher : IEventPublisher
{
    private readonly List<IncidentStatusChangedMessage> _published = [];

    public Task PublishAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken ct)
    {
        lock (_published) _published.AddRange(messages.Select(m => IncidentStatusChangedMessage.FromJson(m.Payload)!));
        return Task.CompletedTask;
    }

    public List<IncidentStatusChangedMessage> For(Guid incidentId)
    {
        lock (_published) return _published.Where(m => m.IncidentId == incidentId).ToList();
    }
}

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public RecordingPublisher Publisher { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IEventPublisher>();
            services.AddSingleton<IEventPublisher>(Publisher);
        });
    }
}

public class IncidentApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<IncidentDto> ReportAsync(string title = "機台 A3 溫度過高")
    {
        var res = await _client.PostAsJsonAsync("/incidents", new { title, description = "超過 90 度" });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<IncidentDto>())!;
    }

    [Fact]
    public async Task Health_returns_200()
    {
        var res = await _client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("Healthy", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Demo_page_is_served_and_root_still_returns_the_version()
    {
        var page = await _client.GetAsync("/demo/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        Assert.Contains("設備異常看板", await page.Content.ReadAsStringAsync());

        var root = await _client.GetStringAsync("/");
        Assert.Contains("\"service\":\"incident-api\"", root);
    }

    [Fact]
    public async Task Full_flow_Open_Assigned_Resolved()
    {
        var created = await ReportAsync();
        Assert.Equal("Open", created.Status);

        var assigned = await _client.PostAsJsonAsync($"/incidents/{created.Id}/assign", new { assignee = "Alice" });
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);
        Assert.Equal("Assigned", (await assigned.Content.ReadFromJsonAsync<IncidentDto>())!.Status);

        var resolved = await _client.PostAsJsonAsync($"/incidents/{created.Id}/resolve", new { resolution = "更換風扇" });
        Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);
        var dto = (await resolved.Content.ReadFromJsonAsync<IncidentDto>())!;
        Assert.Equal("Resolved", dto.Status);
        Assert.Equal("更換風扇", dto.Resolution);

        var fetched = await _client.GetFromJsonAsync<IncidentDto>($"/incidents/{created.Id}");
        Assert.Equal("Resolved", fetched!.Status);
    }

    [Fact]
    public async Task Every_status_change_publishes_an_event()
    {
        var created = await ReportAsync();
        await _client.PostAsJsonAsync($"/incidents/{created.Id}/assign", new { assignee = "Alice" });
        await _client.PostAsJsonAsync($"/incidents/{created.Id}/resolve", new { resolution = "ok" });

        // 事件先寫進 outbox，再由背景程式送出，所以等一下
        var mine = factory.Publisher.For(created.Id);
        for (var i = 0; i < 50 && mine.Count < 3; i++)
        {
            await Task.Delay(100);
            mine = factory.Publisher.For(created.Id);
        }

        Assert.Equal(["Open", "Assigned", "Resolved"], mine.Select(e => e.ToStatus));
        Assert.Equal(3, mine.Select(e => e.EventId).Distinct().Count());
    }

    [Fact]
    public async Task Same_idempotency_key_returns_the_first_incident_instead_of_a_new_one()
    {
        var key = $"EQ-A3-{Guid.NewGuid()}";
        var body = new { title = "EQ-A3 蝕刻機 溫度過高", description = "92°C" };

        var first = await PostWithKeyAsync(key, body);
        var retry = await PostWithKeyAsync(key, body);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.True(retry.Headers.Contains("Idempotent-Replayed"));
        var a = await first.Content.ReadFromJsonAsync<IncidentDto>();
        var b = await retry.Content.ReadFromJsonAsync<IncidentDto>();
        Assert.Equal(a!.Id, b!.Id);
        var all = await _client.GetFromJsonAsync<List<IncidentDto>>("/incidents");
        Assert.Single(all!, i => i.Id == a.Id);
    }

    [Fact]
    public async Task Reusing_an_idempotency_key_for_different_content_returns_422()
    {
        var key = $"key-{Guid.NewGuid()}";
        await PostWithKeyAsync(key, new { title = "EQ-A3 溫度過高", description = "" });

        var res = await PostWithKeyAsync(key, new { title = "EQ-B7 溫度過高", description = "" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
    }

    [Fact]
    public async Task Ready_check_and_root_show_the_storage()
    {
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/health/ready")).StatusCode);
        var root = await _client.GetStringAsync("/");
        Assert.Contains("\"storage\":\"InMemory\"", root);
    }

    private Task<HttpResponseMessage> PostWithKeyAsync(string key, object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/incidents") { Content = JsonContent.Create(body) };
        req.Headers.Add("Idempotency-Key", key);
        return _client.SendAsync(req);
    }

    [Fact]
    public async Task Resolve_from_Open_returns_409()
    {
        var created = await ReportAsync();

        var res = await _client.PostAsJsonAsync($"/incidents/{created.Id}/resolve", new { resolution = "直接結案" });

        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Equal("Open", (await _client.GetFromJsonAsync<IncidentDto>($"/incidents/{created.Id}"))!.Status);
    }

    [Fact]
    public async Task Empty_title_returns_400()
    {
        var res = await _client.PostAsJsonAsync("/incidents", new { title = "" });

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Broken_json_returns_400_not_500()
    {
        var res = await _client.PostAsync("/incidents",
            new StringContent("{\"title\": ", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Chinese_text_round_trips()
    {
        var created = await ReportAsync("機台 A3 溫度過高");

        Assert.Equal("機台 A3 溫度過高", created.Title);
    }

    [Fact]
    public async Task Unknown_id_returns_404()
    {
        var res = await _client.PostAsJsonAsync($"/incidents/{Guid.NewGuid()}/assign", new { assignee = "Alice" });

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task OpenApi_document_is_available_for_APIM_import()
    {
        var json = await _client.GetStringAsync("/openapi/v1.json");

        Assert.Contains("/incidents/{id}/resolve", json);
    }

    [Fact]
    public async Task OpenApi_document_is_version_3_0_so_APIM_can_parse_it()
    {
        var json = await _client.GetStringAsync("/openapi/v1.json");
        using var doc = System.Text.Json.JsonDocument.Parse(json);

        Assert.StartsWith("3.0", doc.RootElement.GetProperty("openapi").GetString());
        Assert.DoesNotContain("\"null\"", json); // 3.1 才有的 type: ["null", ...]
    }
}

public class HealthForceFailTests
{
    [Fact]
    public async Task Health_returns_503_when_ForceFail_is_on()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("Health:ForceFail", "true"));

        var res = await factory.CreateClient().GetAsync("/health");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
    }
}
