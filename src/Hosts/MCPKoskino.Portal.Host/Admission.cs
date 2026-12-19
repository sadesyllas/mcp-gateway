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

    private readonly PartitionedRateLimiter<string> interactive = PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<string, string>(id => Concurrent(id, 32)),
        PartitionedRateLimiter.Create<string, int>(_ => Concurrent(0, 64)));

    private readonly record struct Principal(string Portal, CallerContext.Principal Identity);
    private readonly PartitionedRateLimiter<Principal> callers = PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<Principal, Principal>(key => Starts(key, 200)),
        PartitionedRateLimiter.Create<Principal, Principal>(key => Concurrent(key, 8)));

    internal async Task AdmitAsync(HttpContext http, RequestDelegate next)
    {
        if (http.Features.Get<PortalDefinition>() is not { } portal)
        {
            await next(http);
            return;
        }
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
        using var request = requests.AttemptAcquire(portal.Id);
        if (!request.IsAcquired)
        {
            Reject(http);
            return;
        }
        using var database = OAuthEndpoints.RequiresStore(http) ? interactive.AttemptAcquire(portal.Id) : null;
        if (database is { IsAcquired: false })
        {
            Reject(http);
            return;
        }
        // Abort even if an upload or response write does not observe cooperative cancellation.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var abort = deadline.Token.UnsafeRegister(static context => ((HttpContext)context!).Abort(), http);
        await next(http);
    }

    internal async Task AuthorizedAsync(HttpContext http, RequestDelegate next)
    {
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
        callers.Dispose();
        interactive.Dispose();
        requests.Dispose();
    }
}
