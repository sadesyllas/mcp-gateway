namespace MCPGateway.Core;

/// <summary>Short-lived, protected tool interactions shared by portal replicas.</summary>
public interface IContinuationStore
{
    /// <summary>Return an opaque handle bound to the authorized call. Never persist the handle itself.</summary>
    Task<string> SaveAsync(string binding, byte[] payload, DateTimeOffset expires, CancellationToken ct, string? revision = null);

    /// <summary>Return the payload once. Reject expired, unbound, modified or already consumed handles.</summary>
    Task<byte[]> TakeAsync(string binding, string handle, CancellationToken ct);
}
