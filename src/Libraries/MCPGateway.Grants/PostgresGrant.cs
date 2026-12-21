using System.Collections.Immutable;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using MCPGateway.Configuration;
using MCPGateway.Core;
using MCPGateway.Observability;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using static MCPGateway.Grants.GrantRecord;
using static MCPGateway.Grants.PostgresGrantStore;

namespace MCPGateway.Grants;

internal sealed partial class PostgresGrant(DbContextOptions<GrantDatabase> options, TimeProvider time,
    BackendDefinition backend, string key, string binding, IDataProtector protector, IDataProtectionProvider protection, CallerContext caller,
    DbTransaction? transaction, string registrationKey, Guid deployment, Guid revision, string portalRevision,
    Func<IEnumerable<PostgresGrant.Mapping>> mappings, GrantStorage.Confirmation? displayedAccess, PostgresGrant.Context context) : IBackendGrant
{
    internal sealed record Mapping(string Authority, string Wizard, Guid Revision);
    private sealed record Permission(Guid Revision, string Client, Guid Approval);
    private readonly string client = Digest(new { caller.ClientKey, revision });
    private Permission Consent() => new(revision, caller.ClientKey, Guid.NewGuid());
    private sealed record Login(Guid? Expected, DateTimeOffset End, string? Verifier, Guid? Claim, Guid? Registration, string Client, string? Connection = null)
    {
        public override string ToString() => "[protected login]";
    }

    private byte[] Protect<T>(string field, T value) =>
        Encode(protector, field, value);

    private static byte[] Encode<T>(IDataProtector protector, string field, T value) =>
        protector.CreateProtector(field).Protect(JsonSerializer.SerializeToUtf8Bytes(value));

    private T Unprotect<T>(string field, byte[] value) =>
        Decode<T>(protector, field, value);

    private static T Decode<T>(IDataProtector protector, string field, byte[] value) =>
        JsonSerializer.Deserialize<T>(protector.CreateProtector(field).Unprotect(value))
            ?? throw new CryptographicException();

    // Withdrawal must retire both unused verifiers and claims already at the provider.
    // Scope the opaque prefix to this owner so it cannot link clients across connections.
    // Only logins from the current ordered wizard can still complete.
    private string PortalPrefix(string wizard) => Digest(new { key, wizard }) + ".";
    private string WizardPrefix(Slot slot, string wizard) =>
        PortalPrefix(wizard) + Digest(new { key, Registration = slot.Registration?.Generation }) + ".";
    private string LoginPrefix(Slot slot) => WizardPrefix(slot, portalRevision) + Digest(new { key, client }) + ".";
    private string Transaction(Slot slot, string browser, string state) =>
        LoginPrefix(slot) + Digest(new { key, binding, client, browser, state });

    public Task<string?> BeginAsync(string browser, string verifier, CancellationToken ct) =>
        BeginAsync(null, null, browser, verifier, ct);

    public Task<string?> BeginIfCurrentAsync(Guid? displayed, BackendRegistration registration, string browser, string verifier, CancellationToken ct) =>
        BeginAsync(registration, displayed, browser, verifier, ct);

    private Task<string?> BeginAsync(BackendRegistration? registration, Guid? displayed, string browser, string verifier, CancellationToken ct) =>
        Run(async slot =>
    {
        if (registration != null && (registration != slot.Registration || displayed != slot.Current?.Generation ||
            !await ConfirmedAsync(slot, Scope.Global, ct)))
            return null;
        if (!await SelectAsync(slot, true, ct))
            return null;
        ArgumentException.ThrowIfNullOrWhiteSpace(browser);
        ArgumentException.ThrowIfNullOrWhiteSpace(verifier);
        var end = Truncate(Min(slot.Now.AddMinutes(10), slot.Until));
        var state = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var id = Transaction(slot, browser, state);
        slot.Db.Logins.Add(new()
        {
            Owner = key,
            Id = id,
            Directory = DirectoryId,
            Assignment = AssignmentId,
            Reservation = context.Expected?.Creating == true ? key : null,
            Previous = PreviousKey,
            Revision = portalRevision,
            Payload = Protect(id, new Login(slot.Current?.Generation, end, verifier, null, registration?.Generation, caller.ClientKey, backend.Connection)),
            ExpiresAt = end
        });
        return await slot.SaveAsync(end) ? state : null;
    }, ct, selecting: true);

    private async Task<(GrantDatabase.Login Row, Login Login)?> FindAsync(Slot slot, string id, CancellationToken ct)
    {
        var row = await slot.Db.Logins.FromSql($"""
            SELECT * FROM backend_auth.logins WHERE "Id" = {id} AND "Owner" = {key} FOR UPDATE
            """).SingleOrDefaultAsync(ct);
        if (row == null || row.ExpiresAt <= slot.Now)
            return null;
        return ActiveLogin(slot, row) is { } login && login.Client == caller.ClientKey ? (row, login) : null;
    }

    private Login? ActiveLogin(Slot slot, GrantDatabase.Login row)
    {
        var login = Unprotect<Login>(row.Id, row.Payload);
        return login.End == row.ExpiresAt && login.Expected == slot.Current?.Generation &&
            (login.Registration == null || login.Registration == slot.Registration?.Generation) &&
            !string.IsNullOrEmpty(login.Client) ? login : null;
    }

    public Task<IGrantTransaction?> TakeAsync(string browser, string state, CancellationToken ct) =>
        Run<IGrantTransaction?>(async slot =>
        {
            var id = Transaction(slot, browser, state);
            if (await FindAsync(slot, id, ct) is not { } found || found.Login.Verifier is not { } verifier)
                return null;
            // Keep a single-use receipt through the provider exchange, never a reusable verifier.
            var claim = Guid.NewGuid();
            found.Row.Payload = Protect(id, found.Login with { Verifier = null, Claim = claim });
            return await slot.SaveAsync(found.Login.End) ? new TransactionClaim(this, id, verifier, claim, found.Row.Payload) : null;
        }, ct);

    private PostgresGrant Enlisted(DbTransaction tx, GrantStorage.Confirmation displayed) =>
        new(options, time, backend, key, binding, protector, protection, caller, tx, registrationKey, deployment, revision, portalRevision, mappings, displayed, context);

    internal sealed class TransactionClaim(PostgresGrant owner, string id, string verifier, Guid claim, byte[] receipt) : IGrantTransaction
    {
        internal TransactionClaim Enlist(DbTransaction tx, GrantStorage.Confirmation displayed) =>
            new(owner.Enlisted(tx, displayed), id, verifier, claim, receipt);

        public string Verifier() => verifier;

        public Task AbandonAsync(CancellationToken ct) => owner.RetireAsync(id, receipt, ct);

        public Task<bool> CommitAsync(BackendTokens tokens, ImmutableArray<string> grantedScopes, string? account,
            CancellationToken ct) => owner.CommitAsync(id, claim, tokens, grantedScopes, account, ct);
    }

    private async Task RetireAsync(string id, byte[] receipt, CancellationToken ct)
    {
        // Only this exact protected claim can be discarded. Cleanup must still
        // work after the caller, login or prior credential has expired.
        try
        {
            await using var db = new GrantDatabase(options);
            await db.Logins.Where(l => l.Owner == key && l.Id == id && l.Payload == receipt).ExecuteDeleteAsync(ct);
        }
        catch (Exception ex) when (ex is DbException or TimeoutException or InvalidOperationException)
        {
            throw new GrantStoreException();
        }
    }

    private Task<bool> CommitAsync(string id, Guid claim, BackendTokens tokens, ImmutableArray<string> scopes,
        string? account, CancellationToken ct) => Run(async slot =>
    {
        if (await FindAsync(slot, id, ct) is not { } found || found.Login.Claim != claim ||
            found.Login.Registration != null && found.Login.Registration != tokens.Registration?.Generation ||
            tokens.Registration != null && tokens.Registration != slot.Registration ||
            !await ConfirmedAsync(slot, Scope.Global, ct, id) ||
            Write(slot.Now, backend.Options, tokens, scopes, account) is not { } record ||
            (found.Row.Reservation == key) != (context.Expected?.Creating == true) ||
            !await SelectAsync(slot, false, ct, id))
            return false;
        await CancelLoginsAsync(slot, ct);
        record = WithPreference(record with
        {
            Connection = backend.Connection,
            Tenant = caller.Identity.TenantId,
            Created = slot.Current?.Created ?? context.Expected?.Creating == true,
            Preferences = slot.Current?.Preferences
        });
        var row = new GrantDatabase.Grant
        {
            Owner = key,
            Directory = DirectoryId,
            Binding = binding,
            Revision = MappingRevisions.Slot(binding, backend.Connection),
            ExpiresAt = record.StoredUntil,
            Payload = Protect("grant", record),
            Permissions = Protect(PermissionPurpose(record), new Dictionary<string, Permission> { [client] = Consent() })
        };
        if (slot.Row == null)
            slot.Db.Grants.Add(row);
        else
            slot.Db.Entry(slot.Row).CurrentValues.SetValues(row);
        return await slot.SaveAsync(Min(found.Login.End, Min(record.StoredUntil, record.AccessExpiresAt)));
    }, ct, selecting: true);

    private static string PermissionPurpose(GrantRecord record) =>
        "permissions:" + Digest(new { record.Generation, record.Account, record.Scopes });

    public Task<GrantSnapshot?> ReadAsync(CancellationToken ct) => Run<GrantSnapshot?>(async slot =>
    {
        if (slot.Current is not { } current || context.Expected is { } expected &&
            (expected.Name != backend.Connection || current.Preferences?.GetValueOrDefault(revision) != expected.Stamp))
            return null;
        var observedAt = await slot.Db.NowAsync(time, ct);
        return observedAt < slot.Until ? current.Snapshot(slot.Approval(client), observedAt) : null;
    }, ct);

    private enum Scope { Client, Portal, Global }

    // Keep comparison inside the same connection lock as the write, including
    // after provider I/O. Only the exact receipt being committed is excluded.
    private async Task<bool> ConfirmedAsync(Slot slot, Scope scope, CancellationToken ct, string? receipt = null)
    {
        if (transaction == null)
            return true;
        if (scope == Scope.Global && displayedAccess!.Version != slot.Current?.Version)
            return false;
        var current = await AccessAsync(slot, scope, ct, receipt);
        return current.All(access => displayedAccess!.Access.Any(seen =>
            seen.Authority == access.Authority && seen.Covers(access)));
    }

    private async Task<ConnectionStatus.Access[]> AccessAsync(Slot slot, Scope scope, CancellationToken ct, string? receipt = null)
    {
        var attempts = await slot.Db.Logins.AsNoTracking().Where(l => l.Owner == key && l.ExpiresAt > slot.Now &&
            l.Id != receipt).ToArrayAsync(ct);
        // Disconnecting or replacing the old connection also cancels a
        // pending switch away from it. Include that client in the impact.
        var switches = await slot.Db.Logins.AsNoTracking().Where(l => l.Previous == key && l.ExpiresAt > slot.Now)
            .ToArrayAsync(ct);
        var now = await slot.Db.NowAsync(time, ct);
        bool Included(string identity) => scope != Scope.Client || identity == caller.ClientKey;
        return mappings().Where(m => scope == Scope.Global || m.Revision == revision).Select(mapping =>
        {
            var prefix = WizardPrefix(slot, mapping.Wizard);
            var pending = attempts.Where(row => row.ExpiresAt > now && row.Id.StartsWith(prefix, StringComparison.Ordinal))
                .Select(row => ActiveLogin(slot, row)?.Client).OfType<string>()
                .Concat(switches.Where(l => l.ExpiresAt > now && l.Assignment == MappingId(mapping.Revision))
                    .Select(l => ReadLogin(l).Client)).Where(Included)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var approvals = slot.Clients.Values.Where(p => now < slot.Until && p.Revision == mapping.Revision && Included(p.Client))
                .ToDictionary(p => p.Client, p => p.Approval, StringComparer.Ordinal);
            return new ConnectionStatus.Access(mapping.Authority, approvals, pending);
        }).GroupBy(p => p.Authority).Select(group => new ConnectionStatus.Access(group.Key,
            group.SelectMany(p => p.Approvals).ToDictionary(), group.SelectMany(p => p.PendingClients).Distinct().ToArray()))
            .OrderBy(p => p.Authority, StringComparer.Ordinal).ToArray();
    }

    public Task<ConnectionStatus?> InspectAsync(CancellationToken ct) => Run<ConnectionStatus?>(async slot =>
    {
        var access = await AccessAsync(slot, Scope.Global, ct);
        var now = await slot.Db.NowAsync(time, ct);
        return new(now < slot.Until ? slot.Current?.Snapshot(slot.Approval(client), now) : null,
            slot.Row?.ExpiresAt <= now, access.Any(p => p.Pending), access);
    }, ct);

    private static void SaveWithdrawal(IDataProtector protector, GrantDatabase.Grant row, GrantRecord current,
        Dictionary<string, Permission> clients)
    {
        row.Permissions = Encode(protector, PermissionPurpose(current), clients);
        // Release an unsent lease immediately. A submitted rotation must stay fenced
        // until its owner records the outcome for the remaining approved clients.
        if (current.RefreshLease is { Dispatched: false } lease && !clients.Values.Any(p => p.Approval == lease.Approval))
            row.Payload = Encode(protector, "grant", current with { RefreshLease = null });
    }

    public Task<bool> RemovePortalAsync(Guid? generation, CancellationToken ct) => Run(async slot =>
    {
        if (slot.Current?.Generation != generation || !await ConfirmedAsync(slot, Scope.Portal, ct))
            return false;
        await CancelPortalLoginsAsync(slot, ct);
        if (context.Expected?.Name == backend.Connection)
            await CancelAssignmentAsync(slot, ct);
        if (slot.Current is { } current)
        {
            foreach (var item in slot.Clients.Where(p => p.Value.Revision == revision).ToArray())
                slot.Clients.Remove(item.Key);
            SaveWithdrawal(protector, slot.Row!, current, slot.Clients);
        }
        return await slot.SaveAsync(slot.Until);
    }, ct);

    public Task<bool> WithdrawAsync(Guid generation, CancellationToken ct) => Run(async slot =>
    {
        if (slot.Current is not { } current || current.Generation != generation ||
            !await ConfirmedAsync(slot, Scope.Client, ct) || !slot.Clients.Remove(client))
            return false;
        var prefix = LoginPrefix(slot);
        await slot.Db.Logins.Where(l => l.Owner == key && l.Id.StartsWith(prefix)).ExecuteDeleteAsync(ct);
        if (context.Expected?.Name == backend.Connection)
        {
            var assignment = AssignmentId;
            var attempts = await slot.Db.Logins.Where(l => l.Assignment == assignment).ToArrayAsync(ct);
            foreach (var row in attempts)
                if (ReadLogin(row).Client == caller.ClientKey)
                    slot.Db.Remove(row);
        }
        SaveWithdrawal(protector, slot.Row!, current, slot.Clients);
        return await slot.SaveAsync(slot.Until);
    }, ct);

    public Task<bool> ApproveAsync(Guid generation, CancellationToken ct) => Run(async slot =>
    {
        if (slot.Current is not { } current || current.Generation != generation || !await SelectAsync(slot, false, ct))
            return false;
        // An enlisted approval came from an unapproved form. Reject a second
        // tab if consent has since changed. Store-only callers allow idempotence.
        if (!slot.Clients.TryAdd(client, Consent()))
            return transaction == null;
        slot.Row!.Permissions = Protect(PermissionPurpose(current), slot.Clients);
        return await slot.SaveAsync(slot.Until);
    }, ct, selecting: true);

    public Task<bool> RejectAccessAsync(Guid version, CancellationToken ct, Guid? approval = null) => Run(async slot =>
    {
        if (slot.Current is not { } current || current.Version != version || !slot.Approved(client, approval))
            return false;
        if (current.Refresh == null)
            return await DeleteAsync(slot, slot.Until, ct);
        // Keep a pending refresh fenced by the same version. Never extend storage on refusal.
        slot.Row!.Payload = Protect("grant", current with { AccessExpiresAt = Min(slot.Now, current.AccessExpiresAt) });
        return await slot.SaveAsync(slot.Until);
    }, ct);

    public Task<IRefreshLease?> TryLeaseAsync(Guid version, TimeSpan duration, CancellationToken ct, Guid? approval = null) =>
        Run<IRefreshLease?>(async slot =>
        {
            if (slot.Current is not { Refresh: not null } current || current.Version != version ||
                !slot.Approved(client, approval) || duration <= TimeSpan.Zero)
                return null;
            if (current.RefreshLease?.End > slot.Now)
            {
                using var contention = PortalTelemetry.Begin(Operation.LeaseContention, backend: backend);
                contention?.Complete(Outcome.Rejected);
                return null;
            }
            var end = duration >= slot.Until - slot.Now ? slot.Until : slot.Now + duration;
            var lease = new Lease(Guid.NewGuid(), slot.Approval(client)!.Value, end, current.RefreshLease?.Dispatched == true);
            slot.Row!.Payload = Protect("grant", current with { RefreshLease = lease });
            return await slot.SaveAsync(end)
                ? new RefreshLease(this, current.Generation, version, lease, current.RefreshLease != null) : null;
        }, ct);

    private sealed class RefreshLease(PostgresGrant owner, Guid generation, Guid version, Lease lease,
        bool takeover) : IRefreshLease
    {
        public DateTimeOffset ExpiresAt => lease.End;
        public bool IsTakeover => takeover;

        public bool RotationUncertain => lease.Dispatched;

        private bool Owns(GrantRecord current, Slot slot) =>
            current.Generation == generation && current.Version == version && current.RefreshLease?.Fence == lease.Fence &&
            lease.End > slot.Now &&
            // Withdrawal stops new submissions. A rotation already sent must be recorded for other clients.
            (current.RefreshLease.Dispatched || slot.Approval(owner.client) == lease.Approval);

        public Task<bool> StartExchangeAsync(CancellationToken ct) => owner.Run(async slot =>
        {
            if (slot.Current is not { } current || !Owns(current, slot) || current.RefreshLease!.Dispatched)
                return false;
            slot.Row!.Payload = owner.Protect("grant", current with { RefreshLease = lease with { Dispatched = true } });
            return await slot.SaveAsync(lease.End);
        }, ct);

        public Task<bool> CommitAsync(BackendTokens tokens, CancellationToken ct) => FinishAsync(tokens, false, ct);
        public Task<bool> RevokeAsync(CancellationToken ct) => FinishAsync(null, true, ct);
        public Task<bool> ReleaseAsync(CancellationToken ct) => FinishAsync(null, false, ct);

        private Task<bool> FinishAsync(BackendTokens? tokens, bool revoke, CancellationToken ct) =>
            owner.Run(async slot =>
            {
                if (slot.Current is not { } current || !Owns(current, slot) ||
                    RotationUncertain && !revoke)
                    return false;
                if (revoke)
                    return await owner.DeleteAsync(slot, lease.End, ct);

                var next = tokens == null ? current with { RefreshLease = null }
                    : Write(slot.Now, owner.Settings, tokens, current.Scopes, current.Account, current);
                if (next == null)
                    return false;
                slot.Row!.Payload = owner.Protect("grant", next);
                slot.Row.ExpiresAt = next.StoredUntil;
                return await slot.SaveAsync(tokens == null ? lease.End :
                    Min(lease.End, Min(next.StoredUntil, next.AccessExpiresAt)));
            }, ct);
    }

    private BackendDefinition.Settings Settings => backend.Options;

    private Task<int> CancelLoginsAsync(Slot slot, CancellationToken ct) =>
        slot.Db.Logins.Where(l => l.Owner == key || l.Previous == key).ExecuteDeleteAsync(ct);

    private async Task<bool> DeleteAsync(Slot slot, DateTimeOffset end, CancellationToken ct)
    {
        await CancelLoginsAsync(slot, ct);
        if (slot.Row != null)
            slot.Db.Remove(slot.Row);
        return await slot.SaveAsync(end);
    }

    private Task<int> CancelPortalLoginsAsync(Slot slot, CancellationToken ct)
    {
        // Browser logout already owns the exclusive portal guard. Lock only its existing
        // attempts, never unrelated grant slots. A conflicting cross-portal delete must
        // abort this logout (including ticket consumption) instead of forming a lock cycle.
        var prefix = PortalPrefix(portalRevision);
        return slot.Db.Database.ExecuteSqlAsync($"""
            DELETE FROM backend_auth.logins WHERE "Id" IN (
                SELECT "Id" FROM backend_auth.logins
                WHERE "Owner" = {key} AND starts_with("Id", {prefix}) FOR UPDATE NOWAIT)
            """, ct);
    }

    public Task<bool> CancelLoginsAsync(CancellationToken ct) => Run(async slot =>
    {
        if (backend.Choice != null)
            await CancelAssignmentAsync(slot, ct);
        else
            await CancelPortalLoginsAsync(slot, ct);
        return await slot.SaveAsync(caller.ExpiresAt);
    }, ct, loginsOnly: true);

    public Task<DisconnectedGrant?> DisconnectAsync(Guid? generation, CancellationToken ct) =>
        Run<DisconnectedGrant?>(async slot =>
        {
            if (slot.Current?.Generation != generation || !await ConfirmedAsync(slot, Scope.Global, ct) ||
                !await DeleteAsync(slot, slot.Until, ct))
                return null;
            return new(slot.Current?.Credentials());
        }, ct);

    public async Task<bool> RemoveAsync(Guid? generation, CancellationToken ct) =>
        await DisconnectAsync(generation, ct) != null;

    // Check again after any waits for locks or writes. A failed fence rolls the entire transaction
    // back, including deletes. A successful replacement must still beat the old storage deadline.
    private sealed class Slot(GrantDatabase db, TimeProvider clock, GrantStorage.Confirmation? browser, CancellationToken ct)
    {
        internal GrantDatabase Db => db;
        internal required DateTimeOffset Now { get; init; }
        internal required DateTimeOffset Until { get; set; }
        internal GrantDatabase.Grant? Row { get; init; }
        internal BackendRegistration? Registration { get; init; }
        internal GrantRecord? Current { get; init; }
        internal Dictionary<string, Permission> Clients { get; init; } = [];
        internal Guid? Approval(string client) => Clients.GetValueOrDefault(client)?.Approval;
        internal bool Approved(string client, Guid? expected) =>
            Approval(client) is { } current && (expected == null || current == expected);

        internal async Task<bool> SaveAsync(DateTimeOffset limit)
        {
            await db.SaveChangesAsync(ct);
            var deadline = Min(Until, limit);
            if (await db.NowAsync(clock, ct) >= deadline)
                return false;
            if (browser == null)
                await db.Database.CommitTransactionAsync(ct);
            else
                browser.RequireBefore(deadline);
            return true;
        }
    }

    private async Task<T?> Run<T>(Func<Slot, Task<T>> action, CancellationToken ct, bool loginsOnly = false, bool selecting = false)
    {
        using var scope = PortalTelemetry.Begin(Operation.Grants, backend: backend);
        try
        {
            await using var db = new GrantDatabase(options);
            if (transaction != null)
                db.Database.SetDbConnection(transaction.Connection!);
            await using var tx = transaction == null ? await db.Database.BeginTransactionAsync(ct)
                : await db.Database.UseTransactionAsync(transaction, ct);
            // Only a new selection competes for the assignment. An approval or
            // replacement of its current name is fenced by that name's row.
            if (selecting && context.Expected is { } choice && choice.Name != backend.Connection)
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({AssignmentId}, 3))", ct);
            // The advisory lock also serializes first logins where no row exists. Hash collisions
            // only serialize unrelated operations. Row locks coordinate with SKIP LOCKED cleanup.
            if (!loginsOnly || transaction == null)
                await db.Database.SqlQuery<Guid>($"""
                    SELECT d.generation AS "Value" FROM backend_auth.deployment d
                    CROSS JOIN pg_advisory_xact_lock(hashtextextended({key}, 0))
                    WHERE d.generation = {deployment} AND d.pending IS NULL FOR SHARE OF d
                    """).SingleAsync(ct);
            // Sign-out cancels transactions without depending on decrypting the retained credentials.
            var row = loginsOnly ? null : await db.Grants.FromSql($"""
                SELECT * FROM backend_auth.named_grants WHERE "Owner" = {key} FOR UPDATE
                """).SingleOrDefaultAsync(ct);
            // Keep the generation stable until this short transaction commits, including
            // first logins where there is no grant row to fence a registration change.
            var registration = loginsOnly ? null : await PostgresRegistrations.ReadAsync(db, protection, registrationKey, ct);
            var now = await db.NowAsync(time, ct);
            if (caller.ExpiresAt <= now)
            {
                scope?.Complete(Outcome.Expired);
                return default;
            }
            GrantRecord? current = null;
            var tagLegacy = false;
            if (row != null && row.Binding == binding && row.ExpiresAt > now)
            {
                current = Unprotect<GrantRecord>("grant", row.Payload);
                if (current.StoredUntil != row.ExpiresAt)
                    throw new CryptographicException();
                var name = MappingRevisions.Slot(binding, backend.Connection);
                if (row.Revision != null && row.Revision != name)
                    throw new CryptographicException();
                if (row.Revision == null)
                {
                    // A real owner lookup on the original bindings is conclusive even
                    // for a legacy grant with multiple names and no remaining approvals.
                    tagLegacy = true;
                    row.Revision = name;
                    await db.SaveChangesAsync(ct);
                }
                if (current.Registration != null && current.Registration != registration)
                    current = null;
            }
            var slot = new Slot(db, time, displayedAccess, ct)
            {
                Now = now,
                Row = row,
                Registration = registration,
                Current = current,
                Until = current == null ? caller.ExpiresAt : Min(caller.ExpiresAt, current.StoredUntil),
                Clients = current == null ? [] : Unprotect<Dictionary<string, Permission>>(PermissionPurpose(current), row!.Permissions)
            };
            // A read-only Keep also depends on the live grant through publication.
            displayedAccess?.RequireBefore(slot.Until);
            var result = await action(slot);
            if (transaction == null && tagLegacy && db.Database.CurrentTransaction != null && result is GrantSnapshot or ConnectionStatus)
                await db.Database.CommitTransactionAsync(ct);
            scope?.Complete(result is false or null ? Outcome.Rejected : Outcome.Success);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            scope?.Complete(Outcome.Cancelled);
            throw;
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException or TimeoutException or CryptographicException
            or JsonException or InvalidOperationException)
        {
            scope?.Complete(Outcome.Unavailable);
            throw new GrantStoreException();
        }
    }
}
