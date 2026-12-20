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
    internal sealed record BackendStep(string Login, string Browser, string? Verifier, string? Code = null);

    internal sealed record Return(string Authority, string Revision, string Stage, DateTimeOffset Expires,
        Pending Pending, string Transaction, string? PortalCookie = null, string? CallbackCookie = null,
        string? Oidc = null, Dictionary<string, string>? Correlation = null, BackendStep? Backend = null);

    internal Return Start(PortalDefinition portal, Pending pending) =>
        new(portal.Origin.Authority, revisions.Portal(portal.Id), "", pending.Deadline, pending, RandomValue());

    private IDataProtector ReturnProtector(string id) => protection.CreateProtector("provider-return-v1", id);

    internal async Task<string> IssueReturnAsync(Return flow, string stage, bool provider, CancellationToken ct)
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
        if (store.Database.CurrentTransaction != null)
            RequireBefore(expires);
        var payload = flow with { Stage = stage, Expires = expires };
        await InsertAsync(id, expires, ReturnProtector(id).Protect(JsonSerializer.Serialize(payload)), ct);
        return handle;
    }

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
        if (flow.Revision != revisions.Portal(portal.Id) || flow.Expires <= time.GetUtcNow() ||
            flow.Pending.Caller != null && !await CurrentAsync(portal, flow.Pending, ct))
            return false;

        var id = Digest(handle);
        return await store.Database.ExecuteSqlAsync($"""
            DELETE FROM "Interactions" WHERE "Id" = {id}
            AND "ExpiresAt" > clock_timestamp() AND {flow.Expires} > clock_timestamp()
            """, ct) == 1;
    }
}
