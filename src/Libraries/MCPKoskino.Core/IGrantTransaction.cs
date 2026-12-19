using System.Collections.Immutable;

namespace MCPKoskino.Core;

/// <summary>A consumed backend login. Keep the handle and verifier server-side.</summary>
public interface IGrantTransaction
{
    /// <summary>Read only for the bound provider exchange.</summary>
    string Verifier();

    /// <summary>Retire this receipt after denial or a failed exchange without changing any grant.</summary>
    Task AbandonAsync(CancellationToken ct);

    /// <summary>Commit once if still live. Replaces all former approvals, approving just the initiating client.</summary>
    Task<bool> CommitAsync(BackendTokens tokens, ImmutableArray<string> grantedScopes, string? account, CancellationToken ct);
}
