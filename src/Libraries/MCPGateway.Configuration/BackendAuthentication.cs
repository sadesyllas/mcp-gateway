using System.Collections.Immutable;

namespace MCPGateway.Configuration;

/// <summary>Mutually exclusive credential sources bound to a single backend endpoint.</summary>
public abstract record BackendAuthentication
{
    private BackendAuthentication() { }

    /// <summary>Validate the final outbound field, including any prefix, under the same limit as mounted values.</summary>
    public static bool IsHeaderValue(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 8192 && value.All(c => c is >= ' ' and <= '~');

    /// <summary>Client metadata uses a URL as the client ID. Dynamic registration starts without credentials.</summary>
    public sealed record OAuth(Uri Issuer, string Registration, ImmutableArray<string> Scopes,
        string? ClientId, ProtectedValue? ClientSecret) : BackendAuthentication
    {
        /// <summary>Issuer is the trust origin. Bind the exact discovered issuer at registration.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool DiscoverIssuer { get; internal init; }
    }

    /// <summary>Only the configured fields are sent. Mappings require explicit relay opt-in.</summary>
    public sealed record Headers(ImmutableArray<FixedHeader> Fixed, ImmutableArray<Mapping> Mappings) : BackendAuthentication;

    /// <summary>A literal application header or a value loaded from the secret mount.</summary>
    public sealed record FixedHeader(string Name, ProtectedValue Value);

    /// <summary>One opaque source value for a dedicated destination header, optionally prefixed.</summary>
    public sealed record Mapping(string From, string To, string Prefix, bool Required);

    /// <summary>Prevent accidental disclosure through record formatting or default JSON serialization.</summary>
    public sealed class ProtectedValue(string value)
    {
        /// <summary>Read only when constructing a request to the bound recipient.</summary>
        public string Reveal() => value;

        public override string ToString() => "[redacted]";
    }
}
