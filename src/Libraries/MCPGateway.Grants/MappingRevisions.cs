using MCPGateway.Configuration;
using MCPGateway.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using static MCPGateway.Grants.PostgresGrantStore;

namespace MCPGateway.Grants;

// Plan against a stable snapshot. Only the offline publisher can change an accepted set.
// Each opaque key persists continuously until removed. Re-adding allocates a fresh revision.
internal sealed class MappingRevisions(PortalConfiguration graph) : IMappingRevisions
{
    private readonly Dictionary<(string Portal, string Backend, string Connection), Guid> assignments = [];
    private readonly Dictionary<string, string> portals = [];
    private readonly Dictionary<(string Portal, string Client), string> sessions = [];
    private readonly HashSet<(string Portal, string Client)> legacySessions = [];
    private readonly Dictionary<string, Guid> next = [];
    private readonly HashSet<(Guid Revision, string Client)> approvals = [];
    private readonly HashSet<Guid> direct = [];
    private readonly Dictionary<Guid, string> unchangedNames = [];

    private readonly Dictionary<Guid, string> oldSlots = [];

    private readonly Dictionary<string, string> fixedNames = [];
    private readonly HashSet<(string Slot, Guid Tenant)> fixedTenants = [];
    private readonly Dictionary<Guid, (string Binding, PortalDefinition Portal, BackendDefinition Mapping)> choices = [];

    internal bool PrefixChanged(Guid revision, string? name) =>
        unchangedNames.TryGetValue(revision, out var unchanged) && name != unchanged;

    internal bool CheckLegacyCollisions => unchangedNames.Count > 1;

    internal string? LegacyPrefix(Guid revision, string binding, string name) =>
        unchangedNames.ContainsKey(revision) && Eligible(revision, binding, name)
            ? choices[revision].Portal.Id + ":" + choices[revision].Mapping.PrefixFor(name)
            : null;

    internal bool Eligible(Guid revision, string binding, string name) =>
        choices.TryGetValue(revision, out var item) && item.Binding == binding && Eligible(item.Portal, item.Mapping, name);

    internal static bool Eligible(PortalDefinition portal, BackendDefinition mapping, string name) =>
        portal.Eligible(mapping, name);

    private static IEnumerable<Guid> DelegatedTenants(PortalDefinition portal) =>
        portal.Policy.AnyOf.Where(rule => !rule.IsApplication).SelectMany(rule => rule.Tenants);

    internal bool Reachable(string binding, string name, Guid? tenant)
    {
        // A shared slot can outlive the last portal serving this owner.
        // Legacy grants without a recorded tenant keep the conservative slot check.
        var slot = Slot(binding, name);
        if (tenant == null ? Retains(slot) : fixedTenants.Contains((slot, tenant.Value)))
            return true;
        return choices.Any(pair => Eligible(pair.Key, binding, name) &&
            (tenant == null || DelegatedTenants(pair.Value.Portal).Contains(tenant.Value)));
    }

    internal static string[] Reserved(PortalConfiguration graph, string backendId) =>
        graph.Portals.Values.SelectMany(p => p.Backends).Where(b => b.Id == backendId && b.Choice == null)
            .Select(b => b.Connection).Distinct().Order(StringComparer.Ordinal).ToArray();

    internal string? FixedName(string slot) => fixedNames.GetValueOrDefault("slot:" + slot);

    public Guid Assignment(string portal, string backend, string connection) => assignments[(portal, backend, connection)];
    public string Portal(string portal) => portals[portal];
    public string Session(string portal, string client) => sessions[(portal, client)];
    public bool Owns(string portal, string client, string subject) =>
        sessions.TryGetValue((portal, client), out var revision) &&
        (subject.StartsWith(revision + ".", StringComparison.Ordinal) ||
            subject.Length == 32 && legacySessions.Contains((portal, client)));

    internal string[] Sessions => sessions.Values.ToArray();
    internal string[] Wizards => portals.Values.ToArray();
    internal string[] Assignments => assignments.SelectMany(a =>
        sessions.Where(s => s.Key.Portal == a.Key.Portal).Select(s => IContinuationStore.Owner(a.Value, s.Value))
            .Append(IContinuationStore.Owner(a.Value))).ToArray();
    internal bool Approved(Guid revision, string client) =>
        CallerContext.IsDirectKey(client) ? direct.Contains(revision) : approvals.Contains((revision, client));

