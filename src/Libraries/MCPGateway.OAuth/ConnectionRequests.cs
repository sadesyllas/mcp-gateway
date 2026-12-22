using System.Security.Cryptography;
using System.Threading.RateLimiting;
using MCPGateway.Configuration;
using MCPGateway.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace MCPGateway.OAuth;

/// <summary>Offers an optional handoff to the browser. Recording a request grants no permissions.</summary>
public static class ConnectionRequests
{
    /// <summary>Server guidance for an authorized human caller. Workloads never enter the wizard.</summary>
    public static string? Instructions(HttpContext http)
    {
        if (http.Features.Get<CallerContext>()?.InteractivePrincipal is null)
            return null;
        var portal = http.Features.GetRequiredFeature<PortalDefinition>();
        return portal.OAuth is null
            ? "Browser connections require an operator to enable interactive authorization on this portal."
            : !BackendWizard.Enabled(portal) ? $"Portal sessions and sign-out at {portal.Origin}connections."
            : $"Manage connections at {portal.Origin}connections and then list tools again.";
    }

    /// <summary>Remember only verified direct delegated clients on discovery and listing.
    /// A failed optional write must not make direct JWT access depend on PostgreSQL.</summary>
    public static async Task RecordAsync(HttpContext http, CancellationToken ct)
    {
        if (http.Features.Get<CallerContext>() is not { InteractivePrincipal: not null, OAuthClientId: null } caller ||
            http.Features.Get<PortalDefinition>() is not { OAuth: not null } portal || !BackendWizard.Enabled(portal))
            return;
        using var lease = http.RequestServices.GetRequiredKeyedService<ConcurrencyLimiter>(typeof(ConnectionRequests)).AttemptAcquire();
        if (!lease.IsAcquired)
        {
            using var store = Observability.PortalTelemetry.Begin(Observability.Operation.Store);
            store?.Complete(Observability.Outcome.RateLimited);
            return;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            await http.RequestServices.GetRequiredService<DirectRequests>().RememberAsync(portal, caller, timeout.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            (OAuthStore.IsUnavailable(ex) || ex is CryptographicException or InvalidOperationException))
        {
            // Unavailable storage cannot create or confirm a request. A later list can retry.
        }
    }
}
