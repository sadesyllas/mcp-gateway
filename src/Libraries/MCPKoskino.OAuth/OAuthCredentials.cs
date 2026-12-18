using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Npgsql;

namespace MCPKoskino.OAuth;

/// <summary>Shared startup secrets. Invalid inputs never expose filenames, certificate contents or database details.</summary>
public sealed class OAuthCredentials
{
    private OAuthCredentials() { }
    internal string ConnectionString { get; init; } = null!;
    internal X509Certificate2[] Signing { get; init; } = null!;
    internal X509Certificate2[] Encryption { get; init; } = null!;

    /// <summary>Read the current and optional retiring RSA private keys, and validate the PostgreSQL settings.</summary>
    public static OAuthCredentials Load(string directory)
    {
        X509Certificate2 Read(string name)
        {
            var cert = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(directory, name + ".pfx"), null,
                OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet);
            using var rsa = cert.GetRSAPrivateKey();
            if (rsa is not { KeySize: >= 2048 } || cert.NotBefore > DateTime.Now || cert.NotAfter <= DateTime.Now)
                throw new CryptographicException();
            return cert;
        }

        X509Certificate2[] Keys(string name) =>
            File.Exists(Path.Combine(directory, name + "_previous.pfx"))
                ? [Read(name), Read(name + "_previous")] : [Read(name)];

        try
        {
            var connection = new NpgsqlConnectionStringBuilder(File.ReadAllText(Path.Combine(directory, "oauth_database")).Trim());
            var signing = Keys("oauth_signing");
            var encryption = Keys("oauth_encryption");
            if (string.IsNullOrWhiteSpace(connection.Host) ||
                signing.Concat(encryption).Select(c => c.GetPublicKeyString()).Distinct().Count() != signing.Length + encryption.Length)
                throw new CryptographicException();

            return new() { ConnectionString = connection.ConnectionString, Signing = signing, Encryption = encryption };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException
            or ArgumentException or FormatException or OverflowException)
        {
            throw new InvalidDataException("oauth: invalid database or key material");
        }
    }
}
