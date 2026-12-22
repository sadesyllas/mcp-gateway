using System.Collections.Immutable;

namespace MCPGateway.Configuration;

/// <summary>A portal assignment with its effective tool prefix (Code) and filters. Id identifies the trusted backend.</summary>
public sealed record BackendDefinition(string Id, string Code, Uri Endpoint, bool AllowPrivate,
    BackendAuthentication Auth, BackendDefinition.Settings Options)
{
    /// <summary>Optional trusted recipients of tool data. Applies to every mapping of this backend.</summary>
    public HookEndpoints? Hooks { get; init; }

    /// <summary>At least one HTTPS stage is configured. Neither receives backend credentials.</summary>
    public sealed record HookEndpoints(Uri? Before, Uri? After);

    /// <summary>Explicit mapping policy. A missing policy fixes the configured connection.</summary>
    public ConnectionChoice? Choice { get; init; }

    /// <summary>Backend-wide creation cap per delegated owner across portals.</summary>
    public int? MaxUserConnections { get; init; }

    /// <summary>Exact OAuth connection name. Header assignments cannot override it.</summary>
    public string Connection { get; init; } = "default";

    /// <summary>Check the composed name and effective tool policy before discovery or dispatch.</summary>
    public bool Permits(string name) =>
        ValidName(name) && (Options.AllowAll || Options.Allow.Contains(name)) && !Options.Deny.Contains(name);

    private bool ValidName(string name) =>
        name.Length > 0 && name.Length + Code.Length + 2 <= 128 &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    /// <summary>Canonical original names for consent and policy binding.
    /// These are exclusions with AllowAll and permitted names otherwise.</summary>
    public IEnumerable<string> PolicyNames() =>
        (Options.AllowAll ? Options.Deny : Options.Allow.Except(Options.Deny)).Where(ValidName).Order(StringComparer.Ordinal);

    /// <summary>Effective limits and exact original tool names after replacing list overrides.</summary>
    public sealed record Settings(TimeSpan MaxSessionTime, TimeSpan StorageTtl, TimeSpan Timeout,
        int MaxPages, int MaxBytes, int MaxTools, int MaxContinuationRounds, int MaxRequestedInputs,
        bool AllowAll, ImmutableArray<string> Allow, ImmutableArray<string> Deny);
}
