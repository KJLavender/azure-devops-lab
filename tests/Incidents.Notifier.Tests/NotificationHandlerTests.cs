using System.Net;
using System.Net.Http.Json;
using Incidents.Contracts;
using Incidents.Notifier.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Incidents.Notifier.Tests;

public class NotificationHandlerTests
{
    private readonly InMemoryNotificationStore _store = new();

    private NotificationHandler NewHandler() =>
        new(_store, NullLogger<NotificationHandler>.Instance, TimeProvider.System);

    private static string Event(Guid eventId, Guid incidentId, string? from, string to) =>
        new IncidentStatusChangedMessage(eventId, incidentId, from, to, DateTimeOffset.UtcNow).ToJson();

    [Fact]
    public async Task Handles_a_valid_event()
    {
        var id = Guid.NewGuid();

        Assert.Equal(HandleResult.Recorded, await NewHandler().HandleAsync(Event(Guid.NewGuid(), id, "Open", "Assigned")));

        var n = Assert.Single(await _store.RecentAsync(10, default));
        Assert.Equal(id, n.IncidentId);
        Assert.Contains("Open → Assigned", n.Message);
    }

    [Fact]
    public async Task Created_event_is_shown_as_new()
    {
        await NewHandler().HandleAsync(Event(Guid.NewGuid(), Guid.NewGuid(), null, "Open"));

        Assert.Contains("(新建) → Open", (await _store.RecentAsync(10, default))[0].Message);
    }

    [Fact]
    public async Task The_same_event_twice_gives_one_notification()
    {
        // 至少送到一次：同一個事件可能收到兩次（例如處理完、還沒回報完成就斷線）
        var body = Event(Guid.NewGuid(), Guid.NewGuid(), "Open", "Assigned");
        var handler = NewHandler();

        Assert.Equal(HandleResult.Recorded, await handler.HandleAsync(body));
        Assert.Equal(HandleResult.Duplicate, await handler.HandleAsync(body));

        Assert.Single(await _store.RecentAsync(10, default));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task Bad_messages_are_marked_invalid_without_crashing(string body)
    {
        Assert.Equal(HandleResult.Invalid, await NewHandler().HandleAsync(body));
        Assert.Empty(await _store.RecentAsync(10, default));
    }

    [Fact]
    public void Contract_round_trips_through_json()
    {
        var original = new IncidentStatusChangedMessage(Guid.NewGuid(), Guid.NewGuid(), "Assigned", "Resolved", DateTimeOffset.UtcNow);

        var copy = IncidentStatusChangedMessage.FromJson(original.ToJson());

        Assert.Equal(original, copy);
    }
}

public class NotifierHostTests
{
    [Fact]
    public async Task Starts_without_Service_Bus_and_reports_healthy()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        var info = await client.GetFromJsonAsync<Dictionary<string, object>>("/");
        Assert.Equal("False", info!["listening"].ToString(), ignoreCase: true);
        Assert.Equal("InMemory", info["storage"].ToString());
    }
}
