using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MCPGateway.Configuration;
using MCPGateway.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace MCPGateway.OAuth;

internal sealed partial class InteractionStore(OAuthStore store, IDataProtectionProvider protection, TimeProvider time, IMappingRevisions revisions)
{
    internal sealed record Pending(string Query, string? ClientId, DateTimeOffset Deadline, CallerContext? Caller = null,
        string? Session = null, CallerContext? Direct = null, BackendWizard.Selection? Selection = null,
        DateTimeOffset Started = default, int Step = 0, string Summary = "", BackendWizard.ReviewStep[]? Review = null)
    {
        internal bool Management => ClientId == null && Direct == null;

        internal DateTimeOffset VisitDeadline => new[] { Deadline, Started + OAuthProxy.InteractionLifetime, Caller!.ExpiresAt }.Min();

        internal bool LiveAt(DateTimeOffset now) =>
            Started != default && now < Deadline && now < Started + OAuthProxy.InteractionLifetime &&
            Caller != null && now < Caller.ExpiresAt && (Direct == null || now < Direct.ExpiresAt);
    }

    internal Task<DateTimeOffset> NowAsync(CancellationToken ct) =>
        store.Database.SqlQueryRaw<DateTimeOffset>("""SELECT clock_timestamp() AS "Value" """).SingleAsync(ct);

    // Cutoffs use the primary alone. For expiry a faster local clock may only
    // shorten authority, including after a wait inside a transaction.
    internal async Task<DateTimeOffset> AuthorityTimeAsync(CancellationToken ct)
    {
        var primary = await NowAsync(ct);
        var local = time.GetUtcNow();
        return local > primary ? local : primary;
    }

    // The enlisted stores can delete the records whose deadlines still
    // govern the final write. Scope the earliest limit to this transaction,
    // not to a later dashboard publication on the same request.
    private Guid deadlineTransaction;
    private DateTimeOffset commitBefore = DateTimeOffset.MaxValue;

    internal void RequireBefore(DateTimeOffset deadline)
    {
        var transaction = store.Database.CurrentTransaction!.TransactionId;
        if (transaction != deadlineTransaction || deadline < commitBefore)
        {
            deadlineTransaction = transaction;
            commitBefore = deadline;
        }
    }

    // The guards from CurrentAsync still protect the mutation. Check time
    // after the last write without mistaking our own cutoff for cancellation.
    // On false the caller disposes the uncommitted transaction.
    internal async Task<bool> TryCommitAsync(Pending pending, CancellationToken ct)
    {
        var now = await AuthorityTimeAsync(ct);
        if (!pending.LiveAt(now) || store.Database.CurrentTransaction!.TransactionId == deadlineTransaction && now >= commitBefore)
            return false;
        await store.Database.CommitTransactionAsync(ct);
        return true;
    }

    // A provider or Entra request may be outside the database when the user cancels.
    // Keep an opaque cutoff for one maximum interaction lifetime. Check it again under
    // the same principal lock as logout/disconnect before committing a browser mutation.
    private static string Owner(PortalDefinition portal, CallerContext caller) =>
        "browser:" + DirectRequests.Prefix(portal, caller.Identity);

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Withdrawal(string target, CallerContext client) =>
        "withdraw:" + Digest(target + "|" + client.ClientKey);

    private static string Connection(CallerContext caller, BackendWizard.Selection selection) =>
        "connection:" + Digest(JsonSerializer.Serialize(new { caller.Identity, selection.Backend, selection.Connection }));

    private static string Mapping(string owner, BackendWizard.Selection selection) =>
        owner + "mapping:" + Digest(selection.Backend + "|" + selection.Preference!.Mapping);

    internal Task<DateTimeOffset> SwitchAsync(PortalDefinition portal, Pending pending, CancellationToken ct) =>
        FenceAsync(Mapping(Owner(portal, pending.Caller!), pending.Selection!), ct);

