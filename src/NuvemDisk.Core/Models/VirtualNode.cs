namespace NuvemDisk.Core.Models;

public sealed class VirtualNode
{
    public long Id { get; set; }
    public long? ParentId { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public long Size { get; set; }
    public uint Attributes { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedUtc { get; set; } = DateTime.UtcNow;
    public DateTime AccessedUtc { get; set; } = DateTime.UtcNow;
    public string? Sha256 { get; set; }
    public long TelegramChatId { get; set; }
    public long ManifestMessageId { get; set; }
    public NodeSyncState SyncState { get; set; } = NodeSyncState.Pending;
    public long Version { get; set; } = 1;
    public string FullPath { get; set; } = "/";
    public List<FileChunkInfo> Chunks { get; set; } = new();
}

public sealed class FileChunkInfo
{
    public long Id { get; set; }
    public long NodeId { get; set; }
    public int ChunkIndex { get; set; }
    public long Offset { get; set; }
    public long Size { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public long TelegramChatId { get; set; }
    public long TelegramMessageId { get; set; }
    public int TelegramFileId { get; set; }
    public string? TelegramRemoteId { get; set; }
    public ChunkStatus Status { get; set; } = ChunkStatus.Pending;
    public int RetryCount { get; set; }
}
