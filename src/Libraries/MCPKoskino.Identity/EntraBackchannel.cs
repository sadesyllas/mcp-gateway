using MCPKoskino.Configuration;
using MCPKoskino.Observability;
namespace MCPKoskino.Identity;

// An OIDC metadata document can name a different JWKS URI. Constrain both requests
// and dial only the checked addresses, even if name resolution subsequently changes.
internal sealed class EntraBackchannel(string? tenant = null) : DelegatingHandler(GuardedTransport.Create())
{
    private readonly string authority = $"https://{EntraClaims.Environment}/{tenant ?? "organizations"}";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri?.AbsoluteUri;
        if (!(request.Method == HttpMethod.Get && (uri == authority + "/v2.0/.well-known/openid-configuration"
            || uri == authority + "/discovery/v2.0/keys")) &&
            !(tenant != null && request.Method == HttpMethod.Post && uri == authority + "/oauth2/v2.0/token"))
            throw new HttpRequestException("Untrusted Entra metadata endpoint.");
        return await PortalTelemetry.SendAsync(Operation.Entra, () => base.SendAsync(request, cancellationToken));
    }
}
