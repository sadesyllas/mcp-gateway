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

    internal sealed class Enlisted(PostgresGrantStore store, DbTransaction transaction,
        GrantStorage.Confirmation displayed) : IGrantStore
    {
        public IBackendGrant Open(string portalId, string backendId, CallerContext caller, string connection = "default") =>
            store.Open(portalId, backendId, caller, connection, transaction, displayed);
    }

    public IBackendGrant Open(string portalId, string backendId, CallerContext caller, string connection = "default") =>
        Open(portalId, backendId, caller, connection, null, null);

    private IBackendGrant Open(string portalId, string backendId, CallerContext caller, string connection, DbTransaction? transaction,
        GrantStorage.Confirmation? displayed)
    {
        if (caller.InteractivePrincipal is not { } principal || !portals.TryGetValue(portalId, out var portal) ||
            !PortalAccess.Evaluate(portal, caller).Allowed ||
            caller.OAuthClientId is { } client && (!portal.OAuth!.Clients.ContainsKey(client) ||
                caller.EntraApplicationId != portal.OAuth.ClientId || caller.ApiAudience != portal.OAuth.Audience) ||
            portal.Backends.SingleOrDefault(b => b.Id == backendId && b.Connection == connection) is not { Auth: BackendAuthentication.OAuth oauth } backend)
            throw new InvalidOperationException("Interactive backend unavailable.");

        // One slot per stable owner, independent of client, account, and endpoint changes.
        // Changes to the trust boundary make old records unreadable without creating a
        // second live key that could shadow a disconnect or account replacement.
        var key = Digest(new { principal, backendId, connection });
        var binding = TrustBinding(graph, portal, backend, oauth);
        var protector = Protector(protection, key, binding);
        return new PostgresGrant(options, time, backend, key, binding, protector, protection, caller, transaction,
            BackendReturn.Key(portal, backend), revisions.Generation, revisions.Assignment(portalId, backendId, connection), revisions.Portal(portalId),
            () => portals.Values.Where(p => p.Backends.Any(b => b.Id == backendId && b.Connection == connection))
                .Select(p => new PostgresGrant.Mapping(p.Origin.Authority, revisions.Portal(p.Id),
                    revisions.Assignment(p.Id, backendId, connection))), displayed);
    }

    internal static IDataProtector Protector(IDataProtectionProvider ring, string key, string binding) =>
        ring.CreateProtector("backend-grants-v2", key, binding);

    // Portal-only edits retire consent, leaving other portals and provider credentials intact.
    internal static string AssignmentBinding(PortalConfiguration graph, PortalDefinition portal,
        BackendDefinition backend, BackendAuthentication.OAuth oauth, bool legacy) =>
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
            Clients = legacy ? portal.OAuth.Clients.Values.OrderBy(c => c.Id, StringComparer.Ordinal) : null,
            Trust = TrustBinding(graph, portal, backend, oauth)
        });

    internal static string TrustBinding(PortalConfiguration graph, PortalDefinition portal,
        BackendDefinition backend, BackendAuthentication.OAuth oauth) =>
        Digest(new
        {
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
