using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MCPKoskino.Configuration;
using MCPKoskino.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace MCPKoskino.OAuth;

internal sealed class InteractionStore(OAuthStore store, IDataProtectionProvider protection, TimeProvider time)
{
    internal sealed record Pending(string Query, string ClientId, DateTimeOffset Deadline, CallerContext? Caller = null);

    internal static string RandomValue() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    // The database sees neither the lookup credential nor the transaction contents. Bind both
    // stages to the routed portal, its current proxy registration, the stage and the row ID.
    private (string Id, IDataProtector Protector) Binding(PortalDefinition portal, string stage, string key)
    {
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var config = portal.OAuth!;
        return (id, protection.CreateProtector("interactive-v1", portal.Id, portal.Resource.AbsoluteUri,
            config.ClientId.ToString(), config.Audience.ToString(), stage, id));
    }

    internal async Task SaveAsync(PortalDefinition portal, string stage, string key, Pending pending, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await store.Interactions.Where(row => row.ExpiresAt <= now).ExecuteDeleteAsync(ct);
        var (id, protector) = Binding(portal, stage, key);
        store.Interactions.Add(new OAuthStore.Interaction
        {
            Id = id,
            ExpiresAt = pending.Deadline,
            Payload = protector.Protect(JsonSerializer.Serialize(pending))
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
                await rows.ExecuteDeleteAsync(ct) == 1 ? pending : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
