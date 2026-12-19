using Microsoft.AspNetCore.Http.Features;
using System.Threading.RateLimiting;
using MCPKoskino.Configuration;
using MCPKoskino.Core;
using MCPKoskino.OAuth;
using MCPKoskino.Observability;

namespace MCPKoskino.Portal.Host;

// Partition only by configured IDs and verified identities. The framework retires idle partitions.
// AttemptAcquire never queues or waits, including during shutdown and database outages.
internal sealed class Admission(IHostApplicationLifetime lifetime) : IDisposable
{
    internal const int BodyLimit = 1024 * 1024;
    private static RateLimitPartition<TKey> Concurrent<TKey>(TKey key, int limit) where TKey : notnull =>
        RateLimitPartition.GetConcurrencyLimiter(key, _ => new() { PermitLimit = limit, QueueLimit = 0 });

    private static RateLimitPartition<TKey> Starts<TKey>(TKey key, int limit) where TKey : notnull =>
        RateLimitPartition.GetFixedWindowLimiter(key, _ => new()
        {
            PermitLimit = limit,
            Window = TimeSpan.FromSeconds(1),
            QueueLimit = 0
        });

    private readonly PartitionedRateLimiter<string> requests = PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<string, string>(id => Starts(id, 2400)),
        PartitionedRateLimiter.Create<string, string>(id => Concurrent(id, 64)),
        PartitionedRateLimiter.Create<string, int>(_ => Concurrent(0, 128)));

    private static PartitionedRateLimiter<string> Limits(int perPortal, int total) =>
        PartitionedRateLimiter.CreateChained(
            PartitionedRateLimiter.Create<string, string>(id => Concurrent(id, perPortal)),
            PartitionedRateLimiter.Create<string, int>(_ => Concurrent(0, total)));

    private readonly PartitionedRateLimiter<string> sharedReturns = Limits(8, 8);
    private readonly PartitionedRateLimiter<string> store = Limits(32, 64);
    private readonly PartitionedRateLimiter<string> interactive = Limits(16, 32);
    private readonly PartitionedRateLimiter<string> decisions = Limits(4, 8);
    private readonly PartitionedRateLimiter<string> management = Limits(4, 8);
    private readonly PartitionedRateLimiter<string> direct = Limits(32, 64);

    private sealed record Authenticating(RateLimitLease Lease);

    private static void ReleaseAuthentication(HttpContext http)
    {
        if (http.Features.Get<Authenticating>() is { } pending)
        {
            http.Features.Set<Authenticating>(null);
            pending.Lease.Dispose();
        }
    }

    private readonly record struct Principal(string Portal, CallerContext.Principal Identity);
    private readonly PartitionedRateLimiter<Principal> callers = PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<Principal, Principal>(key => Starts(key, 200)),
        PartitionedRateLimiter.Create<Principal, Principal>(key => Concurrent(key, 8)));

    internal async Task AdmitAsync(HttpContext http, RequestDelegate next)
    {
        var shared = http.Features.Get<PortalDefinition>() == null && ProviderHandoff.IsRoute(http.Request);
        if (!shared && http.Features.Get<PortalDefinition>() == null)
        {
            await next(http);
            return;
        }
        var route = OAuthEndpoints.PrepareRoute(http);
        if (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        if (http.Request.ContentLength > BodyLimit)
        {
            http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }
        // Abort even if an upload or response write does not observe cooperative cancellation.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var abort = deadline.Token.UnsafeRegister(static context => ((HttpContext)context!).Abort(), http);
        if (shared)
        {
            using var routing = sharedReturns.AttemptAcquire("return");
            if (!routing.IsAcquired)
            {
                Reject(http);
                return;
            }
            try
            {
                using var decision = PortalTelemetry.Begin(Operation.Routing);
                var graph = http.RequestServices.GetRequiredService<PortalConfiguration>();
                if (graph.CallbackAuthority == null ||
                    !await http.RequestServices.GetRequiredService<ProviderHandoff>().ResolveAsync(http, graph))
                {
                    http.Response.StatusCode = StatusCodes.Status400BadRequest;
                    decision?.Complete(http.Response.StatusCode);
                    return;
                }
                decision?.Routed(http.Features.GetRequiredFeature<PortalDefinition>());
                decision?.Complete(StatusCodes.Status200OK);
            }
            catch (Exception ex) when (OAuthStore.IsUnavailable(ex) || ex is InvalidOperationException)
            {
                OAuthEndpoints.Unavailable(http.Response);
                return;
            }
        }
        var portal = http.Features.GetRequiredFeature<PortalDefinition>();
        using var request = requests.AttemptAcquire(portal.Id);
        if (!request.IsAcquired)
        {
            Reject(http);
            return;
        }
        // Use the authentication scheme selector itself. A browser route always goes
        // through its own gate even if an untrusted request also presents a bearer.
        var browser = route is not (null or Operation.Discovery);
        var reference = ReferenceBearer.Select(http) != null;
        using var database = browser || reference ? store.AttemptAcquire(portal.Id) : null;
        using var login = browser ? interactive.AttemptAcquire(portal.Id) : null;
        // A wizard step can touch more than one backend. Reserve before consuming
        // state and through the next page, including any grant reads it performs.
        // Even with 16 MCP operations and four eligibility probes stalled on one
        // backend, at most eight more store slots per portal can stall with them.
        using var wizard = browser && BackendWizard.Enabled(portal) ? route switch
        {
            Operation.Link => decisions.AttemptAcquire(portal.Id),
            Operation.Callback when OAuthEndpoints.IsBackendReturn(http.Request) => decisions.AttemptAcquire(portal.Id),
            Operation.Callback or Operation.Connections => management.AttemptAcquire(portal.Id),
            _ => null
        } : null;
        if (database is { IsAcquired: false } || login is { IsAcquired: false } || wizard is { IsAcquired: false })
        {
            Reject(http);
            return;
        }
        if (route == null && !reference)
        {
            var validation = direct.AttemptAcquire(portal.Id);
            if (!validation.IsAcquired)
            {
                validation.Dispose();
                Reject(http);
                return;
            }
            http.Features.Set(new Authenticating(validation));
        }
        try
        {
            await next(http);
        }
        finally
        {
            ReleaseAuthentication(http);
        }
    }

    internal async Task AuthorizedAsync(HttpContext http, RequestDelegate next)
    {
        ReleaseAuthentication(http);
        using var lease = http.Features.Get<CallerContext>() is { } caller &&
            http.Features.Get<PortalDefinition>() is { } portal
            ? callers.AttemptAcquire(new(portal.Id, caller.Identity)) : null;
        if (lease is { IsAcquired: false })
            Reject(http);
        else
            await next(http);
    }

    private static void Reject(HttpContext http)
    {
        using var admission = PortalTelemetry.Begin(Operation.Admission);
        admission?.Complete(Outcome.RateLimited);
        http.Response.Headers.RetryAfter = "1";
        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
    }

    public void Dispose()
    {
        sharedReturns.Dispose();
        callers.Dispose();
        direct.Dispose();
        management.Dispose();
        decisions.Dispose();
        interactive.Dispose();
        store.Dispose();
        requests.Dispose();
    }
}
