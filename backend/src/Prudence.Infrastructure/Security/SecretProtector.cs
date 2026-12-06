using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Prudence.Infrastructure.Security;

public sealed class SecretsOptions
{
    /// <summary>Key id → base64-encoded 32-byte key. Several keys may be present during rotation.</summary>
    public Dictionary<string, string> EncryptionKeys { get; set; } = new();
    /// <summary>Key id used for new encryptions.</summary>
    public string? ActiveKeyId { get; set; }
}

public sealed class SecretDecryptionException(string message) : Exception(message);

/// <summary>
/// Authenticated encryption (AES-256-GCM) for connector credentials and other secrets at rest.
/// Envelope: <c>v1.{keyId}.{base64(nonce‖ciphertext‖tag)}</c>. The caller supplies a context string that is bound as
/// associated data — typically "org:{id}/installation:{id}" — so a ciphertext copied to another row or tenant fails
/// to decrypt. Rotation: add a new key, make it active, and old envelopes keep decrypting and are re-encrypted on use.
/// </summary>
public sealed class SecretProtector
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly Dictionary<string, byte[]> _keys;
    private readonly string _activeKeyId;

    public SecretProtector(SecretsOptions options)
    {
        _keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (id, value) in options.EncryptionKeys)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z0-9_-]{1,32}$"))
                throw new InvalidOperationException($"Secrets:EncryptionKeys: invalid key id '{id}'.");
            byte[] key;
            try { key = Convert.FromBase64String(value); }
            catch (FormatException) { throw new InvalidOperationException($"Secrets:EncryptionKeys:{id} must be base64."); }
            if (key.Length != 32) throw new InvalidOperationException($"Secrets:EncryptionKeys:{id} must decode to exactly 32 bytes.");
            _keys[id] = key;
        }
        if (_keys.Count == 0) throw new InvalidOperationException("No encryption key configured (Secrets:EncryptionKeys).");
        _activeKeyId = options.ActiveKeyId is { Length: > 0 } active ? active : _keys.Keys.Single();
        if (!_keys.ContainsKey(_activeKeyId)) throw new InvalidOperationException($"Secrets:ActiveKeyId '{_activeKeyId}' is not among the configured keys.");
    }

    public string ActiveKeyId => _activeKeyId;

    public static string GenerateKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public string Protect(string plaintext, string context)
    {
        var key = _keys[_activeKeyId];
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var output = new byte[NonceSize + plain.Length + TagSize];
        nonce.CopyTo(output, 0);
        using (var aes = new AesGcm(key, TagSize))
            aes.Encrypt(nonce, plain, output.AsSpan(NonceSize, plain.Length), output.AsSpan(NonceSize + plain.Length), Aad(_activeKeyId, context));
        CryptographicOperations.ZeroMemory(plain);
        return $"v1.{_activeKeyId}.{Convert.ToBase64String(output)}";
    }

    public string Unprotect(string envelope, string context)
    {
        var parts = envelope.Split('.', 3);
        if (parts.Length != 3 || parts[0] != "v1") throw new SecretDecryptionException("Unrecognized secret format.");
        if (!_keys.TryGetValue(parts[1], out var key))
            throw new SecretDecryptionException($"The encryption key '{parts[1]}' is no longer configured; re-enter the credentials.");
        byte[] data;
        try { data = Convert.FromBase64String(parts[2]); }
        catch (FormatException) { throw new SecretDecryptionException("Corrupted secret."); }
        if (data.Length < NonceSize + TagSize) throw new SecretDecryptionException("Corrupted secret.");

        var cipherLength = data.Length - NonceSize - TagSize;
        var plain = new byte[cipherLength];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize, cipherLength), data.AsSpan(NonceSize + cipherLength), plain, Aad(parts[1], context));
        }
        catch (CryptographicException)
        {
            throw new SecretDecryptionException("The secret could not be decrypted (wrong key or it belongs to another record).");
        }
        var text = Encoding.UTF8.GetString(plain);
        CryptographicOperations.ZeroMemory(plain);
        return text;
    }

    public bool NeedsRotation(string envelope) => !envelope.StartsWith($"v1.{_activeKeyId}.", StringComparison.Ordinal);

    public string ProtectDictionary(IReadOnlyDictionary<string, string> values, string context) =>
        Protect(JsonSerializer.Serialize(values), context);

    public Dictionary<string, string> UnprotectDictionary(string envelope, string context) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(Unprotect(envelope, context)) ?? new();

    private static byte[] Aad(string keyId, string context) => Encoding.UTF8.GetBytes($"prudence/v1/{keyId}/{context}");
}
