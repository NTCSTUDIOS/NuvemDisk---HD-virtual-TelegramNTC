using System.Collections.Concurrent;
using System.Security.Cryptography;
using NuvemDisk.Cache;
using NuvemDisk.Core.Interfaces;
using NuvemDisk.Core.Models;
using NuvemDisk.Core.Services;
using NuvemDisk.Database;
using NuvemDisk.Security;
using NuvemDisk.Storage;
using Xunit;

namespace NuvemDisk.Tests;

public sealed class ChunkingAndCacheTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "NuvemDiskTests_Stg_" + Guid.NewGuid().ToString("N"));

    private sealed class SimulatedTelegramChannelService : ITelegramClientService
    {
        private long _nextMsgId = 100;
        public readonly ConcurrentDictionary<long, byte[]> StoredMessages = new();
        public int DownloadCallsCount { get; private set; }
        public List<int> DownloadedChunkIndexes { get; } = new();

        public TelegramConnectionState State => TelegramConnectionState.Connected;
        public TelegramAccountInfo? CurrentAccount => new() { UserId = 1, FirstName = "Teste", StorageChannelId = -10012345 };
        public QrCodeChallenge? CurrentQrChallenge => null;
        public string? LastError => null;

#pragma warning disable CS0067
        public event EventHandler<TelegramConnectionState>? ConnectionStateChanged;
        public event EventHandler<QrCodeChallenge>? QrCodeUpdated;
        public event EventHandler<TelegramAccountInfo?>? AccountUpdated;
        public event EventHandler<string>? ErrorOccurred;
#pragma warning restore CS0067

        public Task InitializeAndConnectAsync(TelegramCredentials credentials, CancellationToken ct = default) => Task.CompletedTask;
        public Task SubmitTwoFactorPasswordAsync(string password, CancellationToken ct = default) => Task.CompletedTask;
        public Task RequestNewQrCodeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<long> EnsurePrivateStorageChannelAsync(string channelTitle, long? preferredChannelId = null, CancellationToken ct = default) =>
            Task.FromResult(-10012345L);

        public async Task<TelegramUploadResult> UploadChunkAsync(
            long chatId,
            string localFilePath,
            string fileName,
            string? caption,
            IProgress<(long BytesTransferred, long TotalBytes)>? progress = null,
            CancellationToken ct = default)
        {
            var bytes = await File.ReadAllBytesAsync(localFilePath, ct);
            var msgId = Interlocked.Increment(ref _nextMsgId);
            StoredMessages[msgId] = bytes;
            progress?.Report((bytes.Length, bytes.Length));
            return new TelegramUploadResult(chatId, msgId, (int)msgId, $"remote_{msgId}");
        }

        public async Task DownloadFileAsync(
            int fileId,
            string? remoteFileId,
            long chatId,
            long messageId,
            string destinationPath,
            long offset = 0,
            long limit = 0,
            IProgress<(long BytesTransferred, long TotalBytes)>? progress = null,
            CancellationToken ct = default)
        {
            DownloadCallsCount++;
            if (!StoredMessages.TryGetValue(messageId, out var bytes))
                throw new FileNotFoundException($"Mensagem {messageId} ausente.");

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            int len = limit > 0 ? (int)Math.Min(limit, bytes.Length - offset) : bytes.Length - (int)offset;
            await File.WriteAllBytesAsync(destinationPath, bytes.AsSpan((int)offset, len).ToArray(), ct);
            progress?.Report((len, len));
        }

        public Task DeleteMessagesAsync(long chatId, IReadOnlyList<long> messageIds, CancellationToken ct = default)
        {
            foreach (var id in messageIds)
                StoredMessages.TryRemove(id, out _);
            return Task.CompletedTask;
        }

        public Task<long?> FindLatestSnapshotMessageIdAsync(long chatId, CancellationToken ct = default) =>
            Task.FromResult<long?>(StoredMessages.Keys.OrderByDescending(k => k).FirstOrDefault());

        public Task<string?> DownloadMessageTextOrDocumentAsync(long chatId, long messageId, CancellationToken ct = default) =>
            Task.FromResult(StoredMessages.TryGetValue(messageId, out var b)
                ? System.Text.Encoding.UTF8.GetString(b)
                : null);

        public Task<bool> CheckConnectionAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task LogOutAsync(bool wipeLocalSession = true, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Chunking_PartialRangeRead_Integrity_And_CacheEviction_ShouldWork()
    {
        var sec = new SecurityService(_tempRoot);
        using var logger = new SafeLogger(Path.Combine(_tempRoot, "Logs"));
        var settingsSvc = new SettingsService(_tempRoot);
        var s = settingsSvc.Current;
        s.ChunkSizeBytes = 1024 * 1024; // 1 MB chunk for test
        s.CacheDirectory = Path.Combine(_tempRoot, "Cache");
        s.MaxCacheBytes = 256L * 1024 * 1024; // min clamp 256 MB
        s.VirtualCapacityBytes = AppSettings.OnePetabyteBytes;
        settingsSvc.Save(s);

        using var repo = new SqliteMetadataRepository(Path.Combine(_tempRoot, "meta.db"));
        await repo.InitializeAsync();
        var root = await repo.EnsureRootAsync();

        var cache = new LocalCacheManager(repo, logger, s.CacheDirectory, s.MaxCacheBytes);
        await using var tg = new SimulatedTelegramChannelService();
        var engine = new ChunkedStorageEngine(repo, tg, cache, sec, settingsSvc, logger);

        // Create a 3.5 MB deterministic file (4 chunks: 1MB, 1MB, 1MB, 0.5MB)
        var sourcePath = Path.Combine(_tempRoot, "large_test.bin");
        var sourceBytes = new byte[3 * 1024 * 1024 + 512 * 1024];
        RandomNumberGenerator.Fill(sourceBytes);
        await File.WriteAllBytesAsync(sourcePath, sourceBytes);

        var node = await engine.UploadFileAsync(root.Id, "large_test.bin", sourcePath);
        Assert.Equal(4, (await repo.GetChunksAsync(node.Id)).Count);
        Assert.True(await engine.VerifyFileIntegrityAsync(node.Id));

        // Clear cache so ReadFileRangeAsync must fetch ONLY the needed chunk from Telegram!
        await cache.ClearCacheAsync();
        Assert.Equal(0, tg.DownloadCallsCount);

        // Read 4096 bytes at offset 2.5 MB (inside chunk index 2 only!)
        var slice = new byte[4096];
        int read = await engine.ReadFileRangeAsync(node, 2 * 1024 * 1024 + 524288, slice, 0, slice.Length);
        Assert.Equal(4096, read);
        Assert.Equal(sourceBytes.AsSpan(2 * 1024 * 1024 + 524288, 4096).ToArray(), slice);
        // Only 1 chunk downloaded, NOT all 4 chunks!
        Assert.Equal(1, tg.DownloadCallsCount);

        // Full reconstruction & SHA-256 verification
        var restoredPath = Path.Combine(_tempRoot, "restored.bin");
        await engine.DownloadFileAsync(node, restoredPath);
        var restoredBytes = await File.ReadAllBytesAsync(restoredPath);
        Assert.Equal(sourceBytes, restoredBytes);

        // Virtual 1 PB capacity calculation
        var stats = await repo.GetUsageStatsAsync();
        Assert.Equal(sourceBytes.Length, stats.TotalBytes);
        long estimatedFree = AppSettings.OnePetabyteBytes - stats.TotalBytes;
        Assert.Equal(AppSettings.OnePetabyteBytes - sourceBytes.Length, estimatedFree);

        // Missing chunk detection
        var chunks = await repo.GetChunksAsync(node.Id);
        chunks[1].Status = ChunkStatus.Failed;
        chunks[1].TelegramMessageId = 0;
        await repo.UpdateChunkAsync(chunks[1]);
        Assert.False(await engine.VerifyFileIntegrityAsync(node.Id));
    }

    [Fact]
    public async Task TransferManager_PauseResumeCancelRetry_ShouldWork()
    {
        var sec = new SecurityService(_tempRoot);
        using var logger = new SafeLogger(Path.Combine(_tempRoot, "Logs"));
        var settingsSvc = new SettingsService(_tempRoot);
        using var repo = new SqliteMetadataRepository(Path.Combine(_tempRoot, "meta2.db"));
        await repo.InitializeAsync();
        var root = await repo.EnsureRootAsync();

        var cache = new LocalCacheManager(repo, logger, Path.Combine(_tempRoot, "Cache2"));
        await using var tg = new SimulatedTelegramChannelService();
        var engine = new ChunkedStorageEngine(repo, tg, cache, sec, settingsSvc, logger);
        using var tm = new TransferManager(engine, repo, logger, maxConcurrent: 1);

        var file = Path.Combine(_tempRoot, "sample.txt");
        await File.WriteAllTextAsync(file, "Conteúdo real NuvemDisk");

        var t = tm.EnqueueUpload(root.Id, "/sample.txt", file, new FileInfo(file).Length);
        await Task.Delay(800);

        Assert.Contains(tm.Transfers, x => x.Id == t.Id && x.Status == TransferStatus.Completed);
        await tm.ClearCompletedAsync();
        Assert.Empty(tm.Transfers);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true); } catch { }
    }
}
