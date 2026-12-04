namespace NuvemDisk.Core.Models;

public sealed class TransferItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public long NodeId { get; set; }
    public TransferDirection Direction { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string RemotePath { get; set; } = string.Empty;
    public string? LocalSourcePath { get; set; }
    public long TotalBytes { get; set; }
    public long TransferredBytes { get; set; }
    public double BytesPerSecond { get; set; }
    public TimeSpan? EstimatedRemaining { get; set; }
    public TransferStatus Status { get; set; } = TransferStatus.Queued;
    public string? ErrorMessage { get; set; }
    public int CompletedChunks { get; set; }
    public int TotalChunks { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public double ProgressPercent =>
        TotalBytes <= 0
            ? (Status == TransferStatus.Completed ? 100.0 : 0.0)
            : Math.Clamp(TransferredBytes * 100.0 / TotalBytes, 0.0, 100.0);
}
