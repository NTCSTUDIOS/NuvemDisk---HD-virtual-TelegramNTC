namespace NuvemDisk.Core.Models;

public sealed class AppSettings
{
    public const long OnePetabyteBytes = 1_125_899_906_842_624L; // 1024^5 bytes (1 PiB / virtual 1 PB)
    public const long DefaultChunkSizeBytes = 64L * 1024 * 1024; // 64 MB per chunk
    public const long MaxSingleTelegramPartBytes = 1950L * 1024 * 1024; // Safe under 2000 MB free limit

    public char DriveLetter { get; set; } = 'T';
    public string VolumeLabel { get; set; } = "NuvemDisk";
    public long VirtualCapacityBytes { get; set; } = OnePetabyteBytes;
    public long ChunkSizeBytes { get; set; } = DefaultChunkSizeBytes;
    public string CacheDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NuvemDisk", "Cache");
    public long MaxCacheBytes { get; set; } = 10L * 1024 * 1024 * 1024; // 10 GB
    public int MaxConcurrentTransfers { get; set; } = 3;
    public bool StartWithWindows { get; set; }
    public bool AutoMountOnConnect { get; set; } = true;
    public bool AutoReconnect { get; set; } = true;
    public bool EnableNotifications { get; set; } = true;
    public AppThemeMode Theme { get; set; } = AppThemeMode.System;
    public long? StorageChannelId { get; set; }
    public string? StorageChannelTitle { get; set; } = "NuvemDisk Storage";
}
