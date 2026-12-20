namespace MCPGateway.Core;

/// <summary>Share a protected registration across portals and replicas.</summary>
public interface IBackendRegistrationStore
{
    /// <summary>Read the current registration. A missing or unfinished registration cannot authorize use.</summary>
    Task<BackendRegistration?> ReadAsync(string key, CancellationToken ct);

    /// <summary>Only a fresh connection can register or supersede an incompatible binding.
    /// Fence against the generation seen before metadata discovery. No locks span provider HTTP.</summary>
    Task<BackendRegistration> GetOrRegisterAsync(string key, string binding, Guid? observed,
        Func<CancellationToken, Task<string>> register, CancellationToken ct);
}
