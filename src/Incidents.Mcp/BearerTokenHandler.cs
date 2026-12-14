using System.Net.Http.Headers;
using Azure.Core;

namespace Incidents.Mcp;

/// <summary>每個請求都帶上 Entra ID 的 token。token 快過期時 Azure.Identity 會自己換新的。</summary>
public sealed class BearerTokenHandler(TokenCredential credential, string scope) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var token = await credential.GetTokenAsync(new TokenRequestContext([scope]), ct);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        return await base.SendAsync(request, ct);
    }
}
