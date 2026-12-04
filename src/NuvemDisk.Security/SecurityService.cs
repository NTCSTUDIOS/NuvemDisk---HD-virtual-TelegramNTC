using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NuvemDisk.Core.Interfaces;
using NuvemDisk.Core.Models;

namespace NuvemDisk.Security;

[SupportedOSPlatform("windows")]
public sealed class SecurityService : ISecurityService
{
    private static readonly byte[] AppEntropy = "NuvemDisk.DPAPI.Entropy.v1"u8.ToArray();
    private readonly string _securityDir;
    private readonly string _credentialsPath;
    private readonly string _tdlibKeyPath;
    private readonly object _lock = new();

    public SecurityService(string? appDataRoot = null)
    {
        var root = appDataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NuvemDisk");
        _securityDir = Path.Combine(root, "Security");
        Directory.CreateDirectory(_securityDir);
        _credentialsPath = Path.Combine(_securityDir, "credentials.dpapi");
        _tdlibKeyPath = Path.Combine(_securityDir, "tdlib_db.dpapi");
    }

    public byte[] ProtectBytes(byte[] plainBytes)
    {
        ArgumentNullException.ThrowIfNull(plainBytes);
        return ProtectedData.Protect(plainBytes, AppEntropy, DataProtectionScope.CurrentUser);
    }

    public byte[] UnprotectBytes(byte[] protectedBytes)
    {
        ArgumentNullException.ThrowIfNull(protectedBytes);
        return ProtectedData.Unprotect(protectedBytes, AppEntropy, DataProtectionScope.CurrentUser);
    }

    public string ProtectString(string plainText)
    {
        var bytes = Encoding.UTF8.GetBytes(plainText);
        return Convert.ToBase64String(ProtectBytes(bytes));
    }

    public string UnprotectString(string protectedBase64)
    {
        var protectedBytes = Convert.FromBase64String(protectedBase64);
        var plainBytes = UnprotectBytes(protectedBytes);
        return Encoding.UTF8.GetString(plainBytes);
    }

    public byte[] GetOrCreateTdlibEncryptionKey()
    {
        lock (_lock)
        {
            if (File.Exists(_tdlibKeyPath))
            {
                try
                {
                    var encrypted = File.ReadAllBytes(_tdlibKeyPath);
                    var key = UnprotectBytes(encrypted);
                    if (key.Length == 32)
                        return key;
                }
                catch
                {
                    // Regenerate if unreadable
                }
            }

            var newKey = RandomNumberGenerator.GetBytes(32);
            var protectedKey = ProtectBytes(newKey);
            File.WriteAllBytes(_tdlibKeyPath, protectedKey);
            return newKey;
        }
    }

    public void SaveTelegramCredentials(TelegramCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        if (!credentials.IsValid)
            throw new ArgumentException("Credenciais da API do Telegram inválidas.");

        lock (_lock)
        {
            var json = JsonSerializer.Serialize(credentials);
            var protectedBytes = ProtectBytes(Encoding.UTF8.GetBytes(json));
            File.WriteAllBytes(_credentialsPath, protectedBytes);
        }
    }

    public TelegramCredentials? LoadTelegramCredentials()
    {
        lock (_lock)
        {
            if (!File.Exists(_credentialsPath))
                return null;

            try
            {
                var protectedBytes = File.ReadAllBytes(_credentialsPath);
                var json = Encoding.UTF8.GetString(UnprotectBytes(protectedBytes));
                var creds = JsonSerializer.Deserialize<TelegramCredentials>(json);
                return creds is { IsValid: true } ? creds : null;
            }
            catch
            {
                return null;
            }
        }
    }

    public void ClearTelegramCredentials()
    {
        lock (_lock)
        {
            if (File.Exists(_credentialsPath))
                File.Delete(_credentialsPath);
        }
    }

    public string ComputeSha256(Stream stream)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public string ComputeSha256(byte[] data, int offset, int count)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(data, offset, count);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct = default)
    {
        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 1024 * 1024,
            useAsync: true);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public string SanitizeForLog(string text) => LogSanitizer.Sanitize(text);
}
