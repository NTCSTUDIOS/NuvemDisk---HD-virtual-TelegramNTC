namespace NuvemDisk.Core.Models;

public sealed class TelegramCredentials
{
    public int ApiId { get; set; }
    public string ApiHash { get; set; } = string.Empty;
    public bool IsValid => ApiId > 0 && !string.IsNullOrWhiteSpace(ApiHash) && ApiHash.Length >= 16;
}

public sealed class TelegramAccountInfo
{
    public long UserId { get; set; }
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string? Username { get; set; }
    public string? MaskedPhone { get; set; }
    public bool IsPremium { get; set; }
    public long? StorageChannelId { get; set; }
    public string? StorageChannelTitle { get; set; }

    public string DisplayName
    {
        get
        {
            var full = $"{FirstName} {LastName}".Trim();
            return string.IsNullOrEmpty(full) ? $"ID {UserId}" : full;
        }
    }
}

public sealed class QrCodeChallenge
{
    public string Link { get; set; } = string.Empty;
    public byte[] PngBytes { get; set; } = Array.Empty<byte>();
    public DateTime ExpiresUtc { get; set; }
}

public sealed class VolumeStatistics
{
    public long VirtualCapacityBytes { get; set; }
    public long UsedBytes { get; set; }
    public long EstimatedAvailableBytes => Math.Max(0, VirtualCapacityBytes - UsedBytes);
    public long TotalFiles { get; set; }
    public long TotalFolders { get; set; }
    public long CacheUsedBytes { get; set; }
    public long CacheLimitBytes { get; set; }
    public bool IsVirtualCapacity => true;
    public string CapacityNotice =>
        "Capacidade virtual configurável (não representa espaço físico garantido pelo Telegram). " +
        "Sujeita às regras, limites de envio e disponibilidade da conta Telegram.";
}

public sealed class CacheEntryInfo
{
    public string CacheKey { get; set; } = string.Empty;
    public long NodeId { get; set; }
    public int ChunkIndex { get; set; }
    public string LocalPath { get; set; } = string.Empty;
    public long Size { get; set; }
    public DateTime LastAccessedUtc { get; set; }
    public DateTime CreatedUtc { get; set; }
    public bool IsPinned { get; set; }
}
