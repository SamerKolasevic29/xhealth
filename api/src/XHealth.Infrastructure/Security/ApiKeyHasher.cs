using System.Security.Cryptography;
using System.Text;
using XHealth.Application.Abstractions;

namespace XHealth.Infrastructure.Security;

public sealed class ApiKeyHasher : IApiKeyHasher
{
    public ApiKeyMaterial Generate()
    {
        var prefixBytes = RandomNumberGenerator.GetBytes(6);
        var secretBytes = RandomNumberGenerator.GetBytes(32);
        var prefix = ToBase64Url(prefixBytes)[..8];
        var secret = ToBase64Url(secretBytes);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        return new ApiKeyMaterial($"xh_{prefix}_{secret}", prefix, hash);
    }

    public bool Verify(string secret, ReadOnlySpan<byte> expectedHash)
    {
        var actualHash = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        return expectedHash.Length == actualHash.Length
            && CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }

    private static string ToBase64Url(ReadOnlySpan<byte> value) =>
        Convert.ToBase64String(value)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}
