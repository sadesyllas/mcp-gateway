namespace MCPKoskino.Core;

/// <summary>Startup bindings shared by replicas of one drained configuration revision.</summary>
public interface IMappingRevisions
{
    /// <summary>Stable while this portal assignment and its policy remain continuously configured.</summary>
    Guid Assignment(string portal, string backend);

    /// <summary>Bind a multi-step interaction to the portal's ordered assignments.</summary>
    string Portal(string portal);
}
