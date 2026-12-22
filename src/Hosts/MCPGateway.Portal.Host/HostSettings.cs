using System.Text.Json;
using MCPGateway.Configuration;

namespace MCPGateway.Portal.Host;

// Keep application settings independent of ASP.NET Core's host bootstrap providers.
// In particular, an empty higher-priority proxy array must clear previous trust.
internal sealed record HostSettings(string Config, string Secrets, string[] Proxies, string Age, string? Collector, bool Disabled = false)
{
    internal PortalConfiguration Load() => ConfigurationLoader.Load(Config, Secrets, Proxies, Age);

    internal static HostSettings Read(string environment, string[] args)
    {
        var settings = new HostSettings("config", "/run/secrets", [], "14d", null);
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
            var overrides = new ConfigurationBuilder().AddEnvironmentVariables().AddCommandLine(args).Build();
            var proxies = overrides.GetSection("TrustedProxies");
            if (overrides["OpenIddict"] != null || overrides.GetSection("OpenIddict").GetChildren()
                .Any(child => !child.Key.Equals("MinimumPruningAge", StringComparison.OrdinalIgnoreCase) || child.Value == null) ||
                proxies.Value != null || proxies.GetChildren().Where((p, i) => p.Key != i.ToString() || p.Value == null).Any())
                throw new InvalidDataException();
            settings = settings with
            {
                Config = overrides["ConfigDirectory"] ?? settings.Config,
                Secrets = overrides["SecretDirectory"] ?? settings.Secrets,
                Proxies = proxies.Get<string[]>() ?? settings.Proxies,
                Age = overrides["OpenIddict:MinimumPruningAge"] ?? settings.Age,
                Disabled = overrides.GetValue("OTEL_SDK_DISABLED", settings.Disabled),
                Collector = overrides["OTEL_EXPORTER_OTLP_ENDPOINT"] ?? settings.Collector
            };
            settings.Validate();
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or InvalidDataException)
        {
            throw new InvalidDataException("Invalid host settings.");
        }
    }

    private void Validate()
    {
        if (string.IsNullOrWhiteSpace(Config) || string.IsNullOrWhiteSpace(Secrets))
            throw new InvalidDataException();
        ConfigurationLoader.Host(Proxies, Age);
    }
}
