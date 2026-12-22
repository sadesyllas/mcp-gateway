using System.Security.Cryptography;
using MCPGateway.Configuration;
using MCPGateway.Core;
using Microsoft.EntityFrameworkCore;
using static MCPGateway.Grants.PostgresGrantStore;

namespace MCPGateway.Grants;

internal sealed partial class PostgresGrant
{
    internal sealed record Context(PortalDefinition Portal, ConnectionChoices.Preference? Expected,
        string[] Fixed, HashSet<Guid> Local);

    private string DirectoryId => Digest(new { caller.Identity, backend.Id });
    private string AssignmentId => MappingId(revision);
    private string MappingId(Guid revision) => Digest(new { caller.Identity, revision });
    private Login ReadLogin(GrantDatabase.Login row) =>
        Decode<Login>(Protector(protection, row.Owner, binding), row.Id, row.Payload);
    private string KeyFor(string name) => Owner(caller.Identity, backend.Id, name);
    private string? PreviousKey => context.Expected?.Name is { } name && name != backend.Connection ? KeyFor(name) : null;

    internal async Task<ConnectionChoices> ChoicesAsync(CancellationToken ct) =>
        await Run(slot => CatalogAsync(slot, ct), ct, loginsOnly: true) ?? throw new GrantStoreException();

