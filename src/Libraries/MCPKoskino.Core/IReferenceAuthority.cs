namespace MCPKoskino.Core;

/// <summary>Verified proxy session for rechecking revocation immediately before backend dispatch.</summary>
public interface IReferenceAuthority
{
    /// <summary>Internal session binding. Never expose in client messages or telemetry.</summary>
    string AuthorizationId { get; }

    /// <summary>Read current token and authorization status from the primary, bypassing request caches.</summary>
    Task<bool> IsCurrentAsync(CancellationToken ct);
}
