using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using MCPGateway.Configuration;
using MCPGateway.Core;
using Microsoft.AspNetCore.DataProtection;
using MCPGateway.Identity;
using Microsoft.EntityFrameworkCore;

namespace MCPGateway.Grants;

/// <summary>Uses the authoritative PostgreSQL primary and the host's shared, separately protected key ring.</summary>
internal sealed class PostgresGrantStore(DbContextOptions<GrantDatabase> options, IDataProtectionProvider protection,
    PortalConfiguration graph, TimeProvider time, IMappingRevisions revisions) : IGrantStore
{
    private readonly Dictionary<string, PortalDefinition> portals = graph.Portals.Values
        .DistinctBy(p => p.Id).Where(p => p.OAuth != null).ToDictionary(p => p.Id);

    internal sealed class Enlisted(PostgresGrantStore store, DbTransaction transaction) : IGrantStore
    {
        public IBackendGrant Open(string portalId, string backendId, CallerContext caller) =>
            store.Open(portalId, backendId, caller, transaction);
    }

    public IBackendGrant Open(string portalId, string backendId, CallerContext caller) =>
        Open(portalId, backendId, caller, null);

    private IBackendGrant Open(string portalId, string backendId, CallerContext caller, DbTransaction? transaction)
    {
        if (caller.InteractivePrincipal is not { } principal || !portals.TryGetValue(portalId, out var portal) ||
            !PortalAccess.Evaluate(portal, caller).Allowed ||
            caller.OAuthClientId is { } client && (!portal.OAuth!.Clients.ContainsKey(client) ||
                caller.EntraApplicationId != portal.OAuth.ClientId || caller.ApiAudience != portal.OAuth.Audience) ||
            portal.Backends.SingleOrDefault(b => b.Id == backendId) is not { Auth: BackendAuthentication.OAuth oauth } backend)
            throw new InvalidOperationException("Interactive backend unavailable.");

        // One slot per stable owner, independent of client, account, and endpoint changes.
        // Changes to the trust boundary make old records unreadable without creating a
        // second live key that could shadow a disconnect or account replacement.
        var key = Digest(new { principal, portalId, backendId });
        var binding = TrustBinding(graph, portal, backend, oauth);
        var protector = protection.CreateProtector("backend-grants-v1", key, binding);
        return new PostgresGrant(options, time, backend, key, binding, protector, protection, caller, transaction,
            BackendReturn.Key(portal, backend), revisions.Assignment(portalId, backendId), revisions.Portal(portalId));
    }

    // Keep this contract stable for existing grant payloads. Permissions additionally
    // require a live mapping revision, so changing only the tools preserves the grant.
    internal static string TrustBinding(PortalConfiguration graph, PortalDefinition portal,
        BackendDefinition backend, BackendAuthentication.OAuth oauth) =>
        Digest(new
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
            Registration = BackendReturn.Key(portal, backend),
            OAuth = oauth
        });

    internal static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
