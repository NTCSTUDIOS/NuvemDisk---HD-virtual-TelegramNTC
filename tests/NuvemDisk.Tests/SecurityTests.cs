using NuvemDisk.Core.Models;
using NuvemDisk.Security;
using Xunit;

namespace NuvemDisk.Tests;

public sealed class SecurityTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "NuvemDiskTests_Sec_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void DpapiCredentials_SaveLoadClear_ShouldEncryptAndNeverStorePlaintext()
    {
        var sec = new SecurityService(_tempRoot);
        var creds = new TelegramCredentials
        {
            ApiId = 9876543,
            ApiHash = "0123456789abcdef0123456789abcdef"
        };

        sec.SaveTelegramCredentials(creds);
        var rawFiles = Directory.GetFiles(_tempRoot, "*", SearchOption.AllDirectories);
        Assert.NotEmpty(rawFiles);
        foreach (var file in rawFiles)
        {
            var rawText = File.ReadAllText(file);
            Assert.DoesNotContain("0123456789abcdef0123456789abcdef", rawText);
            Assert.DoesNotContain("9876543", rawText);
        }

        var loaded = sec.LoadTelegramCredentials();
        Assert.NotNull(loaded);
        Assert.Equal(creds.ApiId, loaded.ApiId);
        Assert.Equal(creds.ApiHash, loaded.ApiHash);

        sec.ClearTelegramCredentials();
        Assert.Null(sec.LoadTelegramCredentials());
    }

    [Fact]
    public void TdlibEncryptionKey_ShouldBe32BytesAndStableAcrossCalls()
    {
        var sec = new SecurityService(_tempRoot);
        var key1 = sec.GetOrCreateTdlibEncryptionKey();
        var key2 = sec.GetOrCreateTdlibEncryptionKey();
        Assert.Equal(32, key1.Length);
        Assert.Equal(key1, key2);
    }

    [Fact]
    public void SafeLogger_ShouldRedactTokensHashesAndPhones()
    {
        var logDir = Path.Combine(_tempRoot, "Logs");
        using var logger = new SafeLogger(logDir);

        logger.Info("Auth", "Login url tg://login?token=AQIDBAUGBwgJCgsMDQ4P api_hash=0123456789abcdef0123456789abcdef phone=+5511999998888");
        var logContent = File.ReadAllText(logger.LogFilePath);

        Assert.DoesNotContain("AQIDBAUGBwgJCgsMDQ4P", logContent);
        Assert.DoesNotContain("0123456789abcdef0123456789abcdef", logContent);
        Assert.DoesNotContain("+5511999998888", logContent);
        Assert.Contains("REDACTED", logContent);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true); } catch { }
    }
}
