namespace MCPGateway.Core;

/// <summary>Grant storage is unavailable or a record could not be authenticated. Never fall back to another grant.</summary>
public sealed class GrantStoreException() : Exception("Backend grant storage unavailable.");
