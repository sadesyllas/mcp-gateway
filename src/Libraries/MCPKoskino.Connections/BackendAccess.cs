using MCPKoskino.Configuration;
using MCPKoskino.Core;
using MCPKoskino.Observability;
using RefreshStatus = MCPKoskino.Connections.IRefreshProvider.Status;

namespace MCPKoskino.Connections;

/// <summary>One approved generation for one verified caller. Never carry it over to another operation.</summary>
public sealed class BackendAccess
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);
    private readonly IBackendGrant grant;
    private readonly TimeProvider time;
    private readonly IRefreshProvider provider;
    private readonly PortalDefinition portal;
    private readonly BackendDefinition backend;

    private BackendAccess(IBackendGrant grant, Guid generation, TimeProvider time, IRefreshProvider provider,
        PortalDefinition portal, BackendDefinition backend)
    {
        this.grant = grant;
        this.time = time;
        this.provider = provider;
        this.portal = portal;
        this.backend = backend;
        Generation = generation;
    }

    /// <summary>A replacement invalidates continuations even when a provider returns identical token bytes.</summary>
    public Guid Generation { get; }

    /// <summary>Exclude workloads and unapproved or unusable connections without falling back to another credential.</summary>
    public static async Task<BackendAccess?> SelectAsync(IGrantStore? store, IRefreshProvider? provider,
        PortalDefinition portal, BackendDefinition backend, CallerContext caller, TimeProvider time, CancellationToken ct)
    {
        if (store == null || provider == null || portal.OAuth == null || caller.InteractivePrincipal == null)
            return null;
        var grant = store.Open(portal.Id, backend.Id, caller);
        var current = await grant.ReadAsync(ct);
        return current is { Approved: true }
            ? new BackendAccess(grant, current.Generation, time, provider, portal, backend) : null;
    }

    /// <summary>
    /// Keep provider tokens opaque. Accept visible ASCII beyond RFC 6750 (including colons),
    /// excluding ambiguous separators, quoting and escapes in a single Authorization field.
    /// </summary>
    public static bool ValidBearer(string access) =>
        BackendAuthentication.IsHeaderValue("Bearer " + access) &&
        access.Any(c => c != '=') && access.All(c => c is not (' ' or ',' or '"' or '\\'));

    /// <summary>Check the generation and use only authoritative, approved access at each send.</summary>
    public async Task<(string Access, Guid Version)?> BearerAsync(Func<CancellationToken, Task>? reauthorize, CancellationToken ct)
    {
        var current = await ReadAsync(ct);
        if (current != null && current.RefreshDue(time.GetUtcNow()))
        {
            current = await RefreshAsync(current, ct);
            if (current != null && reauthorize != null)
            {
                // A reference may have been revoked while the provider or the winning replica
                // was busy. Revalidate it, then check grant approval again before dispatch.
                await reauthorize(ct);
                current = await ReadAsync(ct);
            }
        }
        if (current is { RefreshPending: true })
            throw new HttpRequestException();
        if (current?.Access(time.GetUtcNow()) is not { } access)
            return null;
        if (!ValidBearer(access))
            throw new InvalidDataException();
        return (access, current.Version);
    }

    /// <summary>Retire only the version refused by the endpoint. Do not retry the operation.</summary>
    public async Task<bool> NeedsReconnectAsync(Guid refusedVersion, CancellationToken ct) =>
        await grant.RejectAccessAsync(refusedVersion, ct) && await ReadAsync(ct) == null;

    private async Task<GrantSnapshot?> ReadAsync(CancellationToken ct)
    {
        var current = await grant.ReadAsync(ct);
        return current is { Approved: true } && current.Generation == Generation ? current : null;
    }

    private async Task<GrantSnapshot?> RefreshAsync(GrantSnapshot initial, CancellationToken ct)
    {
        using var operation = PortalTelemetry.Begin(Operation.Refresh, backend: backend);
        try
        {
            return await CoordinateAsync(initial, operation, ct);
        }
        catch (OperationCanceledException)
        {
            operation?.Complete(Outcome.Cancelled);
            throw;
        }
        catch (GrantStoreException)
        {
            operation?.Complete(Outcome.Unavailable);
            throw;
        }
    }

    private async Task<GrantSnapshot?> CoordinateAsync(GrantSnapshot initial, PortalTelemetry.Scope? operation,
        CancellationToken ct)
    {
        var delay = 25;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var lease = await grant.TryLeaseAsync(initial.Version, LeaseDuration, ct);
            if (lease != null)
            {
                var outcome = await ExchangeAsync(initial, lease, ct);
                if (outcome != Outcome.Success)
                {
                    operation?.Complete(outcome);
                    if (outcome == Outcome.Unavailable)
                        throw new HttpRequestException();
                    return null;
                }
            }

            // Owners also read back from the primary. No provider response directly authorizes a send.
            while (true)
            {
                var current = await ReadAsync(ct);
                if (current == null || current.Version != initial.Version)
                {
                    operation?.Complete(current == null ? Outcome.Stale : Outcome.Success);
                    return current;
                }
                if (!current.RefreshPending)
                {
                    // The owner released after a transient failure. Do not turn waiters into retries.
                    operation?.Complete(Outcome.Unavailable);
                    throw new HttpRequestException();
                }
                if (current.LeaseExpired)
                    break;
                await Task.Delay(delay, ct);
                delay = Math.Min(250, delay * 2);
            }
        }
    }

    private async Task<Outcome> ExchangeAsync(GrantSnapshot initial, IRefreshLease lease, CancellationToken ct)
    {
        if (lease.IsTakeover)
        {
            using var takeover = PortalTelemetry.Begin(Operation.RefreshTakeover, backend: backend);
            takeover?.Complete(lease.RotationUncertain ? Outcome.Uncertain : Outcome.Success);
        }
        var (result, tokens) = lease.RotationUncertain ? (RefreshStatus.Uncertain, null) :
            await provider.RefreshAsync(portal, backend, initial, lease, ct);
        return result switch
        {
            RefreshStatus.Success when await lease.CommitAsync(tokens!, ct) => Outcome.Success,
            RefreshStatus.InvalidGrant when await lease.RevokeAsync(ct) => Outcome.InvalidGrant,
            RefreshStatus.Uncertain when await lease.RevokeAsync(ct) => Outcome.Uncertain,
            RefreshStatus.Unavailable when await lease.ReleaseAsync(ct) => Outcome.Unavailable,
            _ => Outcome.Stale
        };
    }
}
