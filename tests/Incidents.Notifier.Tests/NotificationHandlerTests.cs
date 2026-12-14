using System.Net;
using System.Net.Http.Json;
using Incidents.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Incidents.Notifier.Tests;

public class NotificationHandlerTests
{
    private static NotificationHandler NewHandler() =>
        new(NullLogger<NotificationHandler>.Instance, TimeProvider.System);

    [Fact]
    public void Handles_a_valid_event()
    {
        var handler = NewHandler();
        var id = Guid.NewGuid();
        var body = new IncidentStatusChangedMessage(Guid.NewGuid(), id, "Open", "Assigned", DateTimeOffset.UtcNow).ToJson();

        Assert.True(handler.Handle(body));

        var n = Assert.Single(handler.Recent);
        Assert.Equal(id, n.IncidentId);
        Assert.Contains("Open → Assigned", n.Message);
    }

    [Fact]
    public void Created_event_is_shown_as_new()
    {
        var handler = NewHandler();
        var body = new IncidentStatusChangedMessage(Guid.NewGuid(), Guid.NewGuid(), null, "Open", DateTimeOffset.UtcNow).ToJson();

        handler.Handle(body);

        Assert.Contains("(新建) → Open", handler.Recent[0].Message);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("null")]
    public void Skips_bad_messages_without_crashing(string body)
    {
        var handler = NewHandler();

        Assert.False(handler.Handle(body));
        Assert.Empty(handler.Recent);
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
    public async Task Starts_without_Event_Hub_and_reports_healthy()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        var info = await client.GetFromJsonAsync<Dictionary<string, object>>("/");
        Assert.Equal("False", info!["listening"].ToString(), ignoreCase: true);
    }
}
