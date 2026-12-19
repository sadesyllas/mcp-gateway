namespace MCPKoskino.Core;

/// <summary>Share one protected public registration per trusted provider and callback binding.</summary>
public interface IBackendRegistrationStore
{
    /// <summary>Refresh requires an existing bound registration. Never register another client.</summary>
    Task<string> ReadAsync(string binding, CancellationToken ct);

    /// <summary>
    /// Reuse a client ID or exclusively register it, without holding database locks during HTTP.
    /// A concurrent registration in progress or lost claim fails closed.
    /// </summary>
    Task<string> GetOrRegisterAsync(string binding, Func<CancellationToken, Task<string>> register, CancellationToken ct);
}
