using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;

namespace ImagingAI.Api.Services.AdminUsers;

internal sealed class AdminUserEntityTag : IDisposable
{
    internal const string ConfigurationKey = "AdminUserRead:ETagKey";
    private readonly byte[] key;

    public AdminUserEntityTag() : this(RandomNumberGenerator.GetBytes(32)) { }

    private AdminUserEntityTag(byte[] key) => this.key = key;

    internal static AdminUserEntityTag? FromConfiguration(IConfiguration configuration)
    {
        var encoded = configuration[ConfigurationKey];
        if (string.IsNullOrWhiteSpace(encoded))
            return null;
        try
        {
            var decoded = Convert.FromBase64String(encoded);
            if (decoded.Length >= 32)
                return new(decoded);
            CryptographicOperations.ZeroMemory(decoded);
        }
        catch (FormatException) { }
        return null;
    }

    internal string Create(long userId, long authVersion, ReadOnlySpan<byte> representation, int formatVersion = 1)
    {
        // Fixed-width, big-endian fields precede the final variable-length representation.
        Span<byte> metadata = stackalloc byte[sizeof(int) + 2 * sizeof(long)];
        BinaryPrimitives.WriteInt32BigEndian(metadata, formatVersion);
        BinaryPrimitives.WriteInt64BigEndian(metadata[sizeof(int)..], userId);
        BinaryPrimitives.WriteInt64BigEndian(metadata[(sizeof(int) + sizeof(long))..], authVersion);

        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hmac.AppendData(metadata);
        hmac.AppendData(representation);
        return "\"" + WebEncoders.Base64UrlEncode(hmac.GetHashAndReset()) + "\"";
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(key);
}
