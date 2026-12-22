using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MCPGateway.Grants;

internal sealed partial class PostgresGrant
{
    internal static GrantRecord ReadForPublication(IDataProtector protector, GrantDatabase.Grant row)
    {
        var record = Decode<GrantRecord>(protector, "grant", row.Payload);
        if (record.StoredUntil != row.ExpiresAt)
            throw new InvalidOperationException("Inconsistent grant deadline.");
        return record;
    }

    // Two old mappings could select work and WORK under different explicit
    // prefixes. Inspect the owner's other choices even across page boundaries.
    // Apply retires each conflicting group atomically so resuming after a crash
    // cannot make the last row processed look like an unambiguous selection.
    private static async Task<HashSet<(GrantDatabase.Grant Row, Guid Revision)>> ConflictsAsync(
        GrantDatabase db, IDataProtectionProvider ring, MappingRevisions target, GrantDatabase.Grant[] page,
        DateTimeOffset now, bool preview, CancellationToken ct)
    {
        var directories = page.Select(r => r.Directory).OfType<string>()
            .Where(d => !d.StartsWith("legacy:", StringComparison.Ordinal)).Distinct().ToArray();
        if (directories.Length == 0)
            return [];
        const string peers = """
            SELECT * FROM backend_auth.named_grants
            WHERE "Directory" = ANY({0}) AND "ExpiresAt" > {1}
            ORDER BY "Owner"
            """;
        var rows = await db.Grants.FromSqlRaw(preview ? peers : peers + " FOR UPDATE NOWAIT", directories, now).ToArrayAsync(ct);
        var selections = new List<(string Key, GrantDatabase.Grant Row, Guid Revision, bool Changed)>();
        foreach (var row in rows)
        {
            var record = ReadForPublication(PostgresGrantStore.Protector(ring, row.Owner, row.Binding), row);
            if (record.Connection is not { } name || record.Preferences == null)
                continue;
            foreach (var id in record.Preferences.Keys)
                if (target.LegacyPrefix(id, row.Binding, name) is { } prefix)
                    selections.Add((row.Directory + ":" + prefix, row, id, target.PrefixChanged(id, name)));
        }

        var retired = new HashSet<(GrantDatabase.Grant, Guid)>();
        foreach (var group in selections.GroupBy(s => s.Key, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            var unique = group.Count(s => !s.Changed) == 1;
            foreach (var selection in group)
                if (!unique || selection.Changed)
                    retired.Add((selection.Row, selection.Revision));
        }
        return retired;
    }

    // Offline only. Permissions and leases share the protected grant, so keyset
    // through live rows in primary-key order, never buffering a credential export.
    internal static async Task<(long Grants, long Permissions, long Preferences)> RetireAsync(GrantDatabase db,
        IDataProtectionProvider ring, MappingRevisions target, DateTimeOffset now, bool preview, CancellationToken ct)
    {
        long removed = 0, permissions = 0, selections = 0;
        var after = "";
        while (true)
        {
            await using var tx = preview ? null : await db.Database.BeginTransactionAsync(ct);
            const string page = """
                SELECT * FROM backend_auth.named_grants
                WHERE "Owner" > {0} AND "ExpiresAt" > {1}
                ORDER BY "Owner" LIMIT {2}
                """;
            var rows = await db.Grants.FromSqlRaw(preview ? page : page + " FOR UPDATE NOWAIT",
                after, now, GrantCleanup.BatchSize).ToArrayAsync(ct);
            var conflicts = target.CheckLegacyCollisions
                ? await ConflictsAsync(db, ring, target, rows, now, preview, ct)
                : [];
            // Preview counts only this page. Apply also withdraws conflicting
            // peers now. A later page will find those preferences already gone.
            foreach (var row in preview || conflicts.Count == 0 ? rows : rows.Union(conflicts.Select(c => c.Row)))
            {
                ct.ThrowIfCancellationRequested();
                var protector = PostgresGrantStore.Protector(ring, row.Owner, row.Binding);
                var record = ReadForPublication(protector, row);
                var purpose = PermissionPurpose(record);
                var clients = Decode<Dictionary<string, Permission>>(protector, purpose, row.Permissions);
                var slot = record.Connection == null || row.Revision == null
                    ? target.Resolve(row.Binding, row.Revision, clients.Values.Select(p => p.Revision))
                    : MappingRevisions.Slot(row.Binding, record.Connection);
                var name = record.Connection ?? (slot == null ? null : target.FixedName(slot));
                if (name != null ? !target.Reachable(row.Binding, name, record.Tenant) : slot != null && !target.Retains(slot))
                {
                    removed++;
                    permissions += clients.Count;
                    selections += record.Preferences?.Count ?? 0;
                    db.Grants.Remove(row);
                    continue;
                }

                row.Revision = slot;
                // Legacy records contain only administrator-configured names. Keep a
                // discovery hint through removal of the final fixed assignment.
                if (name != null && record.Connection == null)
                {
                    record = record with { Connection = name };
                    row.Directory = "legacy:" + name;
                    row.Payload = Encode(protector, "grant", record);
                }
                var retired = new HashSet<Guid>();
                if (record.Preferences is { } preferences && name != null)
                {
                    foreach (var id in preferences.Keys.Where(id =>
                        !target.Eligible(id, row.Binding, name) || conflicts.Contains((row, id))).ToArray())
                    {
                        retired.Add(id);
                        preferences.Remove(id);
                    }
                    selections += retired.Count;
                    if (retired.Count > 0)
                        row.Payload = Encode(protector, "grant", record);
                }
                var stale = clients.Where(p => !target.Approved(p.Value.Revision, p.Value.Client) ||
                    target.PrefixChanged(p.Value.Revision, name) || retired.Contains(p.Value.Revision)).ToArray();
                if (stale.Length == 0)
                    continue;
                permissions += stale.Length;
                if (!preview)
                {
                    foreach (var client in stale)
                        clients.Remove(client.Key);
                    SaveWithdrawal(protector, row, record, clients);
                }
            }

            if (tx != null)
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            db.ChangeTracker.Clear();
            if (rows.Length < GrantCleanup.BatchSize)
                return (removed, permissions, selections);
            after = rows[^1].Owner;
        }
    }
}
