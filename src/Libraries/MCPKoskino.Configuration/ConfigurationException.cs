namespace MCPKoskino.Configuration;

/// <summary>A bounded diagnostic containing only known field paths, indices and fixed messages.</summary>
public sealed class ConfigurationException : Exception
{
    internal ConfigurationException(string location, string problem) : base($"{location}: {problem}") { }
}
