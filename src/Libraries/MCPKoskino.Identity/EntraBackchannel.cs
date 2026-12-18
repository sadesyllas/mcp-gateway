using System.Net;
using System.Net.Sockets;
using MCPKoskino.Configuration;

namespace MCPKoskino.Identity;

// An OIDC metadata document can name a different JWKS URI. Constrain both requests
// and dial only the checked addresses, even if name resolution subsequently changes.
internal sealed class EntraBackchannel() : DelegatingHandler(new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseCookies = false,
    UseProxy = false,
    ConnectCallback = ConnectAsync
})
{
    private const string Authority = $"https://{EntraClaims.Environment}/organizations";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri?.AbsoluteUri is not (Authority + "/v2.0/.well-known/openid-configuration"
            or Authority + "/discovery/v2.0/keys"))
            throw new HttpRequestException("Untrusted Entra metadata endpoint.");
        return base.SendAsync(request, cancellationToken);
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellation)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellation);
        if (addresses.Length == 0 || addresses.Any(address => Destination.IsForbiddenAddress(address, allowPrivate: false)))
            throw new HttpRequestException("Untrusted Entra metadata address.");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellation);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
