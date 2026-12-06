namespace Prudence.Api.Auth;

public sealed class AuthOptions
{
    public string Issuer { get; set; } = "prudence";
    public string Audience { get; set; } = "prudence-app";
    /// <summary>HMAC-SHA256 key, at least 32 bytes. Supply via environment (Auth__SigningKey), never source control.</summary>
    public string SigningKey { get; set; } = "";
    public int AccessTokenMinutes { get; set; } = 15;
    public int RefreshTokenDays { get; set; } = 14;
    public bool CookieSecure { get; set; } = true;
    /// <summary>
    /// Seconds during which a just-rotated refresh token may be exchanged again without being treated as theft.
    /// Covers responses lost to navigation or network (the server rotated, the browser never stored the new cookie).
    /// </summary>
    public int RefreshReuseGraceSeconds { get; set; } = 20;
}
