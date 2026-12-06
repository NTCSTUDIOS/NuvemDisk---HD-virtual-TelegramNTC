using NuvemDisk.Core.Models;

namespace NuvemDisk.Core.Interfaces;

public interface ICacheManager
{
    string CacheDirectory { get; }
    long MaxCacheBytes { get; }

    event EventHandler? CacheChanged;

    void Configure(string cacheDirectory, long maxCacheBytes);
    string GetChunkCachePath(long nodeId, int chunkIndex);
    string GetStagingFilePath(long nodeId);
    Task<bool> TryGetChunkAsync(long nodeId, int chunkIndex, byte[] destination, int chunkOffset, int count, CancellationToken ct = default);
    Task<string?> GetCachedChunkPathAsync(long nodeId, int chunkIndex, CancellationToken ct = default);
    Task StoreChunkAsync(long nodeId, int chunkIndex, string sourceFilePath, bool pin = false, CancellationToken ct = default);
    Task StoreChunkByMoveAsync(long nodeId, int chunkIndex, string sourceFilePath, bool pin = false, CancellationToken ct = default) =>
        StoreChunkAsync(nodeId, chunkIndex, sourceFilePath, pin, ct);
    Task PinNodeAsync(long nodeId, bool pin, CancellationToken ct = default);
    Task InvalidateNodeAsync(long nodeId, CancellationToken ct = default);
    Task EnforceLimitAsync(CancellationToken ct = default);
    Task ClearCacheAsync(CancellationToken ct = default);
    long GetCacheUsedBytes();
}

public interface IStorageEngine
{
    event EventHandler<TransferItem>? TransferUpdated;
    event EventHandler? StorageChanged;

    Task<VirtualNode> UploadFileAsync(
        long parentId,
        string fileName,
        string localFilePath,
        TransferItem? existingTransfer = null,
        CancellationToken ct = default);

    Task<VirtualNode> CommitVirtualFileAsync(
        VirtualNode node,
        string localStagingPath,
        CancellationToken ct = default);

    Task<int> ReadFileRangeAsync(
        VirtualNode node,
        long offset,
        byte[] buffer,
        int bufferOffset,
        int count,
        CancellationToken ct = default);

    Task DownloadFileAsync(
        VirtualNode node,
        string destinationPath,
        TransferItem? existingTransfer = null,
        CancellationToken ct = default);

    Task<bool> VerifyFileIntegrityAsync(long nodeId, CancellationToken ct = default);
    Task<bool> RepairMissingChunksAsync(long nodeId, CancellationToken ct = default);
    Task DeleteRemoteFileAsync(VirtualNode node, CancellationToken ct = default);
    Task SyncMetadataSnapshotToTelegramAsync(CancellationToken ct = default);
    Task<bool> RestoreMetadataSnapshotFromTelegramAsync(CancellationToken ct = default);
}

public interface IVirtualDriveService : IDisposable
{
    bool IsMounted { get; }
    char MountedDriveLetter { get; }
    string? LastMountError { get; }

    event EventHandler<bool>? MountStateChanged;

    bool IsWinFspInstalled(out string? versionInfo);
    Task MountAsync(char driveLetter, string volumeLabel, long virtualCapacityBytes, CancellationToken ct = default);
    Task UnmountAsync();
    void UpdateVirtualCapacity(long virtualCapacityBytes);
}

public interface ITransferManager
{
    IReadOnlyList<TransferItem> Transfers { get; }
    double TotalBytesPerSecond { get; }
    int ActiveUploadsCount { get; }
    int ActiveDownloadsCount { get; }

    event EventHandler<TransferItem>? TransferAdded;
    event EventHandler<TransferItem>? TransferUpdated;
    event EventHandler? TransfersReloaded;

    Task LoadPersistedAsync(CancellationToken ct = default);
    TransferItem EnqueueUpload(long parentId, string remotePath, string localFilePath, long fileSize);
    TransferItem EnqueueDownload(VirtualNode node, string destinationPath);
    void PauseTransfer(string transferId);
    void ResumeTransfer(string transferId);
    void CancelTransfer(string transferId);
    void RetryTransfer(string transferId);
    Task ClearCompletedAsync();
    void SetMaxConcurrency(int maxConcurrent);
}