    internal async Task<bool> CurrentAsync(PortalDefinition portal, Pending pending, CancellationToken ct)
    {
        var owner = Owner(portal, pending.Caller!);
        var connection = pending.Selection is { } selected ? Connection(pending.Caller!, selected) : null;
        if (store.Database.CurrentTransaction != null)
        {
            // Logout alone takes this guard exclusively. Grant actions reach this point
            // after locking a single grant and staging their changes. Never queue while
            // holding login rows that logout might need. Losing work rolls back.
            if (pending.Session != null)
                await store.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({owner}, 1))", ct);
            else if (!await store.Database.SqlQuery<bool>($"""
                SELECT pg_try_advisory_xact_lock_shared(hashtextextended({owner}, 1)) AS "Value"
                """).SingleAsync(ct))
                return false;
        }
        var cutoff = pending.Started + OAuthProxy.InteractionLifetime;
        var target = owner + connection;
        var mapping = pending.Selection?.Preference == null ? null : Mapping(owner, pending.Selection);
        var switched = pending.Selection?.Switched;
        var prior = pending.Selection?.Preference?.Name is { } old ?
            Connection(pending.Caller!, pending.Selection with { Connection = old }) : null;
        var priorClient = prior == null ? null : Withdrawal(owner + prior, pending.Direct ?? pending.Caller!);
        var withdrawal = connection == null || pending.Management
            ? null : Withdrawal(target, pending.Direct ?? pending.Caller!);
        // Only the successful initiator can consume its receipt after its own global fence.
        var completed = pending.Selection?.Completed;
        return !await store.Interactions.AnyAsync(row =>
                row.Id == mapping && row.ExpiresAt >= cutoff && row.ExpiresAt != switched ||
                prior != null && prior != connection && switched == null &&
                    (row.Id == prior || row.Id == owner + prior || row.Id == priorClient) && row.ExpiresAt >= cutoff ||
                (row.Id == owner || row.Id == target || row.Id == withdrawal) && row.ExpiresAt >= cutoff ||
                row.Id == connection && row.ExpiresAt >= cutoff && row.ExpiresAt != completed, ct) &&
            pending.LiveAt(await AuthorityTimeAsync(ct));
    }

    internal enum Removal { Client, Portal, Global }

    // Only call inside the transaction that obtained the corresponding locks in CurrentAsync.
    internal async Task<DateTimeOffset> CancelAsync(PortalDefinition portal, CallerContext caller,
        BackendWizard.Selection? selection, CancellationToken ct, Removal scope = Removal.Portal)
    {
        var connection = selection == null ? null : Connection(caller, selection);
        var target = Owner(portal, caller) + connection;
        var id = scope switch
        {
            Removal.Client => Withdrawal(target, caller),
            Removal.Global => connection!,
            _ => target
        };
        var expires = await FenceAsync(id, ct);
        if (selection == null)
        {
            var prefix = DirectRequests.Prefix(portal, caller.Identity);
            await store.Interactions.Where(row => row.Id.StartsWith(prefix)).ExecuteDeleteAsync(ct);
        }
        return expires;
    }

    private async Task<DateTimeOffset> FenceAsync(string id, CancellationToken ct)
    {
        var expires = await NowAsync(ct) + OAuthProxy.InteractionLifetime;
        await store.Database.ExecuteSqlAsync($"""
            INSERT INTO "Interactions" ("Id", "ExpiresAt", "Payload") VALUES ({id}, {expires}, '')
            ON CONFLICT ("Id") DO UPDATE SET "ExpiresAt" = EXCLUDED."ExpiresAt"
            """, ct);
        return expires;
    }

    internal static string RandomValue() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    // Bind each one-use POST to both the hidden value on that form and its own
    // secure browser cookie. Tabs may complete in any order, including across replicas.
    internal sealed class Form(string stage, Pending pending)
    {
        internal string Csrf { get; } = RandomValue();
        private string Browser { get; } = RandomValue();

        internal Task SaveAsync(InteractionStore store, PortalDefinition portal, CancellationToken ct) =>
            store.SaveAsync(portal, stage, Csrf + Browser, pending, ct);

        internal void Publish(HttpContext http) =>
            http.Response.Cookies.Append(FormCookie(stage, Csrf), Browser, new CookieOptions
            {
                Path = "/",
                Secure = true,
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Expires = pending.Deadline
            });
    }

    internal async Task<string> IssueFormAsync(HttpContext http, PortalDefinition portal, string stage, Pending pending,
        List<Form>? dashboard = null)
    {
        var form = new Form(stage, pending);
        if (dashboard != null)
            dashboard.Add(form);
        else
        {
            await form.SaveAsync(this, portal, http.RequestAborted);
            form.Publish(http);
        }
        return form.Csrf;
    }

    // The original POST cannot see cookie changes from another tab. Only a
    // verified browser sign-in may register a context. It confers no authority.
    private static string Dashboard(string cookie) => "dashboard:" + Digest(cookie);

    internal Task RetireDashboardAsync(string cookie, CancellationToken ct)
    {
        var id = Dashboard(cookie);
        return store.Interactions.Where(row => row.Id == id).ExecuteDeleteAsync(ct);
    }

    internal Task RegisterDashboardAsync(PortalDefinition portal, string cookie, Pending visit, CancellationToken ct) =>
        InsertAsync(portal, Dashboard(cookie), visit.VisitDeadline, "", ct);

    // Never recreate a retired key. A verified visit with no live marker
    // starts a fresh browser context with a newly protected cookie.
    internal async Task<bool> ReuseDashboardAsync(PortalDefinition portal, string cookie, Pending visit, CancellationToken ct)
    {
        var id = Dashboard(cookie);
        var deadline = visit.VisitDeadline;
        return await store.Database.ExecuteSqlAsync($"""
            UPDATE "Interactions" SET "ExpiresAt" = GREATEST("ExpiresAt", {deadline})
            WHERE "Id" = {id} AND "Revision" = {revisions.Portal(portal.Id)} AND "ExpiresAt" > clock_timestamp()
            """, ct) == 1;
    }

    // At publication the row lock orders an account switch with the commit.
    // The earlier check has no surrounding transaction and releases immediately.
    internal async Task<bool> DashboardCurrentAsync(string cookie, CancellationToken ct)
    {
        var id = Dashboard(cookie);
        var expiry = await store.Database.SqlQuery<DateTimeOffset>($"""
            SELECT "ExpiresAt" AS "Value" FROM "Interactions" WHERE "Id" = {id} FOR SHARE
            """).SingleOrDefaultAsync(ct);
        if (store.Database.CurrentTransaction != null)
            RequireBefore(expiry);
        return expiry > await AuthorityTimeAsync(ct);
    }

    // Each dashboard grant read releases its lock independently. Only the new
    // forms share a transaction. Check the original visit after the last write
    // so a logout or expiry during rendering leaves no usable form or cookie.
    internal async Task<bool> PublishDashboardAsync(HttpContext http, PortalDefinition portal, Pending visit,
        string cookie, List<Form> forms)
    {
        var ct = http.RequestAborted;
        await using var tx = await store.Database.BeginTransactionAsync(ct);
        foreach (var form in forms)
            await form.SaveAsync(this, portal, ct);
        if (!await DashboardCurrentAsync(cookie, ct) || !await CurrentAsync(portal, visit, ct) || !await TryCommitAsync(visit, ct))
            return false;
        foreach (var form in forms)
            form.Publish(http);
        return true;
    }

    internal async Task<Pending?> TakeFormAsync(HttpContext http, PortalDefinition portal, string stage,
        IFormCollection form)
    {
        if (form["csrf"] is not [string csrf] || csrf.Length != 43 ||
            http.Request.Cookies[FormCookie(stage, csrf)] is not { Length: 43 } browser)
            return null;
        return await TakeAsync(portal, stage, csrf + browser, http.RequestAborted);
    }

    internal static void ClearForm(HttpContext http, string stage, IFormCollection form) =>
        http.Response.Cookies.Delete(FormCookie(stage, form["csrf"].ToString()), new CookieOptions { Secure = true, Path = "/" });

    private static string FormCookie(string stage, string csrf) =>
        (stage == "wizard" ? "__Host-finish." : "__Host-connections.") + csrf;

    // The database sees neither the lookup credential nor the transaction contents. Bind both
    // stages to the routed portal, its current proxy registration, the stage and the row ID.
    private (string Id, IDataProtector Protector) Binding(PortalDefinition portal, string stage, string key)
    {
        var id = Digest(key);
        var config = portal.OAuth!;
        return (id, protection.CreateProtector("interactive-v1", portal.Id, portal.Resource.AbsoluteUri,
            config.ClientId.ToString(), config.Audience.ToString(), revisions.Portal(portal.Id), stage, id));
    }

    internal async Task SaveAsync(PortalDefinition portal, string stage, string key, Pending pending, CancellationToken ct)
    {
        var (id, protector) = Binding(portal, stage, key);
        await InsertAsync(portal, id, pending.Deadline, protector.Protect(JsonSerializer.Serialize(pending)), ct);
    }

    private async Task InsertAsync(PortalDefinition portal, string id, DateTimeOffset expires, string payload, CancellationToken ct)
    {
        store.Interactions.Add(new OAuthStore.Interaction
        {
            Id = id,
            Revision = revisions.Portal(portal.Id),
            ExpiresAt = expires,
            Payload = payload
        });
        await store.SaveChangesAsync(ct);
    }

    internal async Task<Pending?> TakeAsync(PortalDefinition portal, string stage, string key, CancellationToken ct)
    {
        var (id, protector) = Binding(portal, stage, key);
        var now = time.GetUtcNow();
        var rows = store.Interactions.Where(row => row.Id == id && row.ExpiresAt > now);
        var payload = await rows.Select(row => row.Payload).SingleOrDefaultAsync(ct);
        if (payload is null)
            return null;
        try
        {
            var pending = JsonSerializer.Deserialize<Pending>(protector.Unprotect(payload));
            // Only the replica winning this delete may continue, even with concurrent callbacks.
            return pending is not null && pending.Deadline > time.GetUtcNow() &&
                (pending.Caller == null || await CurrentAsync(portal, pending, ct)) &&
                await rows.ExecuteDeleteAsync(ct) == 1 ? pending : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
