namespace MCPGateway.Core;

/// <summary>Stable product identity across deployments, independent of the portal hostname.</summary>
public static class Product
{
    /// <summary>The public system name shared by hosts and protocol adapters.</summary>
    public static string Name => nameof(MCPGateway);
}
