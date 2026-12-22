using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using static MCPGateway.Configuration.Quantities;

namespace MCPGateway.Configuration;

/// <summary>Reads version 1 JSON and mounted secret files into a validated startup snapshot.</summary>
public static partial class ConfigurationLoader
{
    /// <summary>Validate the host ingress list and pruning age separately from the graph.</summary>
    public static (FrozenSet<string> Proxies, TimeSpan Retention) Host(string[] proxies, string minimumPruningAge)
    {
        var addresses = new Field(JsonSerializer.SerializeToElement(proxies), "TrustedProxies");
        var age = new Field(JsonSerializer.SerializeToElement(minimumPruningAge), "OpenIddict.MinimumPruningAge");
        return (addresses.List(ProxyAddress, allowEmpty: true).ToFrozenSet(), Duration(age, default));
    }

    /// <summary>Loads the whole graph or throws a sanitized <see cref="ConfigurationException"/>. No files are watched.</summary>
    public static PortalConfiguration Load(string directory, string secretDirectory, string[]? trustedProxies = null,
        string minimumPruningAge = "14d")
    {
        var (proxies, retention) = Host(trustedProxies ?? [], minimumPruningAge);
        var defaults = Document(Path.Combine(directory, "defaults.json"), "defaults");
        var documents = new Dictionary<string, JsonElement> { ["defaults"] = defaults.Element };
        defaults.Object("version", "callbackOrigin", "limits", "backendSession", "continuations", "tools");
        var version = defaults["version"];
        if (version.Element.ValueKind != JsonValueKind.Number || !version.Element.TryGetInt32(out var number) || number != 1)
            throw version.Error("expected version 1");
        _ = Settings(defaults, defaults);
        var names = Path.Combine(directory, "identities.json");
        var aliases = File.Exists(names) ? Document(names, "identities") : default;
        var identities = new Identities(aliases);
        if (!aliases.Missing)
            documents.Add("identities", aliases.Element);
        var credentials = new AuthenticationReader(secretDirectory, identities);
        _ = Definitions<object>(directory, "hooks", documents, (root, _) => throw root.Error("named hooks are not supported"));
        var profiles = Definitions(directory, "auth", documents, credentials.Profile);
        var entra = Definitions(directory, "entra", documents, (root, _) => InteractiveAuthorization.Read(root, credentials, identities));
        var clients = Definitions(directory, "clients", documents, InteractiveAuthorization.ReadClient);
        var policies = Definitions(directory, "policies", documents, identities.Rule);
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var backends = Definitions(directory, "backends", documents, (root, id) =>
        {
            root.Object("code", "endpoint", "allowPrivate", "auth", "limits", "backendSession", "continuations", "tools", "maxUserConnections", "hooks");
            var code = root["code"].Missing ? id : ToolCode(root["code"]);
            if (!codes.Add(code))
                throw root["code"].Error("ambiguous tool code");
            var allowPrivate = !root["allowPrivate"].Missing && root["allowPrivate"].Boolean();
            var endpoint = Destination.Https(root["endpoint"], allowPrivate: allowPrivate);
            var auth = credentials.Read(root["auth"], endpoint, profiles);
            var limit = root["maxUserConnections"];
            if (!limit.Missing && auth is not BackendAuthentication.OAuth)
                throw limit.Error("only interactive OAuth backends support creation");
            return new BackendDefinition(id, code, endpoint, allowPrivate, auth, Settings(root, defaults))
            {
                Hooks = ReadHooks(root["hooks"], allowPrivate),
                MaxUserConnections = limit.Missing ? null : Positive(limit)
            };
        });

        var warnings = ImmutableArray.CreateBuilder<string>();
        var lookup = new Dictionary<string, PortalDefinition>(StringComparer.OrdinalIgnoreCase);
        Definitions(directory, "portals", documents, (root, id) =>
        {
            root.Object("hosts", "origin", "entra", "policies", "backends", "oauth", "clients", "directApplications");
            var origin = Destination.Https(root["origin"], origin: true);
            var canonical = Destination.Authority(new(JsonSerializer.SerializeToElement(origin.Authority), root["origin"].Path));
            var extra = root["hosts"].List(Destination.Authority, optional: true, allowEmpty: true);
            var hosts = extra.Contains(canonical) ? extra : extra.Insert(0, canonical);
            var registration = Resolve(entra, root["entra"]);
            var audiences = registration.Audiences;
            var proxy = !root["oauth"].Missing && root["oauth"].Boolean()
                ? registration.Proxy ?? throw root["oauth"].Error("missing Entra proxy") : null;
            var policy = Identities.Bind(root["policies"], policies, audiences, proxy?.ClientId);
            var choices = new HashSet<string>();
            var assigned = new HashSet<(string Backend, string Connection)>();
            var prefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ordered = root["backends"].List(item =>
            {
                var mapping = MapBackend(item, backends);
                if (mapping.Choice != null && (!choices.Add(mapping.Choice.Id) || proxy == null))
                    throw item.Error("choice requires portal OAuth and a unique ID");
                if (!assigned.Add((mapping.Id, mapping.Connection)))
                    throw item.Error("duplicate backend assignment");
                if (mapping.Choice == null && !prefixes.Add(mapping.Prefix))
                    throw item.Error("ambiguous tool prefix");
                return mapping;
            }, allowEmpty: true);
            var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var backend in ordered)
            {
                if (backend.Auth is not BackendAuthentication.Headers { Mappings.Length: > 0 } relay)
                    continue;
                if (relay.Mappings.Any(mapping => !sources.Add(mapping.From)))
                    throw root["backends"].Error("relay source reused across backends");
                warnings.Add($"Warning: {id}/{backend.Id} enables nonstandard relay");
            }

            var portal = new PortalDefinition(id, origin, hosts, audiences, policy, ordered,
                InteractiveAuthorization.Bind(root["clients"], proxy, policy, clients))
            {
                DirectApplications = DirectApplications(root["directApplications"], identities)
            };
            foreach (var host in hosts)
                if (!lookup.TryAdd(host, portal))
                    throw root["hosts"].Error("duplicate authority");
            return portal;
        });
        if (lookup.Count == 0)
            throw new ConfigurationException("portals", "at least one portal is required");
        BindReturns(defaults["callbackOrigin"], lookup);
        var authority = lookup.Values.FirstOrDefault(p => p.EntraReturn != null)?.EntraReturn?.Authority ??
            (defaults["callbackOrigin"].Missing ? null : new Uri(defaults["callbackOrigin"].Token()).Authority);
        return new(proxies, lookup.ToFrozenDictionary(lookup.Comparer), warnings.ToImmutable())
        {
            TrustAllProxies = trustedProxies == null,
            Fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { documents, proxies = trustedProxies == null ? null : proxies.Order(StringComparer.Ordinal), retention }))),
            OpenIddictRetention = retention,
            RegistrationKeys = authority == null ? [] : backends.Values.Where(b => b.Auth is BackendAuthentication.OAuth)
                .Select(b => BackendReturn.Key(authority, b)).ToImmutableArray()
        };
    }

    private static ImmutableDictionary<Guid, string> DirectApplications(Field field, Identities identities)
    {
        if (field.Missing)
            return ImmutableDictionary<Guid, string>.Empty;
        if (field.Element.ValueKind != JsonValueKind.Object)
            throw field.Error("expected an object");

        var labels = ImmutableDictionary.CreateBuilder<Guid, string>();
        foreach (var item in field.Element.EnumerateObject())
        {
            var entry = new Field(item.Value, $"{field.Path}[{labels.Count}]");
            entry.Object("displayName");
            var name = entry["displayName"].Text();
            // ECMAScript whitespace in the JSON schema also includes U+FEFF.
            if (name.All(c => char.IsWhiteSpace(c) || c == '\uFEFF'))
                throw entry["displayName"].Error();
            try
            {
                var id = identities.Resolve(entry, item.Name, Identities.Applications);
                if (!labels.TryAdd(id, name))
                    throw entry.Error("invalid or duplicate application ID");
            }
            catch (InvalidOperationException)
            {
                throw entry.Error("malformed application ID");
            }
        }
        return labels.ToImmutable();
    }

    private static void BindReturns(Field field, Dictionary<string, PortalDefinition> lookup)
    {
        var portals = lookup.Values.Where(p => p.OAuth != null).DistinctBy(p => p.Id).ToArray();
        Uri? origin = null;
        if (!field.Missing)
        {
            origin = Destination.Https(field, origin: true);
            if (origin.HostNameType != UriHostNameType.Dns || origin.Host.Contains('_') ||
                origin.Host.Split('.').Any(label => label.Length is 0 or > 63 || label.StartsWith('-') || label.EndsWith('-')) ||
                origin.Host.Length > 253 || field.Token() != origin.GetLeftPart(UriPartial.Authority) ||
                lookup.TryGetValue(origin.Authority, out var owner) && owner.Origin != origin)
                throw field.Error("expected a canonical HTTPS DNS origin, not an alias");
        }
        else if (portals.Length > 1)
            throw field.Error("required for multiple interactive portals");

        var separate = portals.Select(p => p.EntraTenant).Distinct().Skip(1).Any();
        foreach (var portal in portals)
        {
            var path = origin == null ? "/signin-entra/" + portal.Id :
                separate ? "/signin-entra/" + portal.EntraTenant : "/signin-entra";
            var bound = portal with { EntraReturn = new Uri(origin ?? portal.Origin, path) };
            foreach (var host in bound.Hosts)
                lookup[host] = bound;
        }
    }

    private static string ToolCode(Field field)
    {
        var code = field.Identifier();
        return code.Contains("__", StringComparison.Ordinal) || code.EndsWith('_')
            ? throw field.Error("ambiguous tool code") : code;
    }

    // Resolve once. Each portal sees only its own effective policy while credentials,
    // transport pools and admission limits continue to belong to the trusted ID.
    private static BackendDefinition.HookEndpoints? ReadHooks(Field hooks, bool allowPrivate)
    {
        if (hooks.Missing)
            return null;
        hooks.Object("before", "after");
        if (hooks["before"].Missing && hooks["after"].Missing)
            throw hooks.Error("expected at least one hook endpoint");
        Uri? Endpoint(Field field) => field.Missing ? null : Destination.Https(field, allowPrivate: allowPrivate);
        return new(Endpoint(hooks["before"]), Endpoint(hooks["after"]));
    }

    private static BackendDefinition MapBackend(Field item, Dictionary<string, BackendDefinition> backends)
    {
        item.Object("name", "connection", "tools");
        var backend = Resolve(backends, item["name"]);
        var field = item["connection"];
        if (field.Element.ValueKind == JsonValueKind.Object)
        {
            var choice = ConnectionChoice.Read(field, backend);
            backend = backend with { Choice = choice, Connection = choice.Key };
        }
        else if (!field.Missing)
        {
            if (backend.Auth is not BackendAuthentication.OAuth)
                throw field.Error("only interactive OAuth backends have named connections");
            backend = backend with { Connection = field.Identifier() };
            if (!backend.ValidConnection(backend.Connection))
                throw field.Error("ambiguous or oversized connection prefix");
        }

        var tools = item["tools"];
        if (tools.Missing)
            return backend;
        tools.Object("allow", "deny");
        return backend.Restrict(Patterns(tools["allow"]), Patterns(tools["deny"]));
    }

    private static string ProxyAddress(Field field)
    {
        var literal = field.Token();
        // IPAddress also accepts integer, octal, abbreviated and bracketed socket
        // forms. Require bare addresses and canonical decimal dotted components.
        if (literal.Any(c => c is not ':' and not '.' && !char.IsAsciiHexDigit(c)) ||
            !IPAddress.TryParse(literal, out var address))
            throw field.Error("expected a bare proxy IP address");
        if ((!literal.Contains(':') || literal.Contains('.')) &&
            literal[(literal.LastIndexOf(':') + 1)..] != address.MapToIPv4().ToString())
            throw field.Error("expected dotted decimal IPv4");

        var normalized = address.MapToIPv6();
        if (normalized.Equals(IPAddress.IPv6Any) || normalized.Equals(IPAddress.Any.MapToIPv6()))
            throw field.Error("unspecified proxy address");
        return normalized.ToString();
    }

    internal static T Resolve<T>(Dictionary<string, T> definitions, Field field) =>
        definitions.TryGetValue(field.Identifier(), out var value) ? value : throw field.Error("unresolved reference");

    private static Dictionary<string, T> Definitions<T>(string directory, string kind, Dictionary<string, JsonElement> documents, Func<Field, string, T> read)
    {
        var definitions = new Dictionary<string, T>(StringComparer.Ordinal);
        string[] paths;
        try
        {
            paths = Directory.GetFiles(Path.Combine(directory, kind));
        }
        catch (DirectoryNotFoundException)
        {
            return definitions;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ConfigurationException(kind, "cannot enumerate directory");
        }

        foreach (var path in paths.Order(StringComparer.Ordinal))
        {
            var filename = Path.GetFileName(path);
            if (filename == ".gitkeep")
                continue;
            var id = Path.GetFileNameWithoutExtension(path);
            if (!Field.IsId(id) || filename != id + ".json" || definitions.ContainsKey(id))
                throw new ConfigurationException(kind, "expected unique lowercase kebab-case JSON filenames");
            var root = Document(path, $"{kind}[{definitions.Count}]");
            definitions.Add(id, read(root, id));
            documents.Add(kind + "/" + id, root.Element);
        }
        return definitions;
    }

    private static Field Document(string path, string location)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            var root = new Field(document.RootElement.Clone(), location);
            if (root.Element.ValueKind != JsonValueKind.Object)
                throw root.Error("expected an object");
            return root;
        }
        catch (JsonException ex)
        {
            throw new ConfigurationException(location, $"malformed JSON at line {ex.LineNumber + 1}, byte {ex.BytePositionInLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new ConfigurationException(location, "cannot read JSON");
        }
    }

    private static int Positive(Field field, int maximum = int.MaxValue) =>
        field.Element.ValueKind == JsonValueKind.Number && field.Element.TryGetInt32(out var value) && value > 0 && value <= maximum
            ? value : throw field.Error($"expected an integer between 1 and {maximum}");

    private static ImmutableArray<string> Patterns(Field field) => field.Missing ? default :
        field.List(f =>
        {
            var pattern = f.Token();
            return pattern.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '*' or '?')
                ? pattern : throw f.Error("invalid tool pattern");
        }, allowEmpty: true);

    private static BackendDefinition.Settings Settings(Field root, Field shared)
    {
        foreach (var group in new[] { "limits", "backendSession", "continuations", "tools" })
        {
            if (root[group].Missing)
                continue;
            root[group].Object(group switch
            {
                "limits" => ["operationTimeout", "maxTotalResponseSize", "maxPages", "maxTools"],
                "backendSession" => ["maxDuration", "storageTtl"],
                "continuations" => ["maxRounds", "maxInputs"],
                _ => ["allow", "deny"]
            });
        }
        Field Effective(string group, string key) => root[group][key].Missing ? shared[group][key] : root[group][key];
        int Limit(string group, string key, int fallback, int maximum = int.MaxValue)
        {
            var field = Effective(group, key);
            return field.Missing ? fallback : Positive(field, maximum);
        }

        var cap = Duration(Effective("backendSession", "maxDuration"), TimeSpan.FromDays(1));
        var allow = Patterns(Effective("tools", "allow"));
        var deny = Patterns(Effective("tools", "deny"));
        return new(cap, Duration(Effective("backendSession", "storageTtl"), cap),
            Duration(Effective("limits", "operationTimeout"), TimeSpan.FromSeconds(30), timer: true),
            Limit("limits", "maxPages", 20), Bytes(Effective("limits", "maxTotalResponseSize")), Limit("limits", "maxTools", 1000),
            Limit("continuations", "maxRounds", 4, 32), Limit("continuations", "maxInputs", 16, 256),
            !allow.IsDefault && allow.Contains("*"), allow.IsDefault ? [] : allow, deny.IsDefault ? [] : deny);
    }
}
