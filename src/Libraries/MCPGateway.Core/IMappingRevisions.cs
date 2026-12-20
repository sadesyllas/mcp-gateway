namespace MCPGateway.Core;

/// <summary>Startup bindings shared by replicas of one drained configuration revision.</summary>
public interface IMappingRevisions
{
    /// <summary>Publication generation for fencing work started under older deployments.</summary>
    Guid Generation { get; }

    /// <summary>Stable while this portal assignment and its policy remain continuously configured.</summary>
    Guid Assignment(string portal, string backend, string connection);

    /// <summary>Opaque, continuous ownership of one registered client on one portal.</summary>
    string Session(string portal, string client);

    /// <summary>Check the subject of a new or continuously trusted pre-upgrade session.</summary>
    bool Owns(string portal, string client, string subject);

    /// <summary>Bind a multi-step interaction to the portal's ordered assignments.</summary>
    string Portal(string portal);
}
