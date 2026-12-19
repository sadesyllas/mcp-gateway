using System.Collections.Immutable;

namespace MCPKoskino.Configuration;

/// <summary>Resolved backend settings. A shared definition does not imply a shared grant.</summary>
public sealed record BackendDefinition(string Id, string Code, Uri Endpoint, bool AllowPrivate,
    BackendAuthentication Auth, BackendDefinition.Settings Options)
{
    /// <summary>Effective limits and exact original tool names after replacing list overrides.</summary>
    public sealed record Settings(TimeSpan MaxSessionTime, TimeSpan StorageTtl, TimeSpan Timeout,
        int MaxPages, int MaxBytes, int MaxTools, int MaxContinuationRounds, int MaxRequestedInputs,
        bool AllowAll, ImmutableArray<string> Allow, ImmutableArray<string> Deny);
}
