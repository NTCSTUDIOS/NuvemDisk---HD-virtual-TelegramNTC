namespace NuvemDisk.Core.Models;

public enum TelegramConnectionState
{
    Disconnected = 0,
    WaitingForCredentials = 1,
    Connecting = 2,
    WaitingForQrScan = 3,
    WaitingForPassword = 4,
    Connected = 5,
    Reconnecting = 6,
    WaitingForNetwork = 7,
    Error = 8
}

public enum NodeSyncState
{
    Pending = 0,
    Uploading = 1,
    Synced = 2,
    Error = 3,
    Deleted = 4
}

public enum ChunkStatus
{
    Pending = 0,
    Uploading = 1,
    Uploaded = 2,
    Failed = 3
}

public enum TransferDirection
{
    Upload = 0,
    Download = 1
}

public enum TransferStatus
{
    Queued = 0,
    Running = 1,
    Paused = 2,
    Completed = 3,
    Failed = 4,
    Cancelled = 5
}

public enum AppThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2
}
