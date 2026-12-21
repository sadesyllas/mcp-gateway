namespace MCPGateway.Core;

/// <summary>Open a grant only after portal authorization. Reject workloads and unassigned or non-OAuth backends.</summary>
public interface IGrantStore
{
    /// <summary>Bind every subsequent operation to the verified principal, client and configured destination.</summary>
    IBackendGrant Open(string portalId, string backendId, CallerContext caller, string connection = "default",
        ConnectionChoices.Preference? preference = null);

    /// <summary>List one selectable assignment for a verified owner. Never returns credentials.</summary>
    Task<ConnectionChoices> ChoicesAsync(string portalId, string backendId, CallerContext caller, string mapping, CancellationToken ct);
}
