using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GFC.Accounting.Services.Security;

public interface ISensitiveDataProtector
{
    /// <summary>
    /// Encrypts plaintext using 256-bit AES-GCM with a random nonce and authentication tag.
    /// Output format: <c>v1:&lt;base64(nonce[12] + tag[16] + ciphertext)&gt;</c>.
    /// </summary>
    string Protect(string plaintext);

    /// <summary>
    /// Decrypts a value produced by <see cref="Protect"/>.
    /// </summary>
    string Unprotect(string protectedValue);

    /// <summary>
    /// Returns a masked representation showing only the last 4 characters (e.g. <c>****1234</c>).
    /// </summary>
    string MaskLast4(string? plaintext);
}

/// <summary>
/// 256-bit AES-GCM column-level protector whose master key is stored outside the SQL Server database
/// and protected with Windows DPAPI (or provided via environment variable).
/// </summary>
public sealed class AesGcmSensitiveDataProtector : ISensitiveDataProtector
{
    private const string Prefix = "v1:";
    private const int KeySizeBytes = 32;   // 256-bit AES
    private const int NonceSizeBytes = 12; // 96-bit GCM nonce
    private const int TagSizeBytes = 16;   // 128-bit GCM auth tag

    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("GFC.Accounting.MasterKey.v1");

    private readonly AccountingSecurityOptions _options;
    private readonly ILogger<AesGcmSensitiveDataProtector> _logger;
    private readonly object _keyLock = new();
    private byte[]? _cachedKey;

    public AesGcmSensitiveDataProtector(
        IOptions<AccountingSecurityOptions> options,
        ILogger<AesGcmSensitiveDataProtector> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
            return string.Empty;

        var key = GetOrLoadMasterKey();
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        var tag = new byte[TagSizeBytes];
        var ciphertext = new byte[plainBytes.Length];

        using (var aes = new AesGcm(key, TagSizeBytes))
        {
            aes.Encrypt(nonce, plainBytes, ciphertext, tag);
        }

        var payload = new byte[NonceSizeBytes + TagSizeBytes + ciphertext.Length];
        Buffer.BlockCopy(nonce, 0, payload, 0, NonceSizeBytes);
        Buffer.BlockCopy(tag, 0, payload, NonceSizeBytes, TagSizeBytes);
        Buffer.BlockCopy(ciphertext, 0, payload, NonceSizeBytes + TagSizeBytes, ciphertext.Length);

        return Prefix + Convert.ToBase64String(payload);
    }

    public string Unprotect(string protectedValue)
    {
        if (string.IsNullOrEmpty(protectedValue))
            return string.Empty;

        if (!protectedValue.StartsWith(Prefix, StringComparison.Ordinal))
            throw new CryptographicException("Unrecognized encrypted value format.");

        var payload = Convert.FromBase64String(protectedValue[Prefix.Length..]);
        if (payload.Length < NonceSizeBytes + TagSizeBytes)
            throw new CryptographicException("Encrypted payload is truncated or corrupted.");

        var nonce = payload.AsSpan(0, NonceSizeBytes);
        var tag = payload.AsSpan(NonceSizeBytes, TagSizeBytes);
        var ciphertext = payload.AsSpan(NonceSizeBytes + TagSizeBytes);
        var plaintext = new byte[ciphertext.Length];

        var key = GetOrLoadMasterKey();
        using (var aes = new AesGcm(key, TagSizeBytes))
        {
            aes.Decrypt(nonce, ciphertext, tag, plaintext);
        }

        return Encoding.UTF8.GetString(plaintext);
    }

    public string MaskLast4(string? plaintext)
    {
        if (string.IsNullOrWhiteSpace(plaintext))
            return string.Empty;

        var digits = new string(plaintext.Where(char.IsLetterOrDigit).ToArray());
        if (digits.Length <= 4)
            return new string('*', Math.Max(4, digits.Length));

        return "****" + digits[^4..];
    }

    private byte[] GetOrLoadMasterKey()
    {
        if (_cachedKey != null)
            return _cachedKey;

        lock (_keyLock)
        {
            if (_cachedKey != null)
                return _cachedKey;

            // 1. Environment variable takes precedence (ideal for CI/recovery/override)
            var envKey = Environment.GetEnvironmentVariable(_options.MasterKeyEnvVar);
            if (!string.IsNullOrWhiteSpace(envKey))
            {
                var decoded = Convert.FromBase64String(envKey.Trim());
                if (decoded.Length != KeySizeBytes)
                    throw new CryptographicException($"Environment variable '{_options.MasterKeyEnvVar}' must contain a 32-byte (256-bit) Base64 key.");

                _cachedKey = decoded;
                return _cachedKey;
            }

            // 2. DPAPI-protected key file outside the DB and web root (Windows IIS)
            if (OperatingSystem.IsWindows())
            {
                var keyPath = _options.MasterKeyFilePath;
                if (File.Exists(keyPath))
                {
                    var protectedBytes = File.ReadAllBytes(keyPath);
                    var keyBytes = ProtectedData.Unprotect(protectedBytes, DpapiEntropy, DataProtectionScope.LocalMachine);
                    if (keyBytes.Length != KeySizeBytes)
                        throw new CryptographicException($"Master key file '{keyPath}' did not contain a valid 256-bit key.");

                    _cachedKey = keyBytes;
                    return _cachedKey;
                }

                if (_options.AutoCreateKeyIfMissing)
                {
                    var dir = Path.GetDirectoryName(keyPath);
                    if (!string.IsNullOrWhiteSpace(dir))
                        Directory.CreateDirectory(dir);

                    var newKey = RandomNumberGenerator.GetBytes(KeySizeBytes);
                    var protectedBytes = ProtectedData.Protect(newKey, DpapiEntropy, DataProtectionScope.LocalMachine);
                    File.WriteAllBytes(keyPath, protectedBytes);

                    _logger.LogWarning(
                        "Generated new DPAPI-protected GFC.Accounting master key at '{KeyPath}'. Back up this key securely offline.",
                        keyPath);

                    _cachedKey = newKey;
                    return _cachedKey;
                }
            }

            throw new InvalidOperationException(
                $"GFC.Accounting master encryption key not found. Set environment variable '{_options.MasterKeyEnvVar}' or configure a DPAPI-protected key at '{_options.MasterKeyFilePath}'.");
        }
    }
}
