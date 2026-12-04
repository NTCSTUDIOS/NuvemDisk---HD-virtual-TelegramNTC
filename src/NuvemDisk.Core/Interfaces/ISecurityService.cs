namespace NuvemDisk.Core.Interfaces;

public interface ISafeLogger
{
    void Info(string category, string message);
    void Warn(string category, string message);
    void Error(string category, string message, Exception? ex = null);
    event EventHandler<string>? LogWritten;
    string LogFilePath { get; }
}

public interface ISecurityService
{
    byte[] ProtectBytes(byte[] plainBytes);
    byte[] UnprotectBytes(byte[] protectedBytes);
    string ProtectString(string plainText);
    string UnprotectString(string protectedBase64);
    byte[] GetOrCreateTdlibEncryptionKey();
    void SaveTelegramCredentials(Core.Models.TelegramCredentials credentials);
    Core.Models.TelegramCredentials? LoadTelegramCredentials();
    void ClearTelegramCredentials();
    string ComputeSha256(Stream stream);
    string ComputeSha256(byte[] data, int offset, int count);
    Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct = default);
    string SanitizeForLog(string text);
}
