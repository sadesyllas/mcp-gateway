using MCPGateway.Configuration;
using MCPGateway.Core;
using Microsoft.EntityFrameworkCore;
using static MCPGateway.Grants.PostgresGrantStore;

namespace MCPGateway.Grants;

// Run once before serving traffic, with the entire graph and the old fleet drained.
// Deleting absent digests makes a later rollback or re-add get a new random revision.
// No grant rows, user identifiers or credentials are needed during this transition.
internal sealed class MappingRevisions(PortalConfiguration graph) : IMappingRevisions
{
    private readonly Dictionary<(string Portal, string Backend, string Connection), Guid> assignments = [];
    private readonly Dictionary<string, string> portals = [];

    public Guid Assignment(string portal, string backend, string connection) => assignments[(portal, backend, connection)];
    public string Portal(string portal) => portals[portal];

    internal async Task InitializeAsync(GrantDatabase db, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE backend_auth.named_mappings IN SHARE ROW EXCLUSIVE MODE", ct);
        // A mixed restore must not leave the old tables usable by a legacy reader.
        if (await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('backend_auth.grants') IS NOT NULL OR
                to_regclass('backend_auth.mappings') IS NOT NULL AS "Value"
            """).SingleAsync(ct))
            throw new InvalidOperationException("Legacy backend storage is still present.");
        var previous = await db.Mappings.ToDictionaryAsync(m => m.Id, ct);

        Guid RetainOrCreate(string id)
        {
            if (previous.Remove(id, out var current))
                return current.Revision;
            var revision = Guid.NewGuid();
            db.Mappings.Add(new() { Id = id, Revision = revision });
            return revision;
        }

        foreach (var portal in graph.Portals.Values.DistinctBy(p => p.Id))
        {
            foreach (var backend in portal.Backends)
            {
                var id = Digest(new
                {
                    Portal = portal.Id,
                    backend.Id,
                    backend.Code,
                    backend.Connection,
                    Trust = portal.OAuth != null && backend.Auth is BackendAuthentication.OAuth oauth
                        ? AssignmentBinding(graph, portal, backend, oauth)
                        : Digest(new
                        {
                            portal.Origin,
                            portal.Hosts,
                            portal.ApiAudiences,
                            portal.Policy,
                            Proxy = portal.OAuth?.ClientId,
                            backend.Endpoint,
                            backend.AllowPrivate,
                            Auth = (object)backend.Auth
                        }),
                    backend.Options.AllowAll,
                    Names = backend.PolicyNames()
                });
                assignments.Add((portal.Id, backend.Id, backend.Connection), RetainOrCreate(id));
            }

            // A surviving assignment keeps its approvals. The ordered portal list
            // has a separate lifetime, even if it is empty or returns to a prior order.
            var ordered = portal.Backends.Select(b => Assignment(portal.Id, b.Id, b.Connection));
            // Include the complete interactive trust boundary even on an empty portal.
            // Sorting registered clients makes the revision stable across replica processes.
            var proxy = portal.OAuth;
            var portalKey = "portal:" + Digest(new
            {
                portal.Id,
                ordered,
                portal.EntraReturn,
                portal.Origin,
                portal.Hosts,
                portal.ApiAudiences,
                portal.Policy,
                ClientId = proxy?.ClientId,
                Audience = proxy?.Audience,
                Scopes = proxy?.Scopes,
                ApplicationIdUri = proxy?.ApplicationIdUri,
                Clients = proxy?.Clients.Values.OrderBy(client => client.Id, StringComparer.Ordinal)
            });
            portals.Add(portal.Id, RetainOrCreate(portalKey).ToString("N"));
        }
        // Retire changed or removed backend trust before a later rollback can restore it.
        // A mapping-only change retires consent but leaves the configured client reusable.
        var slots = graph.RegistrationKeys.ToArray();
        await db.Set<GrantDatabase.Registration>().Where(r => !slots.Contains(r.Id)).ExecuteDeleteAsync(ct);
        db.Mappings.RemoveRange(previous.Values);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}
