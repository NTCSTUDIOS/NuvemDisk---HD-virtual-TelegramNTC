using NuvemDisk.Core.Models;

namespace NuvemDisk.Core.Interfaces;

public sealed record TelegramUploadResult(long ChatId, long MessageId, int FileId, string? RemoteId);

public interface ITelegramClientService : IAsyncDisposable
{
    TelegramConnectionState State { get; }
    TelegramAccountInfo? CurrentAccount { get; }
    QrCodeChallenge? CurrentQrChallenge { get; }
    string? LastError { get; }

    event EventHandler<TelegramConnectionState>? ConnectionStateChanged;
    event EventHandler<QrCodeChallenge>? QrCodeUpdated;
    event EventHandler<TelegramAccountInfo?>? AccountUpdated;
    event EventHandler<string>? ErrorOccurred;

    Task InitializeAndConnectAsync(TelegramCredentials credentials, CancellationToken ct = default);
    Task SubmitTwoFactorPasswordAsync(string password, CancellationToken ct = default);
    Task RequestNewQrCodeAsync(CancellationToken ct = default);
    Task<long> EnsurePrivateStorageChannelAsync(string channelTitle, long? preferredChannelId = null, CancellationToken ct = default);
    Task<TelegramUploadResult> UploadChunkAsync(
        long chatId,
        string localFilePath,
        string fileName,
        string? caption,
        IProgress<(long BytesTransferred, long TotalBytes)>? progress = null,
        CancellationToken ct = default);
    Task DownloadFileAsync(
        int fileId,
        string? remoteFileId,
        long chatId,
        long messageId,
        string destinationPath,
        long offset = 0,
        long limit = 0,
        IProgress<(long BytesTransferred, long TotalBytes)>? progress = null,
        CancellationToken ct = default);
    Task DeleteMessagesAsync(long chatId, IReadOnlyList<long> messageIds, CancellationToken ct = default);
    Task<long?> FindLatestSnapshotMessageIdAsync(long chatId, CancellationToken ct = default);
    Task<string?> DownloadMessageTextOrDocumentAsync(long chatId, long messageId, CancellationToken ct = default);
    Task<bool> CheckConnectionAsync(CancellationToken ct = default);
    Task LogOutAsync(bool wipeLocalSession = true, CancellationToken ct = default);
}
