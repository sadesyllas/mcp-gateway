using System.Security.Cryptography;
using System.Text.Json;
using MCPGateway.Configuration;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MCPGateway.OAuth;

internal sealed partial class InteractionStore
{
    // The host cannot select a portal on a shared return. Authenticate the route,
    // lifetime and content together before selecting any portal-specific handler.
    internal sealed record BackendStep(string Login, string Browser, string? Verifier, DateTimeOffset Deadline,
        string? Code = null);

    internal sealed record Return(string Authority, string Revision, string Stage, DateTimeOffset Expires,
        Pending Pending, string Transaction, string? PortalCookie = null, string? CallbackCookie = null,
        string? Oidc = null, Dictionary<string, string>? Correlation = null, BackendStep? Backend = null);

    internal Return Start(PortalDefinition portal, Pending pending) =>
        new(portal.Origin.Authority, revisions.Portal(portal.Id), "", pending.Deadline, pending, RandomValue());

    // The enlisted login has registered its effective lifetime, including any
    // earlier grant expiry. Carry it across requests independently of each
    // one-minute handoff and of the rest of the wizard.
    internal Return StartBackend(PortalDefinition portal, Pending pending, string login, string browser, string verifier) =>
        Start(portal, pending) with { Backend = new(login, browser, verifier, commitBefore) };

    private IDataProtector ReturnProtector(string id) => protection.CreateProtector("provider-return-v1", id);

    internal async Task<string?> IssueReturnAsync(PortalDefinition portal, Return flow, string stage,
        bool provider, CancellationToken ct)
    {
        var handle = RandomValue();
        var id = Digest(handle);
        var now = await NowAsync(ct);
        var expires = flow.Pending.Deadline;
        if (!provider && expires > now.AddMinutes(1))
            expires = now.AddMinutes(1);
        if (flow.Pending.Caller is { } caller && expires > caller.ExpiresAt)
            expires = caller.ExpiresAt;
        if (flow.Pending.Direct is { } direct && expires > direct.ExpiresAt)
            expires = direct.ExpiresAt;

        // Connect already owns a transaction. Later backend hops consume the
        // incoming handle first and commit only the new handle here. A wait
        // counts against both deadlines, even when the new state lives longer.
        await using var tx = flow.Backend != null && store.Database.CurrentTransaction == null
            ? await store.Database.BeginTransactionAsync(ct) : null;
        if (flow.Backend is { } step)
        {
            if (expires > step.Deadline)
                expires = step.Deadline;
            RequireBefore(flow.Expires);
            RequireBefore(expires);
        }
        var payload = flow with { Stage = stage, Expires = expires };
        await InsertAsync(portal, id, expires, ReturnProtector(id).Protect(JsonSerializer.Serialize(payload)), ct);
        if (tx != null && !await TryCommitReturnAsync(portal, flow.Pending, ct))
            return null;
        return handle;
    }

    internal async Task<bool> TryCommitReturnAsync(PortalDefinition portal, Pending pending, CancellationToken ct) =>
        await CurrentAsync(portal, pending, ct) && await TryCommitAsync(pending, ct);

    // Reading does not consume. A refused admission must leave the handle usable
    // for the original browser, on either replica, within the original lifetime.
    internal async Task<Return?> ResolveAsync(string handle, CancellationToken ct)
    {
        var id = Digest(handle);
        var payload = await store.Interactions.AsNoTracking().Where(row => row.Id == id && row.ExpiresAt > DateTimeOffset.UtcNow)
            .Select(row => row.Payload).SingleOrDefaultAsync(ct);
        if (payload == null)
            return null;
        try
        {
            return JsonSerializer.Deserialize<Return>(ReturnProtector(id).Unprotect(payload));
        }
        catch (CryptographicException)
        {
            _ = await store.DataProtectionKeys.AnyAsync(ct);
            return null;
        }
    }

    internal async Task<bool> ConsumeAsync(PortalDefinition portal, Return flow, string handle, CancellationToken ct)
    {
        // Older backend handoffs without a protected login deadline must restart.
        if (flow.Revision != revisions.Portal(portal.Id) || flow.Expires <= time.GetUtcNow() ||
            flow.Backend != null && flow.Expires > flow.Backend.Deadline ||
            flow.Pending.Caller != null && !await CurrentAsync(portal, flow.Pending, ct))
            return false;

        var id = Digest(handle);
        return await store.Database.ExecuteSqlAsync($"""
            DELETE FROM "Interactions" WHERE "Id" = {id}
            AND "ExpiresAt" > clock_timestamp() AND {flow.Expires} > clock_timestamp()
            """, ct) == 1;
    }
}
