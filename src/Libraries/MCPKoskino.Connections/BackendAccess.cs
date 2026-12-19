using MCPKoskino.Configuration;
using MCPKoskino.Core;

namespace MCPKoskino.Connections;

/// <summary>One approved generation for one verified caller. Never carry it over to another operation.</summary>
public sealed class BackendAccess
{
    private readonly IBackendGrant grant;
    private readonly TimeProvider time;
    private readonly Guid version;
    private readonly string access;

    private BackendAccess(IBackendGrant grant, GrantSnapshot snapshot, string access, TimeProvider time)
    {
        this.grant = grant;
        this.time = time;
        this.access = access;
        version = snapshot.Version;
        Generation = snapshot.Generation;
    }

    /// <summary>A replacement invalidates continuations even when a provider returns identical token bytes.</summary>
    public Guid Generation { get; }

    /// <summary>Exclude workloads and unapproved or unusable connections without falling back to another credential.</summary>
    public static async Task<BackendAccess?> SelectAsync(IGrantStore? store, PortalDefinition portal,
        BackendDefinition backend, CallerContext caller, TimeProvider time, CancellationToken ct)
    {
        if (store == null || portal.OAuth == null || caller.InteractivePrincipal == null)
            return null;
        var grant = store.Open(portal.Id, backend.Id, caller);
        var current = await grant.ReadAsync(ct);
        return current != null && current.Access(time.GetUtcNow()) is { } access
            ? new BackendAccess(grant, current, access, time) : null;
    }

    /// <summary>Recheck approval and expiry at each outbound send, including list pages and tool dispatch.</summary>
    public async Task<string> BearerAsync(CancellationToken ct)
    {
        if (await grant.ReadAsync(ct) is not { } current || current.Generation != Generation ||
            current.Version != version || current.Access(time.GetUtcNow()) != access)
            throw new InvalidOperationException("Connection unavailable.");
        return access;
    }
}
