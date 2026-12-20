namespace MCPGateway.Core;

/// <summary>Open a grant only after portal authorization. Reject workloads and unassigned or non-OAuth backends.</summary>
public interface IGrantStore
{
    /// <summary>Bind every subsequent operation to the verified principal, client and configured destination.</summary>
    IBackendGrant Open(string portalId, string backendId, CallerContext caller, string connection = "default");
}
