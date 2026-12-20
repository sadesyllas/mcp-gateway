using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MCPGateway.Configuration;
using MCPGateway.Core;
using MCPGateway.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MCPGateway.OAuth;

internal sealed class DirectRequests(OAuthStore store, IDataProtectionProvider protection, TimeProvider time, IMappingRevisions revisions)
{
    internal sealed record Request(string Handle, CallerContext Caller, DateTimeOffset Deadline);

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string Prefix(PortalDefinition portal, CallerContext.Principal user) =>
        Digest($"{portal.Id}|{portal.Resource}|{portal.OAuth!.ClientId}|{portal.OAuth.Audience}|" +
            $"{user.Environment}|{user.TenantId}|{user.ObjectId}") + ".";

    private string CurrentPrefix(PortalDefinition portal, CallerContext.Principal user) =>
        Prefix(portal, user) + revisions.Portal(portal.Id) + ".";

    private IDataProtector Protector(PortalDefinition portal, string id) =>
        protection.CreateProtector("direct-request-v1", portal.OAuth!.ClientId.ToString(), portal.OAuth.Audience.ToString(), id);

    internal async Task RememberAsync(PortalDefinition portal, CallerContext caller, CancellationToken ct)
    {
        // At most one row per verified application per user. Re-listing cannot replace a live
        // selection or extend its deadline. Each subsequent transaction gets a new handle.
        var id = CurrentPrefix(portal, caller.Identity) + Digest(caller.ClientKey);
        var now = time.GetUtcNow();
        var end = now + OAuthProxy.InteractionLifetime;
        var deadline = caller.ExpiresAt < end ? caller.ExpiresAt : end;
        var pending = new Request(InteractionStore.RandomValue(), caller, deadline);
        var payload = Protector(portal, id).Protect(JsonSerializer.Serialize(pending));
        await store.Database.ExecuteSqlAsync($"""
            INSERT INTO "Interactions" ("Id", "ExpiresAt", "Payload","Revision") VALUES ({id}, {deadline}, {payload}, {revisions.Portal(portal.Id)})
            ON CONFLICT ("Id") DO UPDATE SET "Revision" = EXCLUDED."Revision", "ExpiresAt" = EXCLUDED."ExpiresAt", "Payload" = EXCLUDED."Payload"
            WHERE "Interactions"."ExpiresAt" <= {now}
            """, ct);
    }

    internal async Task<List<Request>> FindAsync(PortalDefinition portal, CallerContext.Principal user,
        CancellationToken ct, string? consume = null)
    {
        var prefix = CurrentPrefix(portal, user);
        var now = time.GetUtcNow();
        var rows = await store.Interactions.AsNoTracking().Where(r => r.Id.StartsWith(prefix) && r.ExpiresAt > now)
            .OrderByDescending(r => r.ExpiresAt).ThenBy(r => r.Id).Take(16).ToArrayAsync(ct);
        var result = new List<Request>();
        foreach (var row in rows)
        {
            var pending = JsonSerializer.Deserialize<Request>(Protector(portal, row.Id).Unprotect(row.Payload));
            if (pending is null || pending.Deadline <= now || pending.Caller.InteractivePrincipal != user ||
                pending.Caller.OAuthClientId is not null || !PortalAccess.Evaluate(portal, pending.Caller).Allowed)
                continue;
            if (consume is null || consume == pending.Handle && await store.Interactions
                .Where(r => r.Id == row.Id && r.Payload == row.Payload && r.ExpiresAt > now).ExecuteDeleteAsync(ct) == 1)
                result.Add(pending);
        }
        return result;
    }
}
