using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MCPGateway.Configuration;

/// <summary>Reads version 1 JSON and mounted secret files into a validated startup snapshot.</summary>
public static partial class ConfigurationLoader
{
    // TimeSpan's "c" parser also accepts bare days and incomplete clock components.
    [GeneratedRegex(@"\A(?:[0-9]+\.)?[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?\z")]
    private static partial Regex DurationSyntax();

    /// <summary>Loads the whole graph or throws a sanitized <see cref="ConfigurationException"/>. No files are watched.</summary>
    public static PortalConfiguration Load(string directory, string secretDirectory)
    {
        var defaults = Document(Path.Combine(directory, "defaults.json"), "defaults");
        var documents = new List<JsonElement> { defaults.Element };
        defaults.Object("version", "trustedProxies", "settings", "callbackOrigin", "openIddictRetention");
        var proxies = defaults["trustedProxies"].List(ProxyAddress, optional: true, allowEmpty: true);

        var shared = defaults["settings"];
        ValidateSettings(shared);
        // Validate even settings overridden by every backend.
        _ = Settings(shared, shared);

        var policies = Definitions(directory, "policies", documents, ReadPolicy);
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var credentials = new AuthenticationReader(secretDirectory);
        var backends = Definitions(directory, "backends", documents, (root, id) =>
        {
            root.Object("version", "id", "code", "endpoint", "allowPrivate", "auth", "settings", "maxUserConnections", "hooks");
            var code = ToolCode(root["code"]);
            if (!codes.Add(code))
                throw root["code"].Error("ambiguous tool code");
            var allowPrivate = !root["allowPrivate"].Missing && root["allowPrivate"].Boolean();
            var endpoint = Destination.Https(root["endpoint"], allowPrivate: allowPrivate);
            var settings = root["settings"];
            ValidateSettings(settings);
            var auth = credentials.Read(root["auth"]);
            var limit = root["maxUserConnections"];
            if (!limit.Missing && auth is not BackendAuthentication.OAuth)
                throw limit.Error("only interactive OAuth backends support creation");
            return new BackendDefinition(id, code, endpoint, allowPrivate, auth, Settings(settings, shared))
            {
                Hooks = ReadHooks(root["hooks"], allowPrivate),
                MaxUserConnections = limit.Missing ? null : Positive(limit)
            };
        });

        var warnings = ImmutableArray.CreateBuilder<string>();
        var lookup = new Dictionary<string, PortalDefinition>(StringComparer.OrdinalIgnoreCase);
        Definitions(directory, "portals", documents, (root, id) =>
        {
            root.Object("version", "id", "hosts", "origin", "apiAudiences", "policy", "backends", "oauth", "directApplications");
            var origin = Destination.Https(root["origin"], origin: true);
            var hosts = root["hosts"].List(Destination.Authority);
            if (!hosts.Contains(origin.Authority))
                throw root["origin"].Error("canonical authority must be listed in hosts");
            var audiences = root["apiAudiences"].Guids();
            var policy = Resolve(policies, root["policy"]);
            if (policy.AnyOf.Any(rule => rule.Audiences.Any(a => !audiences.Contains(a))))
                throw root["policy"].Error("audience filter exceeds trusted registrations");
            var choices = new HashSet<string>();
            var assigned = new HashSet<(string Backend, string Connection)>();
            var prefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ordered = root["backends"].List(item =>
            {
                var mapping = MapBackend(item, backends);
                if (mapping.Choice != null && (!choices.Add(mapping.Choice.Id) || root["oauth"].Missing))
                    throw item.Error("choice requires portal OAuth and a unique ID");
                if (!assigned.Add((mapping.Id, mapping.Connection)))
                    throw item.Error("duplicate backend assignment");
                if (!prefixes.Add(mapping.Code))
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
                warnings.Add($"Warning: {id}/{backend.Id} enables nonstandard opaqueHeaderRelay");
            }

            var portal = new PortalDefinition(id, origin, hosts, audiences, policy, ordered,
                InteractiveAuthorization.Read(root["oauth"], credentials, audiences, policy))
            {
                DirectApplications = DirectApplications(root["directApplications"])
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
        return new(proxies.ToFrozenSet(), lookup.ToFrozenDictionary(lookup.Comparer), warnings.ToImmutable())
        {
            Fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(documents))),
            OpenIddictRetention = Duration(defaults["openIddictRetention"], TimeSpan.FromDays(14)),
            RegistrationKeys = authority == null ? [] : backends.Values.Where(b => b.Auth is BackendAuthentication.OAuth)
                .Select(b => BackendReturn.Key(authority, b)).ToImmutableArray()
        };
    }

    private static ImmutableDictionary<Guid, string> DirectApplications(Field field)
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
                // TryParseExact also accepts signed and 0x-prefixed components.
                var key = item.Name;
                if (!Guid.TryParseExact(key, "D", out var id) || id == Guid.Empty ||
                    !key.Equals(id.ToString("D"), StringComparison.OrdinalIgnoreCase) || !labels.TryAdd(id, name))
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
        if (item.Element.ValueKind == JsonValueKind.String)
            return Resolve(backends, item);

        item.Object("backend", "choice", "connection", "prefix", "allow", "deny");
        var backend = Resolve(backends, item["backend"]);
        if (!item["choice"].Missing)
        {
            if (!item["connection"].Missing)
                throw item.Error("choose either connection or choice");
            var choice = ConnectionChoice.Read(item["choice"], backend);
            backend = backend with { Choice = choice, Connection = choice.Key };
        }
        else if (!item["connection"].Missing)
        {
            if (backend.Auth is not BackendAuthentication.OAuth)
                throw item["connection"].Error("only interactive OAuth backends have named connections");
            backend = backend with { Connection = item["connection"].Identifier() };
        }
        if (item["prefix"].Missing && item["allow"].Missing && item["deny"].Missing)
            return backend;

        var settings = backend.Options;
        var restrict = !item["allow"].Missing;
        var allow = item["allow"].List(f => f.Token(), optional: true, allowEmpty: true);
        var deny = item["deny"].List(f => f.Token(), optional: true, allowEmpty: true);
        return backend with
        {
            Code = item["prefix"].Missing ? backend.Code : ToolCode(item["prefix"]),
            Options = settings with
            {
                AllowAll = settings.AllowAll && !restrict,
                Allow = !restrict ? settings.Allow : settings.AllowAll ? allow : [.. settings.Allow.Intersect(allow)],
                Deny = [.. settings.Deny.Union(deny)]
            }
        };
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

    private static T Resolve<T>(Dictionary<string, T> definitions, Field field) =>
        definitions.TryGetValue(field.Identifier(), out var value) ? value : throw field.Error("unresolved reference");

    private static Dictionary<string, T> Definitions<T>(string directory, string kind, List<JsonElement> documents, Func<Field, string, T> read)
    {
        var definitions = new Dictionary<string, T>(StringComparer.Ordinal);
        string[] paths;
        try
        {
            paths = Directory.GetFiles(Path.Combine(directory, kind), "*.json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ConfigurationException(kind, "cannot enumerate directory");
        }

        foreach (var path in paths.Order(StringComparer.Ordinal))
        {
            var root = Document(path, $"{kind}[{definitions.Count}]");
            var id = root["id"].Identifier();
            if (Path.GetFileNameWithoutExtension(path) != id || definitions.ContainsKey(id))
                throw root["id"].Error("duplicate ID or filename mismatch");
            definitions.Add(id, read(root, id));
            documents.Add(root.Element);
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
            var version = root["version"];
            if (version.Element.ValueKind != JsonValueKind.Number || !version.Element.TryGetInt32(out var number) || number != 1)
                throw version.Error("expected version 1");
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

    private static AccessPolicy ReadPolicy(Field root, string id)
    {
        root.Object("version", "id", "anyOf");
        return new(id, root["anyOf"].List(rule =>
        {
            rule.Object("kind", "tenants", "audiences", "clientIds", "requiredScopes", "anyRole", "anyGroup");
            var application = rule["kind"].Token() switch
            {
                "delegated" => false,
                "application" => true,
                _ => throw rule["kind"].Error()
            };
            if (application && !rule["requiredScopes"].Missing)
                throw rule["requiredScopes"].Error("applications cannot require delegated scopes");
            return new AccessPolicy.Alternative(application, rule["tenants"].Guids(), rule["audiences"].Guids(true),
                rule["clientIds"].Guids(true), rule["requiredScopes"].List(f => f.Token(), optional: application),
                rule["anyRole"].List(f => f.Token(), optional: !application), rule["anyGroup"].Guids(true));
        }));
    }

    private static void ValidateSettings(Field settings)
    {
        if (!settings.Missing)
            settings.Object("maxSessionTime", "storageTtl", "timeout", "maxPages", "maxBytes", "maxTools",
                "maxContinuationRounds", "maxRequestedInputs", "allowAll", "allow", "deny");
    }

    private static TimeSpan Duration(Field field, TimeSpan fallback)
    {
        if (field.Missing)
            return fallback;
        var token = field.Token();
        return DurationSyntax().IsMatch(token) &&
            TimeSpan.TryParseExact(token, "c", CultureInfo.InvariantCulture, out var value) && value > TimeSpan.Zero
            ? value : throw field.Error("expected a positive duration");
    }

    private static int Positive(Field field, int maximum = int.MaxValue) =>
        field.Element.ValueKind == JsonValueKind.Number && field.Element.TryGetInt32(out var value) && value > 0 && value <= maximum
            ? value : throw field.Error($"expected an integer between 1 and {maximum}");

    private static BackendDefinition.Settings Settings(Field settings, Field shared)
    {
        Field Effective(string name) => settings[name].Missing ? shared[name] : settings[name];

        int Limit(string name, int fallback, int maximum = int.MaxValue)
        {
            var field = Effective(name);
            if (field.Missing)
                return fallback;
            return Positive(field, maximum);
        }

        var cap = Duration(Effective("maxSessionTime"), TimeSpan.FromDays(1));
        var all = Effective("allowAll");
        return new(cap, Duration(Effective("storageTtl"), cap), Duration(Effective("timeout"), TimeSpan.FromSeconds(30)),
            Limit("maxPages", 20), Limit("maxBytes", 4194304), Limit("maxTools", 1000),
            Limit("maxContinuationRounds", 4, 32), Limit("maxRequestedInputs", 16, 256), !all.Missing && all.Boolean(),
            Effective("allow").List(f => f.Token(), optional: true, allowEmpty: true),
            Effective("deny").List(f => f.Token(), optional: true, allowEmpty: true));
    }
}
