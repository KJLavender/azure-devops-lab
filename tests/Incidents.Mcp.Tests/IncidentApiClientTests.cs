using System.Net;
using System.Net.Http.Headers;
using ModelContextProtocol;

namespace Incidents.Mcp.Tests;

/// <summary>假的 HTTP 回應，用來測 API 不會自己產生的情況（APIM 的 401、429）。</summary>
public sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public HttpRequestMessage? Last { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Last = request;
        return Task.FromResult(respond(request));
    }
}

public class IncidentApiClientTests
{
    private static (IncidentApiClient client, StubHandler stub) Create(
        string? url, string? key, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var stub = new StubHandler(respond);
        var http = new HttpClient(stub);
        IncidentApiClient.Configure(http, url, key);
        return (new IncidentApiClient(http), stub);
    }

    private static HttpResponseMessage EmptyList() => new(HttpStatusCode.OK) { Content = new StringContent("[]") };

    [Theory]
    [InlineData("https://apim.example.net/incidents-api", "https://apim.example.net/incidents-api/v1/incidents")]
    [InlineData("https://apim.example.net/incidents-api/", "https://apim.example.net/incidents-api/v1/incidents")]
    [InlineData(null, "http://localhost:5080/v1/incidents")]
    public async Task Keeps_the_apim_path_prefix(string? baseUrl, string expected)
    {
        var (client, stub) = Create(baseUrl, null, _ => EmptyList());

        await client.ListAsync(CancellationToken.None);

        Assert.Equal(expected, stub.Last!.RequestUri!.ToString());
    }

    [Fact]
    public async Task Sends_the_subscription_key_only_when_set()
    {
        var (withKey, stub1) = Create(null, "secret", _ => EmptyList());
        var (withoutKey, stub2) = Create(null, null, _ => EmptyList());

        await withKey.ListAsync(CancellationToken.None);
        await withoutKey.ListAsync(CancellationToken.None);

        Assert.Equal("secret", stub1.Last!.Headers.GetValues("Ocp-Apim-Subscription-Key").Single());
        Assert.False(stub2.Last!.Headers.Contains("Ocp-Apim-Subscription-Key"));
    }

    [Fact]
    public async Task Sends_demo_roles_only_when_set()
    {
        var stub1 = new StubHandler(_ => EmptyList());
        var http1 = new HttpClient(stub1);
        IncidentApiClient.Configure(http1, null, null, " Incidents.Read ");
        var (withoutRoles, stub2) = Create(null, null, _ => EmptyList());

        await new IncidentApiClient(http1).ListAsync(CancellationToken.None);
        await withoutRoles.ListAsync(CancellationToken.None);

        Assert.Equal("Incidents.Read", stub1.Last!.Headers.GetValues("X-Demo-Roles").Single());
        Assert.False(stub2.Last!.Headers.Contains("X-Demo-Roles"));
    }

    [Fact]
    public async Task Unauthorized_says_to_check_the_key()
    {
        var (client, _) = Create(null, "wrong", _ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var ex = await Assert.ThrowsAsync<McpException>(() => client.ListAsync(CancellationToken.None));

        Assert.Contains("APIM_SUBSCRIPTION_KEY", ex.Message);
    }

    [Fact]
    public async Task Too_many_requests_says_how_long_to_wait()
    {
        var (client, _) = Create(null, null, _ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(42));
            return r;
        });

        var ex = await Assert.ThrowsAsync<McpException>(() => client.ListAsync(CancellationToken.None));

        Assert.Contains("429", ex.Message);
        Assert.Contains("42 秒", ex.Message);
    }

    [Fact]
    public async Task Api_down_gives_a_clear_message()
    {
        var (client, _) = Create(null, null, _ => throw new HttpRequestException("connection refused"));

        var ex = await Assert.ThrowsAsync<McpException>(() => client.ListAsync(CancellationToken.None));

        Assert.Contains("連不到 Incident API", ex.Message);
    }
}