    // The directory index is only a lookup hint. Verify ownership against the
    // protected name, original opaque key and provider binding before displaying.
    private async Task<ConnectionChoices> CatalogAsync(Slot slot, CancellationToken ct)
    {
        var db = slot.Db;
        var directory = DirectoryId;
        var legacy = await db.Grants.Where(g => g.Binding == binding && g.Directory != null &&
            g.Directory.StartsWith("legacy:") && g.ExpiresAt > slot.Now)
            .Select(g => g.Directory!).Distinct().ToArrayAsync(ct);
        var known = context.Fixed.Concat(legacy.Select(s => s[7..])).Distinct().ToDictionary(KeyFor);
        var keys = known.Keys.ToArray();
        var rows = await db.Grants.AsNoTracking().Where(g => (g.Directory == directory || keys.Contains(g.Owner)) &&
            g.Binding == binding && g.ExpiresAt > slot.Now).ToArrayAsync(ct);
        var assignment = AssignmentId;
        var local = context.Local.Select(MappingId).ToHashSet();
        var attempts = await db.Logins.AsNoTracking().Where(l => l.Directory == directory &&
            l.ExpiresAt > slot.Now).OrderBy(l => l.Id).ToArrayAsync(ct);
        var used = attempts.Where(l => l.Reservation != null).Select(l => l.Owner).ToHashSet();
        var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var login in attempts)
            if (login.Assignment is { } id && id != assignment && local.Contains(id) && ReadLogin(login).Connection is { } reserved)
                occupied.Add(backend.PrefixFor(reserved));
        var available = new List<string>();
        var current = new ConnectionChoices.Preference(backend.Choice!.Key, null, null);
        foreach (var row in rows)
        {
            var record = Decode<GrantRecord>(Protector(protection, row.Owner, binding), "grant", row.Payload);
            var name = record.Connection ?? known[row.Owner];
            if (KeyFor(name) != row.Owner || record.StoredUntil != row.ExpiresAt)
                throw new CryptographicException();
            if (record.Created && !context.Fixed.Contains(name))
                used.Add(row.Owner);
            if (record.Preferences?.Keys.Any(id => id != revision && context.Local.Contains(id)) == true)
                occupied.Add(backend.PrefixFor(name));
            if (!MappingRevisions.Eligible(context.Portal, backend, name))
                continue;
            if (record.Preferences?.TryGetValue(revision, out var stamp) == true)
                current = current with { Name = name, Stamp = stamp };
            available.Add(name);
        }
        available.RemoveAll(name => occupied.Contains(backend.PrefixFor(name)));
        if (current.Name != null && !available.Contains(current.Name))
            throw new GrantStoreException();
        var pending = attempts.Where(l => l.Assignment == assignment).ToArray();
        var signIns = pending.Select(ReadLogin).ToArray();
        current = current with
        {
            Pending = signIns.Select(login => login.Client).Distinct().ToArray(),
            Attempts = pending.Select(row => row.Id).ToArray()
        };
        return new(current, available.Order(StringComparer.Ordinal).ToArray(), context.Fixed, used.Count,
            signIns.Select(l => l.Connection).OfType<string>().Distinct().ToArray(), occupied);
    }

    // Only the short mutation path serializes quota and uniqueness checks.
    // Recheck the old grant under its row lock, including the displayed
    // approval IDs. The target row is already locked by Run.
    private async Task<bool> SelectAsync(Slot slot, bool begin, CancellationToken ct, string? receipt = null)
    {
        if (context.Expected is not { } expected)
            return true;
        var name = backend.Connection;
        // Serialize both creation and reuse. Distinct case variants lock different
        // grant rows but compete for the same prefix within this owner's directory.
        await slot.Db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({DirectoryId}, 2))", ct);
        var catalog = await CatalogAsync(slot, ct);
        if (catalog.Current.Name != expected.Name || catalog.Current.Stamp != expected.Stamp ||
            catalog.OccupiedPrefixes.Contains(backend.PrefixFor(name)) ||
            !MappingRevisions.Eligible(context.Portal, backend, name))
            return false;
        if (expected.Creating)
        {
            if (!backend.Choice!.AllowCreate || context.Fixed.Contains(name) || slot.Current != null ||
                catalog.Available.Contains(name) || backend.MaxUserConnections is not { } cap ||
                catalog.Used > cap || begin && (catalog.Used == cap ||
                    await slot.Db.Logins.AnyAsync(l => l.Owner == key && l.ExpiresAt > slot.Now, ct)))
                return false;
        }
        else if (slot.Current == null || !catalog.Available.Contains(name))
            return false;
        if (expected.Name == name)
            return true;

        if (!(catalog.Current.Attempts ?? []).Where(id => id != receipt).SequenceEqual(expected.Attempts ?? []))
            return false;
        if (PreviousKey is { } old)
        {
            // Opposing switches on different portals must not wait on one another.
            var row = await slot.Db.Grants.FromSql($"""
                SELECT * FROM backend_auth.named_grants WHERE "Owner" = {old} FOR UPDATE NOWAIT
                """).SingleOrDefaultAsync(ct);
            if (row == null || row.Binding != binding || row.ExpiresAt <= slot.Now)
                return false;
            var prior = Protector(protection, old, binding);
            var record = Decode<GrantRecord>(prior, "grant", row.Payload);
            if (record.Version != expected.Version || record.StoredUntil != row.ExpiresAt ||
                record.Preferences?.GetValueOrDefault(revision) != expected.Stamp ||
                expected.Impact is not { } approved)
                return false;
            var clients = Decode<Dictionary<string, Permission>>(prior, PermissionPurpose(record), row.Permissions);
            var local = clients.Where(p => p.Value.Revision == revision).ToArray();
            if (approved.Approvals.Count != local.Length ||
                local.Any(p => approved.Approvals.GetValueOrDefault(p.Value.Client) != p.Value.Approval))
                return false;
            slot.Until = GrantRecord.Min(slot.Until, row.ExpiresAt);
            displayedAccess?.RequireBefore(slot.Until);
            if (!begin)
            {
                foreach (var client in local)
                    clients.Remove(client.Key);
                record.Preferences!.Remove(revision);
                row.Payload = Encode(prior, "grant", record);
                SaveWithdrawal(prior, row, record, clients);
            }
        }
        if (!begin)
        {
            await CancelAssignmentAsync(slot, ct);
            if (slot.Current is { } existing)
            {
                var updated = WithPreference(existing);
                slot.Row!.Payload = Protect("grant", updated);
            }
        }
        return true;
    }

    private GrantRecord WithPreference(GrantRecord record)
    {
        if (context.Expected == null)
            return record;
        var preferences = record.Preferences ?? [];
        preferences.TryAdd(revision, Guid.NewGuid());
        return record with { Preferences = preferences };
    }

    private Task<int> CancelAssignmentAsync(Slot slot, CancellationToken ct)
    {
        var assignment = AssignmentId;
        return slot.Db.Database.ExecuteSqlAsync($"""
            DELETE FROM backend_auth.logins WHERE "Id" IN (
                SELECT "Id" FROM backend_auth.logins WHERE "Assignment" = {assignment} FOR UPDATE NOWAIT)
            """, ct);
    }
}
