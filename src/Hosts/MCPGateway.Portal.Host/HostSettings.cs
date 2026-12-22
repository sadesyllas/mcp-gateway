using System.Text.Json;
using MCPGateway.Configuration;

namespace MCPGateway.Portal.Host;

// Keep application settings independent of ASP.NET Core's host bootstrap providers.
// In particular, an empty higher-priority proxy array must clear previous trust.
internal sealed record HostSettings(string Config, string Secrets, string[]? Proxies, string Age, string? Collector, bool Disabled = false)
{
    internal PortalConfiguration Load() => ConfigurationLoader.Load(Config, Secrets, Proxies, Age);

    internal static HostSettings Read(string environment, string[] args)
    {
        var settings = new HostSettings("config", "/run/secrets", null, "14d", null);
        try
        {
            foreach (var file in new[] { "appsettings.json", $"appsettings.{environment}.json" })
            {
                if (!File.Exists(file))
                    continue;
                using var stream = File.OpenRead(file);
                using var document = JsonDocument.Parse(stream, new() { AllowDuplicateProperties = false });
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    var value = property.Value;
                    string Value() => value.GetString() ?? throw new InvalidDataException();
                    settings = property.Name switch
                    {
                        "ConfigDirectory" => settings with { Config = Value() },
                        "SecretDirectory" => settings with { Secrets = Value() },
                        "TrustedProxies" => settings with { Proxies = [.. value.EnumerateArray().Select(p => p.GetString() ?? throw new InvalidDataException())] },
                        "OpenIddict" when value.EnumerateObject().Single().Name == "MinimumPruningAge" =>
                            settings with { Age = value.GetProperty("MinimumPruningAge").GetString() ?? throw new InvalidDataException() },
                        "OTEL_SDK_DISABLED" => settings with { Disabled = value.GetBoolean() },
                        "OTEL_EXPORTER_OTLP_ENDPOINT" => settings with { Collector = Value() },
                        _ => throw new InvalidDataException()
                    };
                }
                settings.Validate();
            }
            var env = new ConfigurationBuilder().AddEnvironmentVariables().Build();
            var cli = new ConfigurationBuilder().AddCommandLine(args).Build();
            var fromEnvironment = settings.Override(env, Environment.GetEnvironmentVariables().Keys.Cast<string>()
                .Select(key => key.Replace("__", ":", StringComparison.Ordinal)));
            return fromEnvironment.Override(cli, args.Select(arg => arg.TrimStart('-', '/').Split('=', 2)[0]));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or InvalidDataException)
        {
            throw new InvalidDataException("Invalid host settings.");
        }
    }

    private HostSettings Override(IConfiguration overrides, IEnumerable<string> keys)
    {
        const string section = "TrustedProxies";
        var proxies = overrides.GetSection(section);
        var addresses = proxies.GetChildren().ToArray();
        // Configuration providers silently coalesce repeated keys and skip switches
        // missing their values. Neither case should accidentally enable all peers.
        var supplied = keys.Count(key => key.Equals(section, StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith(section + ":", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith(section + "__", StringComparison.OrdinalIgnoreCase));
        if (overrides["OpenIddict"] != null || overrides.GetSection("OpenIddict").GetChildren()
            .Any(child => !child.Key.Equals("MinimumPruningAge", StringComparison.OrdinalIgnoreCase) || child.Value == null) ||
            proxies.Value != null && (proxies.Value != "[]" || addresses.Length != 0) ||
            supplied != (proxies.Value == null ? addresses.Length : 1) ||
            addresses.Where((p, i) => p.Key != i.ToString() || p.Value == null || p.GetChildren().Any()).Any())
            throw new InvalidDataException();
        var settings = this with
        {
            Config = overrides["ConfigDirectory"] ?? Config,
            Secrets = overrides["SecretDirectory"] ?? Secrets,
            Proxies = supplied == 0 ? Proxies : [.. addresses.Select(p => p.Value!)],
            Age = overrides["OpenIddict:MinimumPruningAge"] ?? Age,
            Disabled = overrides.GetValue("OTEL_SDK_DISABLED", Disabled),
            Collector = overrides["OTEL_EXPORTER_OTLP_ENDPOINT"] ?? Collector
        };
        settings.Validate();
        return settings;
    }

    private void Validate()
    {
        if (string.IsNullOrWhiteSpace(Config) || string.IsNullOrWhiteSpace(Secrets))
            throw new InvalidDataException();
        ConfigurationLoader.Host(Proxies ?? [], Age);
    }
}
