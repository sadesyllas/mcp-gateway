using MCPKoskino.Configuration;
using MCPKoskino.Core;
using Microsoft.EntityFrameworkCore;
using static MCPKoskino.Grants.PostgresGrantStore;

namespace MCPKoskino.Grants;

// Run once before serving traffic, with the entire graph and the old fleet drained.
// Deleting absent digests makes a later rollback or re-add get a new random revision.
// No grant rows, user identifiers or credentials are needed during this transition.
internal sealed class MappingRevisions(PortalConfiguration graph) : IMappingRevisions
{
    private readonly Dictionary<(string Portal, string Backend), Guid> assignments = [];
    private readonly Dictionary<string, string> portals = [];

    public Guid Assignment(string portal, string backend) => assignments[(portal, backend)];
    public string Portal(string portal) => portals[portal];

    internal async Task InitializeAsync(GrantDatabase db, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE backend_auth.mappings IN SHARE ROW EXCLUSIVE MODE", ct);
        var previous = await db.Mappings.ToDictionaryAsync(m => m.Id, ct);
        foreach (var portal in graph.Portals.Values.DistinctBy(p => p.Id))
        {
            foreach (var backend in portal.Backends)
            {
                var id = Digest(new
                {
                    Portal = portal.Id,
                    backend.Id,
                    backend.Code,
                    Trust = portal.OAuth != null && backend.Auth is BackendAuthentication.OAuth oauth
                        ? TrustBinding(graph, portal, backend, oauth)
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
                if (!previous.Remove(id, out var current))
                {
                    current = new() { Id = id, Revision = Guid.NewGuid() };
                    db.Mappings.Add(current);
                }
                assignments.Add((portal.Id, backend.Id), current.Revision);
            }
            portals.Add(portal.Id, Digest(portal.Backends.Select(b => Assignment(portal.Id, b.Id))));
        }
        db.Mappings.RemoveRange(previous.Values);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}
