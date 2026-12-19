using System.Net;
using System.Net.Sockets;

namespace MCPKoskino.Configuration;

/// <summary>Shared direct TLS transport policy for trusted endpoints with guarded DNS resolution.</summary>
public static class GuardedTransport
{
    /// <summary>Permit private addresses only when the bound service explicitly allows them.</summary>
    public static SocketsHttpHandler Create(bool allowPrivate = false) => new()
    {
        ActivityHeadersPropagator = null,
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectCallback = (context, ct) => ConnectAsync(context, allowPrivate, ct)
    };

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, bool allowPrivate, CancellationToken cancellation)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellation);
        if (addresses.Length == 0 || addresses.Any(address => Destination.IsForbiddenAddress(address, allowPrivate)))
            throw new HttpRequestException("Untrusted destination address.");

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
