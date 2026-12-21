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
        public IBackendGrant Open(string portalId, string backendId, CallerContext caller, string connection = "default",
            ConnectionChoices.Preference? preference = null) =>
            store.Open(portalId, backendId, caller, connection, preference, transaction, displayed);

        public Task<ConnectionChoices> ChoicesAsync(string portalId, string backendId, CallerContext caller, string mapping, CancellationToken ct) =>
            store.ChoicesAsync(portalId, backendId, caller, mapping, ct);
    }

    public IBackendGrant Open(string portalId, string backendId, CallerContext caller, string connection = "default",
        ConnectionChoices.Preference? preference = null) =>
        Open(portalId, backendId, caller, connection, preference, null, null);

    public Task<ConnectionChoices> ChoicesAsync(string portalId, string backendId, CallerContext caller, string mapping, CancellationToken ct) =>
        ((PostgresGrant)Open(portalId, backendId, caller, mapping, new(mapping, null, null))).ChoicesAsync(ct);

    private IBackendGrant Open(string portalId, string backendId, CallerContext caller, string connection, ConnectionChoices.Preference? preference, DbTransaction? transaction,
        GrantStorage.Confirmation? displayed)
    {
        var assignment = preference?.Mapping ?? connection;
        if (caller.InteractivePrincipal is not { } principal || !portals.TryGetValue(portalId, out var portal) ||
            !PortalAccess.Evaluate(portal, caller).Allowed ||
            caller.OAuthClientId is { } client && (!portal.OAuth!.Clients.ContainsKey(client) ||
                caller.EntraApplicationId != portal.OAuth.ClientId || caller.ApiAudience != portal.OAuth.Audience) ||
            portal.Backends.SingleOrDefault(b => b.Id == backendId && b.Connection == assignment) is not { Auth: BackendAuthentication.OAuth oauth } backend ||
            (backend.Choice == null) != (preference == null) ||
            connection != assignment && !MappingRevisions.Eligible(portal, backend, connection))
            throw new InvalidOperationException("Interactive backend unavailable.");

        // One slot per stable owner, independent of client, account, and endpoint changes.
        // Changes to the trust boundary make old records unreadable without creating a
        // second live key that could shadow a disconnect or account replacement.
        var key = Owner(principal, backendId, connection);
        var binding = TrustBinding(graph, portal, backend, oauth);
        var protector = Protector(protection, key, binding);
        var related = portals.Values.SelectMany(p => p.Backends.Where(b => b.Id == backendId).Select(b => (Portal: p, Backend: b))).ToArray();
        var context = new PostgresGrant.Context(portal, preference,
            preference == null ? [] : MappingRevisions.Reserved(graph, backendId),
            related.Where(pair => pair.Portal.Id == portalId).Select(pair =>
                revisions.Assignment(portalId, backendId, pair.Backend.Connection)).ToHashSet());
        return new PostgresGrant(options, time, backend with { Connection = connection }, key, binding, protector, protection, caller, transaction,
            BackendReturn.Key(portal, backend), revisions.Generation, revisions.Assignment(portalId, backendId, assignment), revisions.Portal(portalId),
            () => related.Where(pair => MappingRevisions.Eligible(pair.Portal, pair.Backend, connection))
                .Select(pair => new PostgresGrant.Mapping(pair.Portal.Origin.Authority, revisions.Portal(pair.Portal.Id),
                    revisions.Assignment(pair.Portal.Id, backendId, pair.Backend.Connection))), displayed, context);
    }

    internal static string Owner(CallerContext.Principal principal, string backendId, string connection) =>
        Digest(new { principal, backendId, connection });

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
