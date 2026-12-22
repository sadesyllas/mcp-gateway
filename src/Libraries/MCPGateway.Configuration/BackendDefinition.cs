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

    /// <summary>Derived public prefix, without the delimiter. A choice has a prefix only after selection.</summary>
    public string Prefix => PrefixFor(Connection);

    /// <summary>Entire public prefix for one concrete selectable name.</summary>
    public string PrefixFor(string name) => name == "default" || name.StartsWith(':') ? Code : name + "_" + Code;

    internal bool ValidConnection(string name) => ConnectionChoice.ValidName(name) && PrefixFor(name).Length <= 125;

    // Collision checks fold the whole prefix. Dispatch and the special
    // "default" name remain ordinal, including when a code has underscores.
    internal bool Reserves(string prefix)
    {
        if (Choice == null)
            return Prefix.Equals(prefix, StringComparison.OrdinalIgnoreCase);
        if (!Choice.Names.IsEmpty)
            return Choice.Names.Any(name => PrefixFor(name).Equals(prefix, StringComparison.OrdinalIgnoreCase));
        return prefix.Equals(Code, StringComparison.OrdinalIgnoreCase) ||
            prefix.EndsWith("_" + Code, StringComparison.OrdinalIgnoreCase) &&
            ValidConnection(prefix[..^(Code.Length + 1)]);
    }

    internal string? ChoiceName(string prefix)
    {
        if (Choice == null)
            return null;
        var name = prefix == Code ? "default" : prefix.EndsWith("_" + Code, StringComparison.Ordinal)
            ? prefix[..^(Code.Length + 1)] : "";
        return ValidConnection(name) && Choice.Permits(name) && PrefixFor(name) == prefix ? name : null;
    }

    /// <summary>Check the composed name and both sets of patterns before discovery or dispatch.</summary>
    public bool Permits(string name) =>
        ValidName(name) && (Options.AllowAll || Matches(Options.Allow, name)) &&
        (Options.MappingAllow == null || Matches(Options.MappingAllow.Value, name)) && !Matches(Options.Deny, name);

    private bool ValidName(string name) =>
        name.Length > 0 && name.Length + Prefix.Length + 2 <= 128 &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    // Greedy whole-name matching without a regex engine or exponential backtracking.
    private static bool Matches(ImmutableArray<string> patterns, string name)
    {
        foreach (var pattern in patterns)
        {
            var star = -1;
            var resume = 0;
            var i = 0;
            var j = 0;
            while (i < name.Length)
            {
                if (j < pattern.Length && (pattern[j] == '?' || pattern[j] == name[i]))
                {
                    i++;
                    j++;
                }
                else if (j < pattern.Length && pattern[j] == '*')
                {
                    star = j++;
                    resume = i;
                }
                else if (star >= 0)
                {
                    j = star + 1;
                    i = ++resume;
                }
                else
                    break;
            }
            if (i == name.Length && pattern.AsSpan(j).Trim('*').IsEmpty)
                return true;
        }
        return false;
    }

    private static bool Wildcard(string pattern) => pattern.IndexOfAny(['*', '?']) >= 0;

    // Reduce finite intersections to their exact names for stable consent and publication.
    internal BackendDefinition Restrict(ImmutableArray<string> allow, ImmutableArray<string> deny)
    {
        var settings = Options;
        if (!deny.IsDefault)
            settings = settings with { Deny = [.. settings.Deny.Union(deny)] };
        if (!allow.IsDefault && !allow.Contains("*"))
            settings = settings.AllowAll ? settings with { AllowAll = false, Allow = allow } :
                !allow.Any(Wildcard) ? settings with { Allow = [.. allow.Where(n => Matches(settings.Allow, n))] } :
                !settings.Allow.Any(Wildcard) ? settings with { Allow = [.. settings.Allow.Where(n => Matches(allow, n))] } :
                settings with { MappingAllow = allow };
        return this with { Options = settings };
    }

    /// <summary>Pattern intersections must be displayed and bound as separate constraints.</summary>
    public bool HasPatterns => !Options.AllowAll && Options.Allow.Any(Wildcard);

    /// <summary>Canonical policy binding. Literal names never start with a constraint marker.</summary>
    public IEnumerable<string> PolicyNames()
    {
        if (HasPatterns)
            return Options.Allow.Select(p => "+" + p).Concat((Options.MappingAllow ?? []).Select(p => "&" + p))
                .Concat(Options.Deny.Select(p => "-" + p)).Order(StringComparer.Ordinal);
        return (Options.AllowAll ? Options.Deny.Where(p => Wildcard(p) || ValidName(p)) : Options.Allow.Where(Permits))
            .Order(StringComparer.Ordinal);
    }

    /// <summary>Effective limits and exact original tool names after replacing list overrides.</summary>
    public sealed record Settings(TimeSpan MaxSessionTime, TimeSpan StorageTtl, TimeSpan Timeout,
        int MaxPages, int MaxBytes, int MaxTools, int MaxContinuationRounds, int MaxRequestedInputs,
        bool AllowAll, ImmutableArray<string> Allow, ImmutableArray<string> Deny)
    {
        /// <summary>Additional allow patterns where neither set is finite.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ImmutableArray<string>? MappingAllow { get; internal init; }
    }
}
