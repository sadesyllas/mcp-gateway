using System.Collections.Immutable;
using System.Text.Json;

namespace MCPGateway.Configuration;

// Resolve only defined identity positions. A sentinel in a rule is bound independently
// for each portal. Guid.Empty can never be provided by configuration.
internal sealed class Identities
{
    internal const string Applications = "applications";
    private readonly Dictionary<string, (string Kind, Guid Value)> aliases = [];

    internal Identities(Field root)
    {
        if (root.Missing)
            return;
        root.Object("tenants", Applications, "groups");
        foreach (var group in root.Element.EnumerateObject())
        {
            var field = root[group.Name];
            if (group.Value.ValueKind != JsonValueKind.Object)
                throw field.Error();
            foreach (var pair in group.Value.EnumerateObject())
            {
                var value = new Field(pair.Value, field.Path);
                string name;
                try
                {
                    name = pair.Name;
                }
                catch (InvalidOperationException)
                {
                    throw field.Error("invalid alias");
                }
                if (name == "proxy" || !Field.IsId(name) ||
                    !aliases.TryAdd("$" + name, (group.Name, value.GuidValue())))
                    throw field.Error("invalid, reserved or ambiguous alias");
            }
        }
    }

    internal Guid Resolve(Field item, string kind = Applications) => Resolve(item, item.Token(), kind);

    internal Guid Resolve(Field field, string token, string kind)
    {
        if (!token.StartsWith('$'))
            return Field.GuidValue(token, field);
        return aliases.TryGetValue(token, out var alias) && alias.Kind == kind
            ? alias.Value : throw field.Error("unknown or mistyped alias");
    }

    internal string Scope(Field field)
    {
        var scope = field.Token();
        if (!scope.Contains('$'))
            return scope;
        if (scope.StartsWith("api://$", StringComparison.Ordinal) && scope.IndexOf('/', 6) is var index &&
            index > 7 && index < scope.Length - 1 && !scope[index..].Contains('$'))
            return "api://" + Resolve(field, scope[6..index], Applications) + scope[index..];
        throw field.Error("expected an application alias in an API scope");
    }

    internal Uri Issuer(Field field)
    {
        const string prefix = "https://login.microsoftonline.com/";
        const string suffix = "/v2.0";
        var value = field.Token();
        if (value.StartsWith(prefix + "$", StringComparison.Ordinal) && value.EndsWith(suffix, StringComparison.Ordinal))
        {
            var tenant = Resolve(field, value[prefix.Length..^suffix.Length], "tenants");
            field = new(JsonSerializer.SerializeToElement(prefix + tenant + suffix), field.Path);
        }
        return Destination.Https(field);
    }

    internal AccessPolicy.Alternative Rule(Field rule, string id)
    {
        rule.Object("kind", "tenants", "audiences", "clientIds", "requiredScopes", "anyRole", "anyGroup");
        var application = rule["kind"].Token() switch
        {
            "delegated" => false,
            "workload" => true,
            _ => throw rule["kind"].Error()
        };
        if (application && !rule["requiredScopes"].Missing)
            throw rule["requiredScopes"].Error("workloads cannot require delegated scopes");
        var callers = rule["clientIds"].List(f => !application && f.Token() == "$proxy" ? Guid.Empty : Resolve(f), optional: true);
        return new(application, rule["tenants"].List(f => Resolve(f, "tenants")),
            rule["audiences"].List(f => Resolve(f), optional: true), callers,
            rule["requiredScopes"].List(f => f.IdentifierWithDots(), optional: application),
            rule["anyRole"].List(f => f.Token().StartsWith('$') ? throw f.Error("roles cannot reference aliases") : f.Token(), optional: !application),
            rule["anyGroup"].List(f => Resolve(f, "groups"), optional: true));
    }

    internal static AccessPolicy Bind(Field references, Dictionary<string, AccessPolicy.Alternative> policies,
        ImmutableArray<Guid> audiences, Guid? proxy)
    {
        var ids = references.List(f => f.Identifier());
        var rules = references.List(item =>
        {
            var rule = ConfigurationLoader.Resolve(policies, item);
            if (rule.Audiences.Any(a => !audiences.Contains(a)))
                throw item.Error("audience filter exceeds trusted registrations");
            if (rule.IsApplication || !rule.ClientIds.IsEmpty && !rule.ClientIds.Contains(Guid.Empty))
                return rule;
            if (proxy == null)
                throw item.Error("delegated caller IDs required without portal OAuth");
            ImmutableArray<Guid> clients = rule.ClientIds.IsEmpty ? [proxy.Value] :
                [.. rule.ClientIds.Select(c => c == Guid.Empty ? proxy.Value : c)];
            if (clients.Distinct().Count() != clients.Length)
                throw item.Error("duplicate caller");
            return rule with { ClientIds = clients };
        });
        return new(ids[0], rules);
    }
}