    internal static string Slot(string binding, string connection) => binding + ":" + Digest(connection);

    // Pre-upgrade grants may have no name tag and no remaining approvals. Their owner
    // hash cannot be reversed. Never narrow that candidate set by guessing a name.
    internal string? Resolve(string binding, string? tagged, IEnumerable<Guid> permissions)
    {
        var known = permissions.Where(oldSlots.ContainsKey).Select(id => oldSlots[id]).Distinct().ToArray();
        if (tagged != null || known.Length != 0)
        {
            var slot = tagged ?? known.Single();
            if (!slot.StartsWith(binding + ":", StringComparison.Ordinal) || !oldSlots.ContainsValue(slot) ||
                known.Any(value => value != slot))
                throw new InvalidOperationException("Inconsistent grant ownership.");
            return slot;
        }
        var candidates = oldSlots.Values.Where(s => s.StartsWith(binding + ":", StringComparison.Ordinal)).Distinct().ToArray();
        if (candidates.Length > 0 && candidates.All(Retains) && next.Keys.Count(k => k.StartsWith("slot:" + binding + ":", StringComparison.Ordinal)) == candidates.Length)
            return null;
        throw new InvalidOperationException("Unresolved legacy grant ownership.");
    }

    internal bool Retains(string slot) => next.ContainsKey("slot:" + slot);

    internal static string Seal(IEnumerable<KeyValuePair<string, Guid>> entries) =>
        Digest(entries.OrderBy(p => p.Key, StringComparer.Ordinal));

    public Guid Generation { get; private set; }
    private string? accepted;
    internal string Accepted => accepted ??= Seal(next);

    internal async Task InitializeAsync(GrantDatabase db, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '2s'; LOCK TABLE backend_auth.named_mappings IN SHARE ROW EXCLUSIVE MODE", ct);
        var current = await Deployment.ReadAsync(db, ct);
        Generation = current.Generation;
        if (current.Pending != null)
            throw new InvalidOperationException("Incomplete database publication.");
        await PlanAsync(db, current, ct);
        if (current.Accepted == null)
            await PublishAsync(db, ct);
        else if (current.Accepted != Accepted)
            throw new InvalidOperationException("Publish the complete deployment offline.");
        // Old grants have irreversible owner hashes and no protected name for discovery.
        foreach (var (id, name) in fixedNames)
            await db.Mappings.Where(m => m.Id == id && m.FixedName == null)
                .ExecuteUpdateAsync(set => set.SetProperty(m => m.FixedName, name), ct);
        await tx.CommitAsync(ct);
    }

    internal static string AssignmentKey(PortalConfiguration graph, PortalDefinition portal, BackendDefinition backend, bool legacy)
    {
        var proxy = portal.OAuth;
        var key = Digest(new
        {
            Portal = portal.Id,
            backend.Id,
            Code = backend.Prefix,
            backend.Connection,
            Trust = proxy != null && backend.Auth is BackendAuthentication.OAuth oauth
                ? AssignmentBinding(graph, portal, backend, oauth, legacy)
                : Digest(new
                {
                    portal.Origin,
                    portal.Hosts,
                    portal.ApiAudiences,
                    portal.Policy,
                    Proxy = proxy?.ClientId,
                    backend.Endpoint,
                    backend.AllowPrivate,
                    Auth = (object)backend.Auth
                }),
            backend.Options.AllowAll,
            Names = backend.PolicyNames()
        });
        // A new recipient of tool data changes consent and continuation ownership,
        // but never sees provider credentials. Keep pre-hook revisions byte-for-byte.
        return backend.Hooks == null ? key : Digest(new { key, backend.Hooks });
    }

