using System.Net;
using System.Net.Sockets;

namespace MCPGateway.Configuration;

/// <summary>Destination restrictions shared by configuration validation and outbound connections.</summary>
public static class Destination
{
    internal static Uri Https(Field field, bool origin = false, bool allowPrivate = false)
    {
        var value = field.Token();
        if (value.Contains('$') || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsWellFormedOriginalString() || uri.Port == 0 || uri.UserInfo.Length != 0 ||
            value.IndexOfAny(['?', '#', '\\']) >= 0 || !uri.Host.All(char.IsAscii) || uri.Host.EndsWith('.'))
            throw field.Error("expected an absolute HTTPS URL");

        // Forbid alternate authority spellings and paths normalized away by System.Uri.
        var absolute = uri.GetLeftPart(UriPartial.Authority);
        if (!value.StartsWith(absolute, StringComparison.OrdinalIgnoreCase) ||
            value[absolute.Length..] != (value.Length == absolute.Length ? "" : uri.AbsolutePath) ||
            (origin && uri.AbsolutePath != "/"))
            throw field.Error("expected a canonical HTTPS URL");

        if (uri.Host is "metadata.google.internal" or "instance-data.ec2.internal" ||
            (IPAddress.TryParse(uri.Host, out var address)
                ? IsForbiddenAddress(address, allowPrivate)
                : !allowPrivate && (!uri.Host.Contains('.') || uri.IsLoopback || uri.Host.EndsWith(".localhost", StringComparison.Ordinal))))
            throw field.Error("destination is not permitted");
        return uri;
    }

    /// <summary>Check every resolved address before connecting, even for an approved hostname.</summary>
    public static bool IsForbiddenAddress(IPAddress address, bool allowPrivate)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address))
            return true;
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || address.IsIPv6Multicast || address.Equals(IPAddress.IPv6Any) ||
                address.Equals(IPAddress.Parse("fd00:ec2::254")) ||
                (!allowPrivate && (address.IsIPv6UniqueLocal || address.IsIPv6SiteLocal));

        return bytes[0] is 0 or >= 224 || bytes is [169, 254, ..] or [168, 63, 129, 16] or [100, 100, 100, 200] ||
            (!allowPrivate && bytes is [10, ..] or [172, >= 16 and <= 31, ..] or [192, 168, ..] or [100, >= 64 and <= 127, ..]);
    }

    internal static string Authority(Field field)
    {
        var authority = field.Token();
        if (!Uri.TryCreate("https://" + authority, UriKind.Absolute, out var uri) ||
            !uri.Authority.Equals(authority, StringComparison.OrdinalIgnoreCase) || uri.Port == 0 ||
            uri.HostNameType != UriHostNameType.Dns || !uri.Host.All(char.IsAscii) || !uri.Host.Contains('.') ||
            uri.Host.EndsWith('.'))
            throw field.Error("expected an exact DNS authority");
        return uri.Authority;
    }
}
