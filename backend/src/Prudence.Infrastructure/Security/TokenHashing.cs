using System.Security.Cryptography;
using System.Text;

namespace Prudence.Infrastructure.Security;

public static class TokenHashing
{
    /// <summary>Cryptographically random URL-safe token.</summary>
    public static string NewToken(int bytes = 32) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
