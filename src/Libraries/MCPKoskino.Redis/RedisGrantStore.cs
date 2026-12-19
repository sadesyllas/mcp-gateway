using System.Security.Cryptography;
using System.Text.Json;
using MCPKoskino.Configuration;
using MCPKoskino.Core;
using Microsoft.AspNetCore.DataProtection;
using StackExchange.Redis;

namespace MCPKoskino.Redis;

/// <summary>Uses the authoritative Redis primary and the host's shared, separately protected key ring.</summary>
internal sealed class RedisGrantStore(IConnectionMultiplexer connection, IDataProtectionProvider protection,
    PortalConfiguration graph, TimeProvider time) : IGrantStore
{
    private readonly Dictionary<string, PortalDefinition> portals = graph.Portals.Values
        .DistinctBy(p => p.Id).Where(p => p.OAuth != null).ToDictionary(p => p.Id);

    public IBackendGrant Open(string portalId, string backendId, CallerContext caller)
    {
        if (caller.InteractivePrincipal is not { } principal || !portals.TryGetValue(portalId, out var portal) ||
            portal.Backends.SingleOrDefault(b => b.Id == backendId) is not { Auth: BackendAuthentication.OAuth oauth } backend)
            throw new InvalidOperationException("Interactive backend unavailable.");

        // One slot per stable owner, independent of client, account, and endpoint changes.
        // Changes to the trust boundary make old records unreadable without creating a
        // second live key that could shadow a disconnect or account replacement.
        var key = "grants:v1:" + Digest(new { principal, portalId, backendId });
        var binding = Digest(new
        {
            portal.Origin,
            portal.Policy,
            portal.ApiAudiences,
            portal.Hosts,
            portal.OAuth!.ClientId,
            portal.OAuth.Audience,
            portal.OAuth.ApplicationIdUri,
            portal.OAuth.Scopes,
            Clients = portal.OAuth.Clients.Values.OrderBy(c => c.Id, StringComparer.Ordinal),
            Proxies = graph.TrustedProxies.Order(StringComparer.Ordinal),
            backend.Endpoint,
            backend.AllowPrivate,
            backend.Options.MaxSessionTime,
            backend.Options.StorageTtl,
            OAuth = oauth
        });
        var protector = protection.CreateProtector("backend-grants-v1", key, binding);
        return new RedisGrant(connection.GetDatabase(), time, backend, key, protector, caller);
    }

    internal static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