    // A previous selectable assignment advertised one prefix for all owners.
    // The sealed key includes that prefix, but the database has no plaintext
    // copy. During offline publication only, try the derived prefixes of live
    // protected choices. Keep one match per assignment, never a list of owners.
    private async Task<Dictionary<string, (Guid Revision, string Name)>> PreviousChoicesAsync(GrantDatabase db,
        Dictionary<string, Guid> previous, IDataProtectionProvider ring, DateTimeOffset now, CancellationToken ct)
    {
        var matches = new Dictionary<string, (Guid Revision, string Name)>();
        if (previous.Keys.Any(id => id.StartsWith("selectable:", StringComparison.Ordinal)) ||
            !previous.Keys.Any(id => id.StartsWith("mapping:", StringComparison.Ordinal)))
            return matches;

        var candidates = new List<(string Binding, PortalDefinition Portal, BackendDefinition Mapping, string Key)>();
        foreach (var portal in graph.Portals.Values.DistinctBy(p => p.Id))
            foreach (var mapping in portal.Backends.Where(b => b.Choice != null))
            {
                var key = AssignmentKey(graph, portal, mapping, false);
                if (previous.TryGetValue("mapping:" + key, out var revision))
                    matches.Add(key, (revision, "default"));
                else
                    candidates.Add((TrustBinding(graph, portal, mapping, (BackendAuthentication.OAuth)mapping.Auth), portal, mapping, key));
            }
        if (candidates.Count == 0)
            return matches;

        var byBinding = candidates.ToLookup(c => c.Binding);
        var bindings = byBinding.Select(g => g.Key).ToArray();
        var rows = db.Grants.AsNoTracking().Where(g => g.ExpiresAt > now && bindings.Contains(g.Binding));
        await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(ct))
        {
            var record = PostgresGrant.ReadForPublication(Protector(ring, row.Owner, row.Binding), row);
            if (record.Connection is not { } name || record.Preferences is not { Count: > 0 } preferences)
                continue;
            foreach (var candidate in byBinding[row.Binding])
            {
                if (matches.ContainsKey(candidate.Key) || !Eligible(candidate.Portal, candidate.Mapping, name))
                    continue;
                var prior = candidate.Mapping with { Code = candidate.Mapping.PrefixFor(name) };
                var key = AssignmentKey(graph, candidate.Portal, prior, false);
                if (previous.TryGetValue("mapping:" + key, out var revision) && preferences.ContainsKey(revision))
                    matches.Add(candidate.Key, (revision, name));
            }
        }
        return matches;
    }

    internal async Task PlanAsync(GrantDatabase db, Deployment current, CancellationToken ct,
        (IDataProtectionProvider Ring, DateTimeOffset Now)? publication = null)
    {
        foreach (var row in await db.Mappings.AsNoTracking().Where(m => m.FixedName != null).ToArrayAsync(ct))
        {
            if (!row.Id.EndsWith(":" + Digest(row.FixedName), StringComparison.Ordinal))
                throw new InvalidOperationException("Inconsistent configured name.");
            fixedNames.Add(row.Id, row.FixedName!);
        }
        var previous = await db.Mappings.AsNoTracking().ToDictionaryAsync(m => m.Id, m => m.Revision, ct);
        if (current.Accepted != null && current.Accepted != Seal(previous))
            throw new InvalidOperationException("Incomplete database bindings.");
        var previousChoices = publication is { } offline
            ? await PreviousChoicesAsync(db, previous, offline.Ring, offline.Now, ct)
            : [];
        var upgrade = current.Accepted == null && previous.Count > 0;
        // The preceding named-connection migration deliberately emptied all
        // mappings. Its independent OpenIddict sessions still use legacy subjects.
        var legacy = upgrade || current.Accepted == null && await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('public."OpenIddictTokens"') IS NOT NULL AS "Value"
            """).SingleAsync(ct) && await db.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS (SELECT FROM "OpenIddictTokens" WHERE length("Subject") = 32) AS "Value"
            """).SingleAsync(ct);
        var legacyKeys = new HashSet<string>();
        foreach (var (id, revision) in previous)
            if (id.StartsWith("grant:", StringComparison.Ordinal))
                oldSlots.Add(revision, id[6..id.LastIndexOf(':')]);

        Guid Retain(string id, string? old = null)
        {
            if (next.TryGetValue(id, out var duplicate))
                return duplicate;
            var key = upgrade && old != null ? old : id;
            if (upgrade && old != null)
                legacyKeys.Add(old);
            var value = previous.TryGetValue(key, out var revision) ? revision : Guid.NewGuid();
            next.Add(id, value);
            return value;
        }

        // Preserve the explicit [] baseline for deployments without provider
        // grants. Provider assignment keys already bind the exact ingress list.
        if (graph.TrustAllProxies || graph.TrustedProxies.Count > 0 &&
            !graph.Portals.Values.Any(p => p.OAuth != null && p.Backends.Any(b => b.Auth is BackendAuthentication.OAuth)))
            Retain("ingress:" + Digest(graph.ProxyBinding));
        foreach (var key in graph.RegistrationKeys)
            Retain("registration:" + key);
        foreach (var portal in graph.Portals.Values.DistinctBy(p => p.Id))
        {
            var proxy = portal.OAuth;
            var retainedClients = new List<string>();
            if (proxy != null)
                foreach (var client in proxy.Clients.Values)
                {
                    var id = Digest(new { portal.Id, portal.Origin, proxy.ClientId, proxy.Audience, client });
                    if (previous.ContainsKey("client:" + id))
                        retainedClients.Add(CallerContext.ProxyKey(client.Id));
                    sessions.Add((portal.Id, client.Id), Retain("client:" + id).ToString("N"));
                    if (legacy || previous.ContainsKey("legacy:" + id))
                    {
                        Retain("legacy:" + id);
                        legacySessions.Add((portal.Id, client.Id));
                    }
                }

            foreach (var backend in portal.Backends)
            {
                var prefix = "mapping:";
                if (backend.Choice == null && proxy != null && backend.Auth is BackendAuthentication.OAuth auth)
                {
                    var slot = Slot(TrustBinding(graph, portal, backend, auth), backend.Connection);
                    fixedNames["slot:" + slot] = backend.Connection;
                    foreach (var tenant in DelegatedTenants(portal))
                        fixedTenants.Add((slot, tenant));
                    Retain("slot:" + slot);
                    prefix = "grant:" + slot + ":";
                }
                var key = AssignmentKey(graph, portal, backend, false);
                Guid revision;
                // Old choices advertised the same code for every selected name.
                // Keep the assignment (and thus the preference) but require a
                // publication to retire clients whose actual prefix changed.
                if (backend.Choice != null && previousChoices.TryGetValue(key, out var prior))
                {
                    revision = prior.Revision;
                    unchangedNames.Add(revision, prior.Name);
                    next.Add("selectable:" + key, revision);
                }
                else
                    revision = Retain((backend.Choice == null ? prefix : "selectable:") + key,
                        upgrade ? AssignmentKey(graph, portal, backend, true) : null);
                assignments.Add((portal.Id, backend.Id, backend.Connection), revision);
                if (backend.Choice != null)
                    choices.Add(revision, (TrustBinding(graph, portal, backend, (BackendAuthentication.OAuth)backend.Auth), portal, backend));
                direct.Add(revision);
                foreach (var client in retainedClients)
                    approvals.Add((revision, client));
            }

            // Changing the ordered wizard retires pending work without retiring
            // approvals on an unchanged assignment or a sibling client's session.
            var ordered = portal.Backends.Select(b => Assignment(portal.Id, b.Id, b.Connection));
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
            var policies = portal.Backends.Where(b => b.Choice != null).Select(b => new
            {
                b.Choice,
                b.MaxUserConnections,
                Reserved = Reserved(graph, b.Id)
            }).ToArray();
            if (policies.Length > 0)
                portalKey = "selection-wizard:" + Digest(new { portalKey, policies });
            portals.Add(portal.Id, Retain(portalKey, portalKey).ToString("N"));
        }
        if (current.Accepted == null)
        {
            var keys = graph.RegistrationKeys.ToArray();
            if (upgrade && !legacyKeys.SetEquals(previous.Keys) ||
                !upgrade && await db.Grants.AnyAsync(ct) ||
                await db.Set<GrantDatabase.Registration>().AnyAsync(r => !keys.Contains(r.Id), ct))
                throw new InvalidOperationException("Upgrade the original complete graph first.");
        }
    }

    internal async Task PublishAsync(GrantDatabase db, CancellationToken ct)
    {
        await db.Mappings.ExecuteDeleteAsync(ct);
        db.Mappings.AddRange(next.Select(pair => new GrantDatabase.Mapping { Id = pair.Key, Revision = pair.Value, FixedName = fixedNames.GetValueOrDefault(pair.Key) }));
        await db.SaveChangesAsync(ct);
        Generation = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE backend_auth.deployment SET accepted = {Accepted}, pending = NULL, generation = {Generation}
            """, ct);
    }
}
