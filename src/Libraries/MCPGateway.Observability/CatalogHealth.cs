using System.Collections.Concurrent;
using MCPGateway.Configuration;

namespace MCPGateway.Observability;

/// <summary>Replica-local discovery health for the connections page. One timestamp per configured portal.</summary>
public sealed class CatalogHealth(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, long> failures = new();

    /// <summary>Record an operational discovery failure, excluding cancellation and authorization refusals.</summary>
    public void Failed(PortalDefinition portal) => failures[portal.Id] = time.GetTimestamp();

    /// <summary>Does this replica have recent evidence of degraded discovery on this portal?</summary>
    public bool IsDegraded(PortalDefinition portal) =>
        failures.TryGetValue(portal.Id, out var stamp) && time.GetElapsedTime(stamp) < TimeSpan.FromMinutes(2);
}
