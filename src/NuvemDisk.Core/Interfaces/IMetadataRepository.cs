using NuvemDisk.Core.Models;

namespace NuvemDisk.Core.Interfaces;

public interface IMetadataRepository : IDisposable
{
    Task InitializeAsync(CancellationToken ct = default);
    Task<VirtualNode> EnsureRootAsync(CancellationToken ct = default);
    Task<VirtualNode?> GetByIdAsync(long id, CancellationToken ct = default);
    Task<VirtualNode?> ResolvePathAsync(string virtualPath, CancellationToken ct = default);
    Task<IReadOnlyList<VirtualNode>> ListChildrenAsync(long parentId, CancellationToken ct = default);
    Task<VirtualNode> CreateNodeAsync(VirtualNode node, CancellationToken ct = default);
    Task UpdateNodeAsync(VirtualNode node, CancellationToken ct = default);
    Task MoveOrRenameAsync(long nodeId, long newParentId, string newName, bool overwrite = false, CancellationToken ct = default);
    Task DeleteNodeAsync(long nodeId, bool recursive, CancellationToken ct = default);
    Task SaveChunksAsync(long nodeId, IReadOnlyList<FileChunkInfo> chunks, CancellationToken ct = default);
    Task UpdateChunkAsync(FileChunkInfo chunk, CancellationToken ct = default);
    Task<IReadOnlyList<FileChunkInfo>> GetChunksAsync(long nodeId, CancellationToken ct = default);
    Task<IReadOnlyList<VirtualNode>> GetRecentFilesAsync(int limit = 20, CancellationToken ct = default);
    Task<(long TotalBytes, long FileCount, long FolderCount)> GetUsageStatsAsync(CancellationToken ct = default);
    Task<string?> GetStateAsync(string key, CancellationToken ct = default);
    Task SetStateAsync(string key, string value, CancellationToken ct = default);

    // Cache tracking
    Task UpsertCacheEntryAsync(CacheEntryInfo entry, CancellationToken ct = default);
    Task<CacheEntryInfo?> GetCacheEntryAsync(string cacheKey, CancellationToken ct = default);
    Task<IReadOnlyList<CacheEntryInfo>> GetCacheEntriesOrderedByLruAsync(CancellationToken ct = default);
    Task DeleteCacheEntryAsync(string cacheKey, CancellationToken ct = default);
    Task ClearAllCacheEntriesAsync(CancellationToken ct = default);

    // Transfer persistence
    Task UpsertTransferAsync(TransferItem item, CancellationToken ct = default);
    Task<IReadOnlyList<TransferItem>> GetTransfersAsync(CancellationToken ct = default);
    Task DeleteCompletedTransfersAsync(CancellationToken ct = default);

    // Snapshot export/import for Telegram backup
    Task<string> ExportSnapshotJsonAsync(CancellationToken ct = default);
    Task ImportSnapshotJsonAsync(string json, CancellationToken ct = default);
}
