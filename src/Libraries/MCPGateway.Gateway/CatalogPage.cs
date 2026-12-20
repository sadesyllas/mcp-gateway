using System.Security.Cryptography;
using System.Text.Json;
using MCPGateway.Configuration;
using MCPGateway.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace MCPGateway.Gateway;

// A cursor carries no catalog or credentials. The per-list random key travels
// only inside Data Protection, so any replica with the shared key ring can
// recompute the binding without storing or correlating caller header values.
internal sealed class CatalogPage
{
    private const int PageSize = 100;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private sealed record Cursor(int Offset, DateTimeOffset Expires, byte[] Key, byte[] Digest);
    private readonly IDataProtector protector;
    private readonly Cursor? previous;
    internal byte[] Key { get; }

    internal CatalogPage(IDataProtectionProvider protection, PortalDefinition portal, CallerContext caller,
        string? cursor, DateTimeOffset now, IMappingRevisions? revisions)
    {
        var scope = JsonSerializer.SerializeToUtf8Bytes(new
        {
            portal.Id,
            portal.Resource,
            portal.ApiAudiences,
            portal.Policy,
            Revision = revisions?.Portal(portal.Id),
            Backends = portal.Backends.Select(b => new { b.Id, b.Connection, b.Code, b.Endpoint, b.AllowPrivate, b.Options, Auth = (object)b.Auth }),
            caller.Identity,
            caller.ApiAudience,
            caller.EntraApplicationId,
            caller.ClientKey
        });
        protector = protection.CreateProtector("tool-catalog-v1", Convert.ToHexString(SHA256.HashData(scope)));
        if (cursor != null)
        {
            try
            {
                if (cursor.Length is 0 or > 1024)
                    throw InvalidCursor();
                var bytes = WebEncoders.Base64UrlDecode(cursor);
                if (WebEncoders.Base64UrlEncode(bytes) != cursor)
                    throw InvalidCursor();
                previous = JsonSerializer.Deserialize<Cursor>(protector.Unprotect(bytes));
                if (previous == null || previous.Expires <= now)
                    throw InvalidCursor();
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException)
            {
                throw InvalidCursor();
            }
        }
        Key = previous?.Key ?? RandomNumberGenerator.GetBytes(32);
    }

    internal ListToolsResult Slice(List<Tool> tools, IEnumerable<byte[]?> credentials, DateTimeOffset now)
    {
        if (previous == null && tools.Count <= PageSize)
            return new ListToolsResult { Tools = tools };

        // Include schemas and annotations as well as names. Stream the full
        // ordered catalog through the MAC instead of retaining a second copy.
        using var mac = new HMACSHA256(Key);
        using var stream = new CryptoStream(Stream.Null, mac, CryptoStreamMode.Write);
        JsonSerializer.Serialize(stream, new { credentials, tools });
        stream.FlushFinalBlock();
        var digest = mac.Hash!;
        if (previous != null && (previous.Expires <= now || !CryptographicOperations.FixedTimeEquals(previous.Digest, digest)))
            throw InvalidCursor();

        var offset = previous?.Offset ?? 0;
        var page = tools.GetRange(offset, Math.Min(PageSize, tools.Count - offset));
        var end = offset + page.Count;
        var next = end < tools.Count ? new Cursor(end, now + Lifetime, Key, digest) : null;
        return new ListToolsResult
        {
            Tools = page,
            NextCursor = next == null ? null : WebEncoders.Base64UrlEncode(protector.Protect(JsonSerializer.SerializeToUtf8Bytes(next)))
        };
    }

    private static McpProtocolException InvalidCursor() => new("List tools again.", McpErrorCode.InvalidParams);
}
