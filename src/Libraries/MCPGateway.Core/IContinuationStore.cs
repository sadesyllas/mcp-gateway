namespace MCPGateway.Core;

/// <summary>Short-lived, protected tool interactions shared by portal replicas.</summary>
public interface IContinuationStore
{
    /// <summary>Identify the assignment and optional interactive session revision for offline cleanup.</summary>
    static string Owner(Guid assignment, string? session = null) =>
        assignment.ToString("N") + (session == null ? "" : "." + session);

    /// <summary>Return an opaque handle bound to the authorized call. Never persist the handle itself.
    /// The revision identifies its owner for retirement independently of encrypted request data.</summary>
    Task<string> SaveAsync(string binding, byte[] payload, DateTimeOffset expires, CancellationToken ct, string? revision = null);

    /// <summary>Return the payload once. Reject expired, unbound, modified or already consumed handles.</summary>
    Task<byte[]> TakeAsync(string binding, string handle, CancellationToken ct);
}
